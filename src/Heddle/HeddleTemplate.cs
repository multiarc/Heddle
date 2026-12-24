using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Helpers;
using Heddle.Language;
using Heddle.Native;
using Heddle.Runtime;
using Heddle.Strings.Core;

namespace Heddle
{
    /// <summary>
    /// Parse, compile, and render a Heddle template against a data model.
    /// </summary>
    public sealed class HeddleTemplate : IHeddleTemplate
    {
        // Publish the strategy, model check and output policy together. The render lease
        // protects a captured document until the final reader leaves.
        internal sealed class RenderState
        {
            internal readonly RuntimeDocument Document;
            internal readonly IProcessStrategy Strategy;
            internal readonly Type ModelType;
            internal readonly string Source;
            internal readonly OutputProfile InitialProfile;
            internal readonly System.Text.Encodings.Web.TextEncoder Encoder;
            internal readonly RenderBudget Budget;
            private readonly TemplateOptions _options;
            private readonly string _controller;
            private readonly ExType _rootType, _scopeType;
            private readonly OutputProfile _effectiveProfile;
            private readonly Func<string, string> _importReader, _importIdentifier;
            private CompileContext _context;

            internal RenderState(RuntimeDocument document, CompileContext context, string source, OutputProfile initialProfile)
            {
                Document = document;
                Strategy = document.Strategy;
                ModelType = context.ScopeType.Type;
                Source = source;
                InitialProfile = initialProfile;
                _options = context.Options.Snapshot();
                _controller = context.ControllerName;
                _rootType = context.RootScopeType;
                _scopeType = context.ScopeType;
                _effectiveProfile = context.OutputProfile;
                _importReader = context.ImportReader;
                _importIdentifier = context.ImportIdentifier;
                Encoder = _options.Encoder;
                Budget = _options.RenderBudget;
                _context = context;
            }

            internal RenderState(IProcessStrategy strategy, Type modelType, TemplateOptions options,
                System.Text.Encodings.Web.TextEncoder encoder, RenderBudget budget, OutputProfile? profile)
            {
                Strategy = strategy;
                ModelType = modelType;
                InitialProfile = profile ?? options?.OutputProfile ?? OutputProfile.Html;
                _options = options;
                Encoder = encoder;
                Budget = budget?.Snapshot();
            }

            internal CompileContext Rebind(ExType type) => new CompileContext(_options.Snapshot(), type)
            {
                OutputProfile = InitialProfile,
                ControllerName = _controller,
                ImportReader = _importReader,
                ImportIdentifier = _importIdentifier
            };

            // A resolver shares the template. A caller may use its context as the
            // parent of a separate partial without sharing that caller's changes.
            internal CompileContext CachedContext()
            {
                var copy = Rebind(_rootType);
                copy.ScopeType = _scopeType;
                copy.OutputProfile = _effectiveProfile;
                copy.Compiled = true;
                copy.SlotParameterType = _context.SlotParameterType;
                copy.CompileWarnings.AddRange(_context.CompileWarnings);
                return copy;
            }

            // A precompiled lookup normally renders without ever asking for compile metadata.
            internal CompileContext Context
            {
                get
                {
                    var current = Volatile.Read(ref _context);
                    if (current != null)
                        return current;
                    var context = new CompileContext(_options ?? new TemplateOptions
                    {
                        Encoder = Encoder, RenderBudget = Budget
                    }, ModelType == null ? ExType.Dynamic : new ExType(ModelType))
                    {
                        Compiled = true, OutputProfile = InitialProfile
                    };
                    return Interlocked.CompareExchange(ref _context, context, null) ?? context;
                }
            }
        }

        private volatile RenderState _state;
        internal TemplateResolver CacheOwner { get; set; }
        internal RuntimeDocument CurrentDocument => _state?.Document;
        public HeddleCompileResult CompileResult { get; private set; }
        // One callback identity owns both the file and its original, pre-@model binding.
        private sealed class FileWatch : FileSystemWatcher
        {
            internal readonly FileReader Reader;
            internal readonly CompileContext Binding;

            internal FileWatch(FileReader reader, CompileContext binding)
                : base(System.IO.Path.GetDirectoryName(reader.GetFileName()), System.IO.Path.GetFileName(reader.GetFileName()))
            {
                Reader = reader;
                Binding = binding;
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite;
            }
        }

        private FileWatch _watcher;
        private bool _initializing;
        // Disposal state: never mix plain ++/--/read with these — use only Interlocked/Volatile.
        // 0 = live, 1 = disposal requested.
        private int _disposeAfterComplete;
        private int _runners;
        // Teardown runs exactly once across Dispose, deferred-last-exit, and finalizer paths.
        private int _teardownDone;
        // Serializes publishers (watcher callbacks, Recompile, first compile) so fields publish coherently.
        // Renders never take this lock — they read the volatile snapshot only (off the render hot path).
        private readonly object _publishGate = new object();
        // Superseded documents awaiting release; null for non-reloading templates (zero cost).
        // Volatile null-check lets ExitRender skip the lock on the common path.
        private volatile ConcurrentQueue<RuntimeDocument> _supersededDocs;
#if NET8_0_OR_GREATER
         private volatile int _maxLength;
#else
        private volatile int _maxElementCount;
#endif

        public HeddleTemplate(TemplateOptions options) : this(new CompileContext(options))
        {
        }

        public HeddleTemplate(TemplateOptions options, ExType modelType) : this(
            new CompileContext(options,
                modelType))
        {
        }

        public HeddleTemplate(CompileContext context)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            Compile(context);
        }

        public HeddleTemplate()
        {
        }

        public HeddleTemplate(string document, CompileContext context = null)
        {
            CompileResult = Compile(new CompileScope(BeginCompilation(context ?? new CompileContext())), document);
        }

        internal HeddleTemplate(IProcessStrategy precompiledStrategy,
            System.Text.Encodings.Web.TextEncoder encoder = null, RenderBudget renderBudget = null,
            TemplateOptions options = null, Type modelType = null, OutputProfile? profile = null)
        {
            if (precompiledStrategy == null)
                throw new ArgumentNullException(nameof(precompiledStrategy));
            _state = new RenderState(precompiledStrategy, modelType, options, encoder, renderBudget, profile);
            CompileResult = new HeddleCompileResult(true, null, null);
        }

        public bool Empty => _state is not { } state || ReferenceEquals(state.Strategy, RuntimeDocument.EmptyStrategy);
        public bool Compiled => _state != null;
        public CompileContext Context
        {
            get
            {
                var state = _state;
                return CacheOwner != null && state?.Document != null ? state.CachedContext() : state?.Context;
            }
        }

        #region IDisposable Members

        // Non-blocking, idempotent dispose that is safe to call concurrently with active renders.
        // Setting the flag first orders against EnterRender's increment-then-re-read.
        public void Dispose()
        {
            Interlocked.Exchange(ref _disposeAfterComplete, 1);
            CacheOwner?.RemoveFromCache(this);
            if (Volatile.Read(ref _runners) == 0)
                Teardown();
        }

        ~HeddleTemplate()
        {
            Teardown();
        }

        private void EnterRender()
        {
            if (Volatile.Read(ref _disposeAfterComplete) != 0)
                throw new ObjectDisposedException($"{GetType()} Disposed");
            Interlocked.Increment(ref _runners);
            // Dispose() may have set the flag between the read and the increment; if so, back out.
            if (Volatile.Read(ref _disposeAfterComplete) != 0)
            {
                ExitRender();
                throw new ObjectDisposedException($"{GetType()} Disposed");
            }
        }

        private void ExitRender()
        {
            if (Interlocked.Decrement(ref _runners) == 0)
            {
                // Volatile null-check keeps non-reloading templates lock-free on this path.
                if (_supersededDocs != null)
                    lock (_publishGate)
                    {
                        DrainLocked();
                    }
                if (Volatile.Read(ref _disposeAfterComplete) != 0)
                    Teardown();
            }
        }

        private void Teardown()
        {
            if (Interlocked.CompareExchange(ref _teardownDone, 1, 0) != 0)
                return; // already torn down — idempotent
            FileWatch watcher;
            lock (_publishGate)
            {
                watcher = _watcher;
                _watcher = null;
            }
            // Dispose outside the gate to avoid a deadlock on .NET Framework.
            watcher?.Dispose();
            lock (_publishGate)
            {
                CurrentDocument?.Dispose();
                DrainLocked();
            }
            GC.SuppressFinalize(this);
        }

        // Dispose queued documents iff no render can hold one (caller holds _publishGate).
        private void DrainLocked()
        {
            var q = _supersededDocs;
            if (q == null || Volatile.Read(ref _runners) != 0)
                return; // a render may still hold a superseded doc; a later publish / ExitRender / Teardown drains
            while (q.TryDequeue(out var doc))
            {
                try
                {
                    doc?.Dispose();
                }
                catch (Exception error)
                {
                    // Cleanup runs after publication, sometimes on the last reader's thread.
                    // A broken disposal hook must not invalidate the new document or its render.
                    System.Diagnostics.Trace.TraceError("Superseded template disposal failed: {0}", error);
                }
            }
        }


        #endregion

        /// <summary>
        /// Render the template against data and return the result as a string.
        /// </summary>
        /// <param name="data">The root model object.</param>
        /// <param name="chained">Optional chained context.</param>
        /// <param name="callerData">Optional caller context.</param>
        /// <returns>The rendered output.</returns>
        public string Generate(object data, object chained = null, object callerData = null)
        {
            // String path wraps render core with high-water tracking; sink renders skip that.
#if NET8_0_OR_GREATER
            var renderer = new ScopeRenderer(_maxLength);
#else
            var renderer = new ScopeRenderer(_maxElementCount);
#endif
            Render(data, chained, callerData, renderer, root: true);
#if NET8_0_OR_GREATER
            var newMax = Math.Max(_maxLength, renderer.TotalLength);
            if (newMax > _maxLength)
            {
                newMax = (int)Math.Min((long)newMax * 110 / 100, int.MaxValue / 2); //10% length extra margin
                _maxLength = newMax;
            }
#else
            var newMax = Math.Max(_maxElementCount, renderer.TotalCount);
            if (newMax > _maxElementCount)
            {
                newMax = newMax * 110 / 100; //10% count extra margin
                _maxElementCount = newMax;
            }
#endif
            var result = renderer.ToString();
            renderer.Clear();
            return result;
        }

        /// <summary>
        /// Renders into a <see cref="TextWriter"/> with no full-output string materialization. The caller
        /// owns the writer: nothing is flushed or disposed. Same compile-guard exceptions as the string path;
        /// <see cref="ArgumentNullException"/> when <paramref name="writer"/> is null; a null model remains legal.
        /// </summary>
        public void Generate(object data, TextWriter writer, object chained = null, object callerData = null)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));
            var renderer = new TextWriterScopeRenderer(writer);
            Render(data, chained, callerData, renderer, root: true);
        }

        /// <summary>
        /// Renders UTF-8 into an <see cref="System.Buffers.IBufferWriter{T}"/> of <see cref="byte"/> (e.g. a
        /// <c>PipeWriter</c>) with no full-output materialization. The caller owns the writer and any
        /// <c>FlushAsync</c>: nothing is flushed, completed, or disposed. Same compile-guard exceptions as the string
        /// path; <see cref="ArgumentNullException"/> when <paramref name="writer"/> is null; a null model remains legal.
        /// </summary>
        public void Generate(object data, System.Buffers.IBufferWriter<byte> writer, object chained = null,
            object callerData = null)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));
            var renderer = new Utf8ScopeRenderer(writer, continuous: true);
            Render(data, chained, callerData, renderer, root: true);
            renderer.Complete();
        }

        /// <summary>
        /// Shared render core: compile/dispose guards, model-type check, runner bookkeeping, root <see cref="Scope"/> construction.
        /// </summary>
        internal void Render(object data, object chained, object callerData, IScopeRenderer renderer,
            bool root = false)
        {
            EnterRender();
            try
            {
                var state = _state;
                if (state == null)
                {
                    var result = CompileResult;
                    if (result == null)
                        throw new TemplateInitException("Compile first");
                    throw new TemplateCompileException(result.ErrorList);
                }
                if (state.ModelType != null && state.ModelType != typeof(object) && data != null && !state.ModelType.IsType(data))
                    throw ModelTypeMismatch(state.ModelType.FullName ?? state.ModelType.Name, data);

                // Partials stream into the caller's sink and share its encoder and counters.
                if (root)
                {
                    if (state.Encoder != null)
                    {
                        switch (renderer)
                        {
                            case ScopeRenderer text: text.SetOutputEncoder(state.Encoder); break;
                            case TextWriterScopeRenderer writer: writer.SetOutputEncoder(state.Encoder); break;
                            case Utf8ScopeRenderer utf8: utf8.SetOutputEncoder(state.Encoder); break;
                        }
                    }
                    if (state.Budget != null)
                        renderer = new BudgetedRenderer(renderer, state.Budget);
                }
                var scope = new Scope(data, callerData, data, chained, renderer, null,
                    state.Document?.NeedsLocals == true ? new ScopeLocals() : null);
                state.Strategy.Render(scope);
            }
            finally
            {
                ExitRender();
            }
        }

        /// <summary>The one model-type fault, raised identically by both tiers: the dynamic path names the type its
        /// <c>@model</c> directive (or the host's context) pinned, the precompiled adapter names the type the
        /// manifest says the generated code was compiled against, and a caller cannot tell which tier answered.</summary>
        private static TemplateProcessingException ModelTypeMismatch(string needed, object data) =>
            new TemplateProcessingException(string.Format(CultureInfo.InvariantCulture,
                "Type mismatch. Need {0} but got {1}", needed, data.GetType().FullName));

        public HeddleCompileResult Recompile(ExType newModelType)
        {
            var state = _state;
            if (state?.Source == null)
                throw new TemplateInitException("Recompiling by type requires a source template.");
            var context = state.Rebind(newModelType);
            return CompileResult = Compile(new CompileScope(context), state.Source, replaceBinding: true);
        }

        public HeddleCompileResult Recompile(string newDocument, CompileContext context = null)
        {
            var binding = BeginCompilation(context ?? new CompileContext());
            return CompileResult = Compile(new CompileScope(binding), newDocument, replaceBinding: true);
        }

        public HeddleCompileResult Compile(CompileContext context) => CompileInitial(context, null, fromFile: true);

        public HeddleCompileResult Compile(string document, ExType modelType = null) =>
            CompileInitial(new CompileContext(modelType), document, fromFile: false);

        // Engine-internal compile for code-generation meta-templates.
        internal HeddleCompileResult Compile(string document, CompileContext context) =>
            CompileInitial(context, document, fromFile: false);

        private HeddleCompileResult CompileInitial(CompileContext context, string text, bool fromFile)
        {
            FileWatch previous;
            lock (_publishGate)
            {
                if (Compiled || _initializing)
                    throw new TemplateInitException("Template already compiled.");
                _initializing = true;
                // A failed file compile may still be watching for a corrective edit.
                previous = _watcher;
                _watcher = null;
            }
            try
            {
                previous?.Dispose();
                if (fromFile)
                    return CompileFile(context);
                return CompileResult = Compile(new CompileScope(BeginCompilation(context)), text);
            }
            finally
            {
                lock (_publishGate)
                    _initializing = false;
            }
        }

        private HeddleCompileResult CompileFile(CompileContext context)
        {
            if (context != null)
                context = BeginCompilation(context);

            // The form-cursor seam: while materializing, a named child the hook requests is served from
            // the same artifact (pushed as its document) instead of being read off disk. Unarmed for a
            // name the artifact does not carry, so the dynamic tier still reads the file. Nothing here
            // changes the supply above: a registry-bound child keeps binding the precompiled way.
            var cursor = FormCursor.Current;
            if (cursor != null && context != null && context.Options != null &&
                cursor.TryEnterNamedChild(context.Options.TemplateName, out var childText))
            {
                try
                {
                    return CompileResult = Compile(new CompileScope(context), childText);
                }
                finally
                {
                    cursor.ExitBody();
                }
            }

            string document = null;
            HeddleCompileResult result;
            try
            {
                // The reader, watcher and reload compile must use the same private snapshot.
                // Neither the caller nor the public Context should be able to retarget it.
                CompileContext binding = null;
                if (context.Options.EnableFileChangeCheck)
                {
                    var options = context.Options.Snapshot();
                    options.RootPath = Path.GetFullPath(options.RootPath);
                    binding = FreshContext(context, options);
                }
                var reader = new FileReader(binding?.Options ?? context.Options);
                document = reader.ReadEntireFile();
                // While materializing, this file fallback is unaffiliated with the artifact: the child
                // was compiled from disk at build too, so it compiles live here — under a bypass frame,
                // so its positions can never collide with the outer document's recorded keys.
                if (cursor != null)
                    cursor.EnterUnaffiliated();
                try
                {
                    if (binding != null)
                        return CompileWatched(new CompileScope(context), document, reader, binding);
                    result = Compile(new CompileScope(context), document);
                }
                finally
                {
                    if (cursor != null)
                        cursor.ExitBody();
                }
                CompileResult = result;
            }
            catch (Exception e)
            {
                result = new HeddleCompileResult(false, document, null);
                result.Errors.Add(e.ToError(default(BlockPosition)));
                CompileResult = result;
            }
            return result;
        }

        private HeddleCompileResult CompileWatched(CompileScope scope, string document, FileReader reader, CompileContext binding)
        {
            FileWatch pending = null;
            bool attempted = false;
            try
            {
                var result = Compile(scope, document, beforePublish: ArmLocked);
                if (!result.Success || !attempted)
                {
                    lock (_publishGate)
                    {
                        // A soft compile error should still recover on a later save.
                        // A failed watcher start must leave the template retryable.
                        if (!attempted && _state == null && Volatile.Read(ref _disposeAfterComplete) == 0)
                            ArmLocked(result);
                        else if (_state == null)
                            CompileResult = result;
                    }
                }
                return result;
            }
            finally
            {
                // A failed activation still owns its handles. Dispose outside the gate.
                pending?.Dispose();
            }

            // Called under the publication gate, after delayed hooks and before
            // the first render state becomes visible to readers or the resolver.
            void ArmLocked(HeddleCompileResult result)
            {
                attempted = true;
                pending = new FileWatch(reader, binding);
                pending.Changed += FileChanged;
                pending.Created += FileCreated;
                pending.Deleted += FileDeleted;
                pending.Renamed += FileRenamed;
                pending.EnableRaisingEvents = true;
                _watcher = pending;
                pending = null;
                CompileResult = result;
            }
        }

        // Never reuse a previous document's delayed queue or diagnostics. On the first
        // compile retain the caller's context so recording and language features work.
        private static CompileContext BeginCompilation(CompileContext context)
        {
            if (context.Compiled || context.TemplateStarted)
                context = FreshContext(context);
            context.TemplateStarted = true;
            return context;
        }

        private static CompileContext FreshContext(CompileContext context, TemplateOptions options = null) =>
            new CompileContext(options ?? context.Options, context.RootScopeType)
            {
                ScopeType = context.ScopeType,
                OutputProfile = context.OutputProfile,
                ControllerName = context.ControllerName,
                ImportReader = context.ImportReader,
                ImportIdentifier = context.ImportIdentifier
            };

        public HeddleCompileResult TryCompilation(CompileContext context)
        {
            if (Compiled)
                throw new TemplateInitException("Template already compiled.");
            var reader = new FileReader(context.Options);
            var document = reader.ReadEntireFile();
            return Compile(new CompileScope(FreshContext(context)), document, true);
        }

        public HeddleCompileResult TryCompilation(string document, TemplateOptions options = null, ExType modelType = null)
        {
            if (Compiled)
                throw new TemplateInitException("Template already compiled.");
            return Compile(new CompileScope(new CompileContext(options ?? new TemplateOptions(),
                modelType)), document, true);
        }

        private HeddleCompileResult Compile(CompileScope compileScope, string document, bool simulate = false,
            bool replaceBinding = false, FileWatch reload = null, Action<HeddleCompileResult> beforePublish = null)
        {
            try
            {
                var initialProfile = compileScope.CompileContext.OutputProfile;
                var parseContext = DocumentParser.Parse(document, compileScope.CompileContext, out var optimizedDocument);
                try
                {
                    RuntimeDocument rtdoc = HeddleCompiler.Compile(optimizedDocument, compileScope,
                        parseContext, null, document);
                    FileWatch retired = null;
                    bool stored = false;   // true once published to fields; finally must not dispose
                    try
                    {
                        if (compileScope.CompileErrors.Count > 0)
                        {
                            var result = new HeddleCompileResult(false, document, parseContext);
                            result.Errors.AddRange(compileScope.CompileErrors);
                            return result;
                        }
                        compileScope.Compile();   // MAY THROW
                        if (compileScope.CompileErrors.Count > 0)
                        {
                            var result = new HeddleCompileResult(false, document, parseContext);
                            result.Errors.AddRange(compileScope.CompileErrors);
                            return result;
                        }
                        var success = new HeddleCompileResult(true, document, parseContext);
                        if (!simulate)
                        {
                            // Serialize publishers (watcher callbacks, Recompile, first compile) so fields publish coherently.
                            // Renders never take this lock.
                            lock (_publishGate)
                            {
                                if (Volatile.Read(ref _disposeAfterComplete) != 0 ||
                                    (reload != null && !ReferenceEquals(reload, _watcher)))
                                {
                                    // Disposal or a retry can retire this source during compilation.
                                    if (rtdoc != null)
                                        rtdoc.Dispose();
                                    else
                                        compileScope.Dispose();
                                    stored = true;
                                    return success;
                                }
                                // An explicit replacement is no longer the file and policy that
                                // the resolver cached. Watcher reloads keep their original binding.
                                var next = new RenderState(rtdoc, compileScope.CompileContext, document, initialProfile);
                                beforePublish?.Invoke(success);
                                if (replaceBinding)
                                {
                                    CacheOwner?.RemoveFromCache(this);
                                    retired = _watcher;
                                    _watcher = null;
                                }
                                var superseded = CurrentDocument;
                                _state = next;
                                stored = true;
                                if (superseded != null)
                                {
                                    _supersededDocs = _supersededDocs ?? new ConcurrentQueue<RuntimeDocument>();
                                    _supersededDocs.Enqueue(superseded);
                                }
                                DrainLocked();
                            }
                        }
                        return success;
                    }
                    finally
                    {
                        retired?.Dispose();
                        if (!stored)
                        {
                            if (rtdoc != null)
                                rtdoc.Dispose();
                            else
                                compileScope.Dispose();
                        }
                    }
                }
                catch (TemplateCompileException e)
                {
                    var result = new HeddleCompileResult(false, document, parseContext);
                    result.Errors.AddRange(e.Errors);
                    return result;
                }
                catch (Exception e)
                {
                    var result = new HeddleCompileResult(false, document, parseContext);
                    result.Errors.Add(e.ToError(default(BlockPosition)));
                    return result;
                }
            }
            catch (TemplateParseException e)
            {
                var result = new HeddleCompileResult(false, document, null);
                result.Errors.Add(e.ToError(default(BlockPosition)));
                return result;
            }
            catch (Exception e)
            {
                var result = new HeddleCompileResult(false, document, null);
                result.Errors.Add(e.ToError(default(BlockPosition)));
                return result;
            }
        }

        public event FileSystemEventHandler OnFileDeleted;

        public event RenamedEventHandler OnFileRenamed;

        public event FileSystemEventHandler OnFileChanged;

        // Public events use template as sender (not the watcher); delete keeps last-good (no reload);
        // rename/create/recreate recompiles; no public OnFileCreated.
        private FileWatch ActiveWatch(object sender)
        {
            lock (_publishGate)
                return Volatile.Read(ref _disposeAfterComplete) == 0 && ReferenceEquals(sender, _watcher)
                    ? _watcher : null;
        }

        private void FileDeleted(object sender, FileSystemEventArgs e)
        {
            if (ActiveWatch(sender) != null)
                OnFileDeleted?.Invoke(this, e);
        }

        private void FileRenamed(object sender, RenamedEventArgs e)
        {
            var watch = ActiveWatch(sender);
            if (watch == null)
                return;
            OnFileRenamed?.Invoke(this, e);
            if (string.Equals(Path.GetFileName(e.FullPath), watch.Filter, StringComparison.OrdinalIgnoreCase))
                Reload(watch);
        }

        private void FileChanged(object sender, FileSystemEventArgs e)
        {
            var watch = ActiveWatch(sender);
            if (watch == null)
                return;
            OnFileChanged?.Invoke(this, e);
            Reload(watch);
        }

        private void FileCreated(object sender, FileSystemEventArgs e) => FileChanged(sender, e);

        private void Reload(FileWatch watch)
        {
            // Event handlers can themselves retry or dispose the template.
            if (ActiveWatch(watch) == null)
                return;
            string document = null;
            HeddleCompileResult result;
            try
            {
                document = ReadForReload(watch.Reader);
                if (string.IsNullOrWhiteSpace(document))
                    return;
                var context = FreshContext(watch.Binding, watch.Binding.Options.Snapshot());
                result = Compile(new CompileScope(context), document, reload: watch);
            }
            catch (Exception ex)
            {
                result = new HeddleCompileResult(false, document, null);
                result.Errors.Add(ex.ToError(default(BlockPosition)));
            }
            lock (_publishGate)
                if (ReferenceEquals(watch, _watcher) && Volatile.Read(ref _disposeAfterComplete) == 0)
                    CompileResult = result;
        }

        // Watcher event is one-shot: transient sharing violations must be retried briefly before giving up.
        private static string ReadForReload(FileReader reader)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return reader.ReadEntireFile();
                }
                catch (Exception e) when (attempt < 10 && e.InnerException is IOException)
                {
                    Thread.Sleep(25);
                }
            }
        }

        /// <summary>
        /// Makes an assembly's types visible to engine type resolution and offers its assembly-level
        /// <c>[ExportExtensions]</c> to the extension registry. The engine loads nothing on its own, so an assembly
        /// providing extensions or <c>@model</c> types that the host has not loaded from disk must be registered here.
        /// Idempotent per assembly; repeatable, so a host may register in whatever order it establishes precedence.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="assembly"/> is null.</exception>
        /// <exception cref="Exceptions.TemplateOverrideException">Two unrelated types claim one extension name.</exception>
        public static void Register(Assembly assembly)
        {
            AssemblyHelper.Register(assembly);
        }

        /// <summary>Registers the host's startup assembly. Equivalent to <see cref="Register"/>.</summary>
        public static void Configure(Assembly startupAssembly)
        {
            AssemblyHelper.Register(startupAssembly);
        }
    }
}