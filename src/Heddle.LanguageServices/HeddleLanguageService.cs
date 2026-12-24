using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Heddle.LanguageServices.Completion;
using Heddle.Runtime.Expressions;

namespace Heddle.LanguageServices
{
    /// <summary>
    /// Document manager and analysis entry point. One instance per workspace; thread-safe: public
    /// members may be called from any thread, analyses are serialized per document, results are immutable
    /// snapshots. Runs the engine pipeline directly and projects it; model typing and host-registration
    /// knowledge come from the configured assemblies (model ALC, extension scan, function exports).
    /// </summary>
    public sealed class HeddleLanguageService : IDisposable
    {
        private readonly HeddleLanguageServiceOptions _options;
        private readonly DocumentAnalyzer _analyzer;
        private readonly ModelAssemblyManager _modelManager = new ModelAssemblyManager();
        private readonly ConcurrentDictionary<string, DocumentAnalysis> _analyses =
            new ConcurrentDictionary<string, DocumentAnalysis>(StringComparer.Ordinal);
        // One gate per open document. Queue order can differ from execution order
        // when a debounced request is delayed or a client reuses a version number.
        private sealed class DocumentGate
        {
            internal readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);
            internal long Requested;
            internal long Published;
        }

        private readonly ConcurrentDictionary<string, DocumentGate> _locks =
            new ConcurrentDictionary<string, DocumentGate>(StringComparer.Ordinal);
        private readonly object _writerGate = new object();

        private FunctionRegistry _functions;
        private long _workspaceVersion;
        private bool _disposed;

        public HeddleLanguageService(HeddleLanguageServiceOptions options)
        {
            _options = options ?? new HeddleLanguageServiceOptions();
            _analyzer = new DocumentAnalyzer(_options);
            if (WorkspaceAssembliesEnabled)
                InitializeWorkspace();
        }

        /// <summary>Optional sink for operational/user-actionable messages, set by the server or tests. The
        /// workspace loads while the service is being constructed, before a host can assign this, so lines logged until then are kept and delivered on assignment.</summary>
        internal Action<string> LogSink
        {
            get { return _logSink; }
            set
            {
                _logSink = value;
                if (value == null)
                    return;
                List<string> pending;
                lock (_pendingLog)
                {
                    pending = new List<string>(_pendingLog);
                    _pendingLog.Clear();
                }

                foreach (var line in pending)
                    value(line);
            }
        }

        private Action<string> _logSink;
        private readonly List<string> _pendingLog = new List<string>();

        /// <summary>The current workspace function registry (the export-scan result, or null = Default).</summary>
        internal FunctionRegistry Functions => _functions;

        /// <summary>A weak reference to the last-unloaded model context, for the collection check.</summary>
        internal WeakReference LastUnloadedModelContext => _modelManager.LastUnloaded;

        // Hosts with only bundled models can trim the workspace loader and its reflection-based export scans.
        private const string WorkspaceAssembliesSwitch = "Heddle.LanguageServices.WorkspaceAssembliesEnabled";

#if NET9_0_OR_GREATER
        [System.Diagnostics.CodeAnalysis.FeatureSwitchDefinition(WorkspaceAssembliesSwitch)]
#endif
        private static bool WorkspaceAssembliesEnabled =>
            !AppContext.TryGetSwitch(WorkspaceAssembliesSwitch, out bool enabled) || enabled;

        private void InitializeWorkspace()
        {
            lock (_writerGate)
                LoadWorkspace();
        }

        /// <summary>Loads the configured assemblies and publishes what they export. The exports are read from the
        /// very assemblies the models come from, so a reload rescans them: a workspace with no configured
        /// assemblies contributes none and stays on the default registry (bare-host parity).</summary>
        private void LoadWorkspace()
        {
            try
            {
                var assemblies = _modelManager.Load(_options.AssemblyPaths, Log);
                ExtensionRegistrar.Publish(this, assemblies, Log);
                _functions = FunctionExportRegistrar.BuildRegistry(assemblies, Log);
            }
            catch (Exception e) when (WorkspaceReflection.IsLoadFault(e))
            {
                // Whatever of the workspace did load stays; its exports are not offered. A service that cannot
                // be constructed is a server that cannot start, which no workspace content is worth.
                ExtensionRegistrar.Withdraw(this);
                _functions = null;
                Log("Heddle: the workspace's exports could not be read, so none are offered: " +
                    WorkspaceReflection.Describe(e));
            }
        }

        /// <summary>Invalidates analyses. On reload, LoadWorkspace replaces the existing model
        /// registrations and export layer in place so their names stay available.</summary>
        private void UnloadWorkspace(bool withdrawExports)
        {
            _workspaceVersion++;
            _analyses.Clear();
            _functions = null;
            if (withdrawExports)
            {
                ExtensionRegistrar.Withdraw(this);
                _modelManager.Unload();
            }
        }

        /// <summary>Analyzes a document version; returns the immutable analysis. Cancellation is honored between
        /// pipeline stages.</summary>
        public DocumentAnalysis Analyze(string path, string text, int version,
            CancellationToken cancellationToken = default)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (text == null) throw new ArgumentNullException(nameof(text));

            var gate = GetDocumentGate(path);
            return AnalyzeCore(path, text, version, cancellationToken, gate, Interlocked.Increment(ref gate.Requested));
        }

        private DocumentGate GetDocumentGate(string path) =>
            _locks.GetOrAdd(path, _ => new DocumentGate());

        // Capture document ownership at the same time the server reads its open buffer.
        // Calling this work after Close must never create a new gate for a discarded buffer.
        internal Func<DocumentAnalysis> PrepareAnalysis(string path, string text, int version)
        {
            var gate = GetDocumentGate(path);
            var request = Interlocked.Increment(ref gate.Requested);
            return () => AnalyzeCore(path, text, version, CancellationToken.None, gate, request);
        }

        private DocumentAnalysis AnalyzeCore(string path, string text, int version,
            CancellationToken cancellationToken, DocumentGate gate, long request)
        {
            gate.Semaphore.Wait(cancellationToken);
            try
            {
                FunctionRegistry functions;
                long workspaceVersion;
                lock (_writerGate)
                {
                    functions = _functions;
                    workspaceVersion = _workspaceVersion;
                }
                var analysis = _analyzer.Analyze(path, text, version, functions, cancellationToken);
                // The caller owns its snapshot. Only the current workspace and the same
                // open document may publish it. A reopened path has a different semaphore.
                lock (_writerGate)
                {
                    if (workspaceVersion == _workspaceVersion && !_disposed && request > gate.Published &&
                        _locks.TryGetValue(path, out var current) && ReferenceEquals(current, gate))
                    {
                        _analyses[path] = analysis;
                        gate.Published = request;
                    }
                }
                return analysis;
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }

        /// <summary>The latest completed analysis for the path, or null.</summary>
        public DocumentAnalysis GetAnalysis(string path)
        {
            return path != null && _analyses.TryGetValue(path, out var analysis) ? analysis : null;
        }

        /// <summary>Releases the document's analysis state.</summary>
        public void Close(string path)
        {
            if (path == null)
                return;
            lock (_writerGate)
            {
                _analyses.TryRemove(path, out _);
                _locks.TryRemove(path, out _);
            }
        }

        /// <summary>Completion items for the UTF-16 offset.</summary>
        public CompletionResult GetCompletions(string path, int offset,
            CancellationToken cancellationToken = default) =>
            CompleteSnapshot(GetAnalysis(path), offset, cancellationToken);

        internal CompletionResult CompleteSnapshot(DocumentAnalysis analysis, int offset,
            CancellationToken cancellationToken, Func<string, string> readOpenText = null)
        {
            if (analysis == null)
                return CompletionResult.Empty;
            FunctionRegistry functions;
            lock (_writerGate)
                functions = _functions;

            readOpenText = ImportSnapshot(readOpenText ?? OpenText);
            // Completion runs against a repaired copy of the buffer so the enclosing body parses and records its
            // narrowed model type (the offset is unchanged). This analysis is synchronous and request-forced —
            // it is not cached and never republished.
            try
            {
                if (CompletionText.FindRegionEdit(analysis.Text, offset) is { } edit)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string text = CompletionText.RepairRegion(analysis.Text, edit);
                    var live = DocumentAnalyzer.Rebind(analysis, text, _options,
                        readOpenText, out _, regionCompletionOffset: edit.Start);
                    cancellationToken.ThrowIfCancellationRequested();
                    return live.VisibleRegionBases == null ? CompletionResult.Empty :
                        CompletionProvider.GetCompletions(live, edit.Start, functions, _options, readOpenText, LogOnce, edit);
                }

                cancellationToken.ThrowIfCancellationRequested();
                var call = CompletionProvider.CompleteCall(analysis, offset, _options, readOpenText, functions,
                    out var cursor);
                cancellationToken.ThrowIfCancellationRequested();
                if (call != null && !cursor.AllowsModel)
                    return call.WithRange(new CompletionRange(cursor.Start, cursor.Length));

                // A first argument without a colon can be a positional expression or
                // the start of a named argument. Keep both sets of legal choices.
                var repairedText = CompletionText.Repair(analysis.Text, offset, false, out var expression);
                if (repairedText == null)
                    return CompletionResult.Empty;
                // The repair leaves the start of the identifier in place. At that
                // position an existing compiler scope also covers extension bodies
                // whose custom initializers cannot be replayed by a query.
                var scopes = analysis.Scopes.GetModelTypesAt(expression.Start).Count != 0 &&
                    DocumentAnalyzer.ImportsUnchanged(analysis, readOpenText) ? analysis.Scopes : null;
                var completionAnalysis = _analyzer.Analyze(analysis.Path, repairedText, analysis.Version, functions,
                    cancellationToken, readOpenText, scopes);
                var result = CompletionProvider.GetCompletions(completionAnalysis, expression.Start, functions,
                    _options, readOpenText, LogOnce);
                if (call != null)
                    result = new CompletionResult(call.Items.Concat(result.Items).ToArray());
                return result.WithRange(new CompletionRange(expression.Start, expression.Length));
            }
            catch (Exception e) when (WorkspaceReflection.IsRecoverable(e))
            {
                LogOnce("Completion skipped: " + WorkspaceReflection.Describe(e));
                return CompletionResult.Empty;
            }
        }

        /// <summary>Hover content for the offset, or null.</summary>
        public HoverResult GetHover(string path, int offset) => HoverSnapshot(GetAnalysis(path), offset);

        internal HoverResult HoverSnapshot(DocumentAnalysis analysis, int offset, Func<string, string> readOpenText = null)
        {
            if (analysis == null || analysis.SkippedTokens.Any(t =>
                offset >= t.StartIndex && offset - t.StartIndex < t.Length))
                return null;
            FunctionRegistry functions;
            lock (_writerGate)
                functions = _functions;
            try
            {
                readOpenText = ImportSnapshot(readOpenText ?? OpenText);
                bool read = analysis.PropReads.Any(p => offset >= p.StartIndex && offset - p.StartIndex <= p.Length);
                if (read || HoverProvider.NeedsBinding(analysis, offset))
                {
                    // Capture the signature while that layer is visible. A later override
                    // can replace the definition in place, including the inherited props.
                    HoverResult bound = null;
                    var live = DocumentAnalyzer.Rebind(analysis, analysis.Text, _options, readOpenText,
                        out _, (start, definition, prop) =>
                        {
                            if (offset >= start && offset - start <= (prop?.Name ?? definition.Name).Length)
                                bound = prop == null
                                    ? HoverProvider.DefinitionHover(definition, start)
                                    : HoverProvider.PropHover(definition.Name, prop.Name, prop.TypeName, !prop.HasDefault, start);
                        });
                    if (bound != null)
                        return bound;
                    if (!read)
                        analysis = live;
                }
                // A fill can inherit its model from the actual region argument, and
                // nested bodies can depend on live props. Let the compiler build all
                // scopes from the same import texts instead of overlaying CLR types.
                if (analysis.Imports.Any(i => i.Kind == ImportLinkKind.Import) &&
                    HoverProvider.WordAt(analysis.Text, offset).word != null &&
                    !DocumentAnalyzer.ImportsUnchanged(analysis, readOpenText))
                    analysis = _analyzer.Analyze(analysis.Path, analysis.Text, analysis.Version, functions,
                        CancellationToken.None, readOpenText);
                return HoverProvider.GetHover(analysis, offset, functions, LogOnce, _options, readOpenText);
            }
            catch (Exception e) when (WorkspaceReflection.IsRecoverable(e))
            {
                LogOnce("Hover skipped: " + WorkspaceReflection.Describe(e));
                return null;
            }
        }

        // One request can parse the original and a repaired copy. Keep both
        // reads consistent, including nested imports and empty open buffers.
        private static Func<string, string> ImportSnapshot(Func<string, string> readOpenText)
        {
            var files = new Dictionary<string, string>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            return path =>
            {
                if (!files.TryGetValue(path, out var text))
                    files[path] = text = readOpenText(path) ?? (File.Exists(path) ? File.ReadAllText(path) : null);
                return text;
            };
        }

        private string OpenText(string path) => GetOpenTarget(path)?.Text;

        /// <summary>Definition target for the offset, or null.</summary>
        public DefinitionTarget GetDefinition(string path, int offset) =>
            GetDefinition(GetAnalysis(path), offset, GetOpenTarget);

        internal DefinitionTarget GetDefinition(DocumentAnalysis analysis, int offset,
            Func<string, DocumentAnalysis> getOpenDocument) =>
            DefinitionSnapshot(analysis, offset, path => getOpenDocument(path)?.Text);

        internal DefinitionTarget DefinitionSnapshot(DocumentAnalysis analysis, int offset, Func<string, string> readOpenText)
        {
            if (analysis == null)
                return null;
            try
            {
                return DefinitionProvider.GetDefinition(analysis, offset, _options, readOpenText);
            }
            catch (Exception e) when (WorkspaceReflection.IsRecoverable(e))
            {
                LogOnce("Definition skipped: " + WorkspaceReflection.Describe(e));
                return null;
            }
        }

        private DocumentAnalysis GetOpenTarget(string fullPath)
        {
            if (_analyses.TryGetValue(fullPath, out var analysis))
                return analysis;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var pair in _analyses)
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(pair.Key), fullPath, comparison))
                        return pair.Value;
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // A host can also use an in-memory document key that isn't a file path.
                }
            }
            return null;
        }

        /// <summary>Runs the model-assembly reload protocol; invalidates existing analyses — open documents must be
        /// re-analyzed by the caller.</summary>
        public void ReloadModelAssemblies()
        {
            lock (_writerGate)
            {
                if (_disposed)
                    return;
                bool enabled = WorkspaceAssembliesEnabled;
                UnloadWorkspace(withdrawExports: !enabled);
                if (enabled)
                    LoadWorkspace();
            }
        }

        /// <summary>A request repeats on every keystroke; what it finds missing in the workspace is said once.</summary>
        private void LogOnce(string message)
        {
            lock (_saidOnce)
            {
                if (!_saidOnce.Add(message))
                    return;
            }

            Log(message);
        }

        private readonly HashSet<string> _saidOnce = new HashSet<string>(StringComparer.Ordinal);

        private void Log(string message)
        {
            var sink = _logSink;
            if (sink != null)
            {
                sink(message);
                return;
            }

            lock (_pendingLog)
                _pendingLog.Add(message);
        }

        public void Dispose()
        {
            lock (_writerGate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                UnloadWorkspace(withdrawExports: true);
            }
        }
    }
}
