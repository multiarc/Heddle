using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heddle.LanguageServices;
using StreamJsonRpc;
using LspProtocol = Heddle.LanguageServer.Protocol;

namespace Heddle.LanguageServer
{
    /// <summary>
    /// Thin StreamJsonRpc target methods, each a projection of a <see cref="HeddleLanguageService"/> call
    /// plus DTO mapping. Full-document sync, 300 ms debounce, request-forced analysis. No compiler logic lives here.
    /// </summary>
    internal sealed class LspServer
    {
        /// <summary>Version reported by <c>heddle-lsp --version</c> and LSP <c>initialize</c> response.
        /// Read from <see cref="AssemblyInformationalVersionAttribute"/> (source-revision trimmed); derived to prevent drift.</summary>
        internal static readonly string InformationalVersion = ReadInformationalVersion();

        private static string ReadInformationalVersion()
        {
            var raw = typeof(LspServer).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrEmpty(raw))
                return typeof(LspServer).Assembly.GetName().Version?.ToString() ?? "unknown";
            var plus = raw.IndexOf('+');
            return plus < 0 ? raw : raw.Substring(0, plus);
        }

        private const int DebounceMs = 300;

        private readonly ConcurrentDictionary<string, (string Text, int Version)> _buffers =
            new ConcurrentDictionary<string, (string, int)>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounce =
            new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        private readonly object _lifecycleGate = new object();

        private JsonRpc _rpc;
        private HeddleLanguageService _service;
        private string _workspaceRoot;
        private bool _initialized;
        private bool _shutdownReceived;
        private readonly TaskCompletionSource<int> _exit = new TaskCompletionSource<int>();

        internal Task<int> ExitCode => _exit.Task;
        internal bool ShutdownReceived => _shutdownReceived;

        internal void Attach(JsonRpc rpc)
        {
            _rpc = rpc;
        }

        [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
        public LspProtocol.InitializeResult Initialize(LspProtocol.InitializeParams @params)
        {
            lock (_lifecycleGate)
            {
                _workspaceRoot = ResolveWorkspaceRoot(@params);
                var options = BuildOptions(_workspaceRoot, @params?.InitializationOptions);
                _service = new HeddleLanguageService(options) { LogSink = LogSink };
                LogConfigurationMessages(options);
                _initialized = true;
            }

            return new LspProtocol.InitializeResult(
                new LspProtocol.ServerCapabilities
                {
                    TextDocumentSync = new LspProtocol.TextDocumentSyncOptions
                    {
                        OpenClose = true,
                        Change = 1,
                        Save = new LspProtocol.SaveOptions()
                    },
                    CompletionProvider = new LspProtocol.CompletionOptions
                    {
                        TriggerCharacters = new[] { "@", "(", ".", ":", "," }
                    },
                    HoverProvider = true,
                    DefinitionProvider = true,
                    SemanticTokensProvider = new LspProtocol.SemanticTokensOptions
                    {
                        Legend = new LspProtocol.SemanticTokensLegend
                        {
                            TokenTypes = SemanticTokensBuilder.TokenTypes,
                            TokenModifiers = Array.Empty<string>()
                        },
                        Full = true
                    }
                },
                new LspProtocol.ServerInfo("heddle-lsp", InformationalVersion));
        }

        [JsonRpcMethod("initialized")]
        public void Initialized()
        {
        }

        [JsonRpcMethod("$/setTrace", UseSingleObjectParameterDeserialization = true)]
        public void SetTrace(JsonElement value)
        {
        }

        [JsonRpcMethod("shutdown")]
        public object Shutdown()
        {
            lock (_lifecycleGate)
            {
                _shutdownReceived = true;
                _initialized = false;
                _service?.Dispose();
                _service = null;
            }
            return null;
        }

        [JsonRpcMethod("exit")]
        public void Exit()
        {
            _exit.TrySetResult(_shutdownReceived ? 0 : 1);
        }

        [JsonRpcMethod("workspace/didChangeConfiguration", UseSingleObjectParameterDeserialization = true)]
        public void DidChangeConfiguration(LspProtocol.DidChangeConfigurationParams @params)
        {
            lock (_lifecycleGate)
            {
                if (!_initialized)
                    return;
                var options = BuildOptions(_workspaceRoot, @params?.Settings);
                _service?.Dispose();
                _service = new HeddleLanguageService(options) { LogSink = LogSink };
                LogConfigurationMessages(options);
            }

            foreach (var uri in _buffers.Keys.ToArray())
                AnalyzeAndPublish(uri);
        }

        [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
        public void DidOpen(LspProtocol.DidOpenTextDocumentParams @params)
        {
            var doc = @params.TextDocument;
            lock (_lifecycleGate)
                _buffers[doc.Uri] = (doc.Text ?? string.Empty, doc.Version);
            AnalyzeAndPublish(doc.Uri);
        }

        [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
        public void DidChange(LspProtocol.DidChangeTextDocumentParams @params)
        {
            var uri = @params.TextDocument.Uri;
            string text = _buffers.TryGetValue(uri, out var current) ? current.Text : string.Empty;
            foreach (var change in @params.ContentChanges ?? Array.Empty<LspProtocol.TextDocumentContentChangeEvent>())
            {
                if (change.Range != null)
                {
                    LogSink($"Ignoring ranged change event under Full sync for {uri} (client contract violation).");
                    continue;
                }

                text = change.Text ?? string.Empty;
            }

            lock (_lifecycleGate)
            {
                _buffers[uri] = (text, @params.TextDocument.Version);
                ScheduleDebounced(uri);
            }
        }

        [JsonRpcMethod("textDocument/didSave", UseSingleObjectParameterDeserialization = true)]
        public void DidSave(LspProtocol.DidSaveTextDocumentParams @params)
        {
        }

        [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
        public void DidClose(LspProtocol.DidCloseTextDocumentParams @params)
        {
            var uri = @params.TextDocument.Uri;
            lock (_lifecycleGate)
            {
                _buffers.TryRemove(uri, out _);
                if (_debounce.TryRemove(uri, out var pending))
                {
                    pending.Cancel();
                    pending.Dispose();
                }
                _service?.Close(UriToPath(uri));
                PublishDiagnostics(uri, null, Array.Empty<LspProtocol.Diagnostic>());
            }
        }

        [JsonRpcMethod("textDocument/completion", UseSingleObjectParameterDeserialization = true)]
        public LspProtocol.CompletionItem[] Completion(LspProtocol.CompletionParams @params, CancellationToken ct)
        {
            return Answer("completion", Array.Empty<LspProtocol.CompletionItem>(), () => CompletionCore(@params, ct));
        }

        /// <summary>Runs a request and answers <paramref name="nothing"/> if it throws. A request that fails is
        /// one the editor repeats on the next keystroke; failing it as an error helps nobody and, for as long as
        /// the document stays as it is, fails every one after it. Said once per distinct fault.</summary>
        internal T Answer<T>(string request, T nothing, Func<T> body)
        {
            try
            {
                return body();
            }
            catch (Exception e) when (!(e is OperationCanceledException || e is OutOfMemoryException))
            {
                string message = $"The {request} request failed and was answered with nothing: {e.GetType().Name}: {e.Message}";
                bool first;
                lock (_requestFaults)
                    first = _requestFaults.Add(message);
                if (first)
                    LogSink(message);
                return nothing;
            }
        }

        private readonly HashSet<string> _requestFaults = new HashSet<string>(StringComparer.Ordinal);

        private LspProtocol.CompletionItem[] CompletionCore(LspProtocol.CompletionParams @params, CancellationToken ct)
        {
            var uri = @params.TextDocument.Uri;
            var analysis = EnsureAnalyzed(uri, out var service);
            if (analysis == null)
                return Array.Empty<LspProtocol.CompletionItem>();
            int offset = analysis.Lines.PositionToOffset(@params.Position.Line, @params.Position.Character);
            var result = service.CompleteSnapshot(analysis, offset, ct, ReadOpenText);
            return result.Items.Select(item => ToLspCompletion(analysis, item)).ToArray();
        }

        [JsonRpcMethod("textDocument/hover", UseSingleObjectParameterDeserialization = true)]
        public LspProtocol.Hover Hover(LspProtocol.HoverParams @params)
        {
            return Answer("hover", null, () => HoverCore(@params));
        }

        private LspProtocol.Hover HoverCore(LspProtocol.HoverParams @params)
        {
            var uri = @params.TextDocument.Uri;
            var analysis = EnsureAnalyzed(uri, out var service);
            if (analysis == null)
                return null;
            int offset = analysis.Lines.PositionToOffset(@params.Position.Line, @params.Position.Character);
            var hover = service.HoverSnapshot(analysis, offset, ReadOpenText);
            if (hover == null)
                return null;
            return new LspProtocol.Hover(new LspProtocol.MarkupContent("markdown", hover.Markdown),
                ToRange(analysis, hover.Offset, hover.Length));
        }

        [JsonRpcMethod("textDocument/definition", UseSingleObjectParameterDeserialization = true)]
        public LspProtocol.Location Definition(LspProtocol.DefinitionParams @params)
        {
            return Answer("definition", null, () => DefinitionCore(@params));
        }

        private LspProtocol.Location DefinitionCore(LspProtocol.DefinitionParams @params)
        {
            var uri = @params.TextDocument.Uri;
            var analysis = EnsureAnalyzed(uri, out var service);
            if (analysis == null)
                return null;
            int offset = analysis.Lines.PositionToOffset(@params.Position.Line, @params.Position.Character);
            var target = service.DefinitionSnapshot(analysis, offset, ReadOpenText);
            if (target == null)
                return null;

            var (sl, sc) = target.Lines.OffsetToPosition(target.Offset);
            var (el, ec) = target.Lines.OffsetToPosition(target.Offset + target.Length);
            return new LspProtocol.Location(PathToUri(target.SourcePath),
                new LspProtocol.Range(new LspProtocol.Position(sl, sc), new LspProtocol.Position(el, ec)));
        }

        private string ReadOpenText(string path)
        {
            // VS Code can encode the same file URI differently from PathToUri (e.g. the drive colon).
            path = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var pair in _buffers)
            {
                if (string.Equals(UriToPath(pair.Key), path, comparison))
                    return pair.Value.Text;
            }
            return null;
        }

        [JsonRpcMethod("textDocument/semanticTokens/full", UseSingleObjectParameterDeserialization = true)]
        public LspProtocol.SemanticTokens SemanticTokensFull(LspProtocol.SemanticTokensParams @params)
        {
            return Answer("semantic tokens", new LspProtocol.SemanticTokens(Array.Empty<int>()), () =>
            {
                var analysis = EnsureAnalyzed(@params.TextDocument.Uri);
                return new LspProtocol.SemanticTokens(analysis == null
                    ? Array.Empty<int>()
                    : SemanticTokensBuilder.Build(analysis));
            });
        }

        private void ScheduleDebounced(string uri)
        {
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            _debounce.AddOrUpdate(uri, cts, (_, old) =>
            {
                old.Cancel();
                old.Dispose();
                return cts;
            });
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(DebounceMs, token).ConfigureAwait(false);
                    AnalyzeAndPublish(uri);
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        private DocumentAnalysis EnsureAnalyzed(string uri) => EnsureAnalyzed(uri, out _);

        private DocumentAnalysis EnsureAnalyzed(string uri, out HeddleLanguageService service)
        {
            Func<DocumentAnalysis> analyze;
            lock (_lifecycleGate)
            {
                service = _service;
                if (service == null || !_buffers.TryGetValue(uri, out var buffer))
                    return null;
                var path = UriToPath(uri);
                var existing = service.GetAnalysis(path);
                if (existing != null && existing.Version == buffer.Version && ReferenceEquals(existing.Text, buffer.Text))
                    return existing;
                analyze = service.PrepareAnalysis(path, buffer.Text, buffer.Version);
            }
            return analyze();
        }

        private void AnalyzeAndPublish(string uri)
        {
            HeddleLanguageService service;
            Func<DocumentAnalysis> analyze;
            (string Text, int Version) buffer;
            lock (_lifecycleGate)
            {
                service = _service;
                if (service == null || !_buffers.TryGetValue(uri, out buffer))
                    return;
                analyze = service.PrepareAnalysis(UriToPath(uri), buffer.Text, buffer.Version);
            }

            LspProtocol.Diagnostic[] diagnostics;
            string failure = null;
            try
            {
                var analysis = analyze();
                diagnostics = analysis.Diagnostics.Select(d => ToLspDiagnostic(analysis, d)).ToArray();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                diagnostics = Array.Empty<LspProtocol.Diagnostic>();
                failure = $"Analysis of {uri} failed, so its diagnostics were cleared: {e.GetType().Name}: {e.Message}";
            }

            // A settings change replaces the service without changing document versions.
            // Check both identities and queue the notification under the same lock as
            // reload and close. A stale failure must not clear current diagnostics either.
            lock (_lifecycleGate)
            {
                if (!ReferenceEquals(service, _service) || !_buffers.TryGetValue(uri, out var current) ||
                    current.Version != buffer.Version || !ReferenceEquals(current.Text, buffer.Text))
                    return;
                if (failure != null)
                    LogSink(failure);
                PublishDiagnostics(uri, buffer.Version, diagnostics);
            }
        }

        private void PublishDiagnostics(string uri, int? version, LspProtocol.Diagnostic[] diagnostics)
        {
            _rpc?.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics",
                new LspProtocol.PublishDiagnosticsParams { Uri = uri, Version = version, Diagnostics = diagnostics });
        }

        private LspProtocol.Diagnostic ToLspDiagnostic(DocumentAnalysis analysis, HeddleDiagnostic d)
        {
            var message = d.Fix != null ? $"{d.Message}\nFix: {d.Fix}" : d.Message;
            return new LspProtocol.Diagnostic
            {
                Range = ToRange(analysis, d.Offset, d.Length),
                Severity = d.Severity == HeddleDiagnosticSeverity.Warning ? 2 : 1,
                Code = d.Id,
                Source = "heddle",
                Message = message
            };
        }

        private static LspProtocol.CompletionItem ToLspCompletion(DocumentAnalysis analysis, CompletionItem item)
        {
            int kind = item.Kind switch
            {
                CompletionItemKind.Property => 10,
                CompletionItemKind.Definition => 7,
                CompletionItemKind.Extension => 3,
                CompletionItemKind.Function => 3,
                CompletionItemKind.Prop => 5,
                _ => 14
            };
            return new LspProtocol.CompletionItem
            {
                Label = item.Label,
                Kind = kind,
                Detail = item.Detail,
                InsertText = item.InsertText,
                TextEdit = item.Replacement is { } edit
                    ? new LspProtocol.TextEdit(ToRange(analysis, edit.Start, edit.Length), item.InsertText)
                    : null,
                AdditionalTextEdits = item.RegionEdit is { BaseStart: int start } paired
                    ? new[] { new LspProtocol.TextEdit(ToRange(analysis, start, paired.BaseLength), item.Label) }
                    : null
            };
        }

        private static LspProtocol.Range ToRange(DocumentAnalysis analysis, int offset, int length)
        {
            var (sl, sc) = analysis.Lines.OffsetToPosition(offset);
            var (el, ec) = analysis.Lines.OffsetToPosition(offset + length);
            return new LspProtocol.Range(new LspProtocol.Position(sl, sc), new LspProtocol.Position(el, ec));
        }

        /// <summary>Forwards workspace-configuration warnings to the client's log. A configuration error keeps
        /// the option's default and logs a message; it never becomes a diagnostic and never stops analysis.</summary>
        private void LogConfigurationMessages(HeddleLanguageServiceOptions options)
        {
            if (options?.ConfigurationMessages == null)
                return;
            foreach (var message in options.ConfigurationMessages)
                LogSink(message);
        }

        private void LogSink(string message)
        {
            _rpc?.NotifyWithParameterObjectAsync("window/logMessage",
                new LspProtocol.LogMessageParams(3, message));
        }

        private static HeddleLanguageServiceOptions BuildOptions(string root, JsonElement? settings)
        {
            // Precedence: .heddle-lsp.json > client settings > bare workspace.
            var filePath = string.IsNullOrEmpty(root)
                ? WorkspaceConfig.FileName
                : Path.Combine(root, WorkspaceConfig.FileName);
            if (File.Exists(filePath))
                return WorkspaceConfig.ReadFile(root);
            if (settings.HasValue && settings.Value.ValueKind == JsonValueKind.Object)
                return WorkspaceConfig.Read(root, settings.Value.GetRawText());
            return new HeddleLanguageServiceOptions { RootPath = root };
        }

        private static string ResolveWorkspaceRoot(LspProtocol.InitializeParams p)
        {
            var folderUri = p?.WorkspaceFolders != null && p.WorkspaceFolders.Length > 0
                ? p.WorkspaceFolders[0].Uri
                : p?.RootUri;
            return string.IsNullOrEmpty(folderUri) ? null : UriToPath(folderUri);
        }

        internal static string UriToPath(string uri)
        {
            if (string.IsNullOrEmpty(uri))
                return uri;
            if (uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var path = new Uri(uri).LocalPath;
                    // VS Code escapes the drive colon (file:///c%3A/...), so Uri leaves a leading slash.
                    if (OperatingSystem.IsWindows() && path.StartsWith('/') &&
                        Path.IsPathFullyQualified(path.AsSpan(1)))
                        return Path.GetFullPath(path.Substring(1));
                    return path;
                }
                catch { return uri; }
            }

            return uri;
        }

        internal static string PathToUri(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            try { return new Uri(Path.GetFullPath(path)).AbsoluteUri; }
            catch { return path; }
        }
    }
}
