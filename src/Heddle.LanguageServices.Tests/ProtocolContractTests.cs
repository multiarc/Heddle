using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Heddle.LanguageServer;
using Heddle.LanguageServer.Protocol;
using Nerdbank.Streams;
using StreamJsonRpc;
using Xunit;

namespace Heddle.LanguageServices.Tests
{
    /// <summary>
    /// LSP protocol contract: the real <c>LspServer</c> driven over an in-proc <c>FullDuplexStream.CreatePair()</c>.
    /// Tests initialize handshake, didOpen → publishDiagnostics with <c>HED*</c> codes, didClose clears diagnostics,
    /// completion, semantic-token output, and shutdown/exit.
    /// </summary>
    public class ProtocolContractTests : IAsyncLifetime
    {
        private JsonRpc _clientRpc;
        private JsonRpc _serverRpc;
        private LspServer _server;
        private ClientSink _sink;

        private sealed class ClientSink
        {
            public readonly System.Collections.Concurrent.BlockingCollection<PublishDiagnosticsParams> Published =
                new System.Collections.Concurrent.BlockingCollection<PublishDiagnosticsParams>();

            [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
            public void Publish(PublishDiagnosticsParams p) => Published.Add(p);

            public readonly System.Collections.Concurrent.ConcurrentQueue<string> Logged =
                new System.Collections.Concurrent.ConcurrentQueue<string>();

            [JsonRpcMethod("window/logMessage", UseSingleObjectParameterDeserialization = true)]
            public void Log(LogMessageParams p) => Logged.Enqueue(p.Message);
        }

        private PublishDiagnosticsParams TakePublished()
        {
            if (!_sink.Published.TryTake(out var value, TimeSpan.FromSeconds(15)))
                throw new TimeoutException("no publishDiagnostics received within 15s");
            return value;
        }

        public ValueTask InitializeAsync()
        {
            var pair = FullDuplexStream.CreatePair();
            _server = new LspServer();
            var serverFormatter = new SystemTextJsonFormatter();
            Program.ConfigureFormatter(serverFormatter);
            _serverRpc = new JsonRpc(new HeaderDelimitedMessageHandler(pair.Item1, pair.Item1, serverFormatter));
            _server.Attach(_serverRpc);
            _serverRpc.AddLocalRpcTarget(_server, new JsonRpcTargetOptions { AllowNonPublicInvocation = false });
            _serverRpc.StartListening();

            _sink = new ClientSink();
            var clientFormatter = new SystemTextJsonFormatter();
            Program.ConfigureFormatter(clientFormatter);
            _clientRpc = new JsonRpc(new HeaderDelimitedMessageHandler(pair.Item2, pair.Item2, clientFormatter));
            _clientRpc.AddLocalRpcTarget(_sink, new JsonRpcTargetOptions { AllowNonPublicInvocation = false });
            _clientRpc.StartListening();
            return default;
        }

        public ValueTask DisposeAsync()
        {
            _clientRpc?.Dispose();
            _serverRpc?.Dispose();
            return default;
        }

        private static JsonElement EmptyObject() => JsonSerializer.Deserialize<JsonElement>("{}");

        private Task<InitializeResult> InitAsync() =>
            _clientRpc.InvokeWithParameterObjectAsync<InitializeResult>("initialize",
                new InitializeParams { Capabilities = EmptyObject() });

        [Theory]
        [InlineData(@"\§u0061")]
        [InlineData(@"\u00§61")]
        [InlineData(@"a\u00§62c")]
        [InlineData(@"a\U000000§62c")]
        [InlineData(@"\U0000006§1\u0062")]
        public async Task ExpressionCompletionReplacesTheEntireEscapedIdentifier(string marked)
        {
            const string uri = "file:///escaped.heddle";
            var (text, offset) = CorpusFixture.At("@(" + marked + ")");
            await InitAsync();
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, text)));
            TakePublished();
            var items = await _clientRpc.InvokeWithParameterObjectAsync<Heddle.LanguageServer.Protocol.CompletionItem[]>(
                "textDocument/completion", new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier(uri), Position = new Position(0, offset)
                });
            var edit = Assert.Single(items, i => i.Label == "true").TextEdit;
            Assert.NotNull(edit);
            string edited = text.Substring(0, edit.Range.Start.Character) + edit.NewText + text.Substring(edit.Range.End.Character);
            Assert.Equal("@(true)", edited);
            using var service = CorpusFixture.NewTypelessService();
            Assert.Empty(service.Analyze("escaped.heddle", edited, 2).Diagnostics);
        }

        [Theory]
        [InlineData("st§: \"wide\"", "style: \"wide\"")]
        [InlineData("st§le @* keep *@ : \"wide\"", "style @* keep *@ : \"wide\"")]
        [InlineData("§: \"wide\"", "style: \"wide\"")]
        [InlineData("st§", "style: ")]
        [InlineData("st§: ", "style: ")]
        public async Task AcceptingAPropCompletionReplacesTheIdentifierAndPreservesAnExistingColon(string marked, string expected)
        {
            const string uri = "file:///props.heddle";
            const string prefix = "@%<card(style: string = \"plain\")>{{X}}%@@card(";
            var (text, offset) = CorpusFixture.At(prefix + marked + ")");
            await InitAsync();
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, text)));
            TakePublished();
            var items = await _clientRpc.InvokeWithParameterObjectAsync<Heddle.LanguageServer.Protocol.CompletionItem[]>(
                "textDocument/completion", new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier(uri), Position = new Position(0, offset)
                });
            var choice = Assert.Single(items, i => i.Label == "style");
            var edit = choice.TextEdit;
            Assert.NotNull(edit);
            Assert.Equal(prefix.Length, edit.Range.Start.Character);
            Assert.Equal(marked.Contains(':') ? "style" : "style: ", edit.NewText);
            var edited = text.Substring(0, edit.Range.Start.Character) + edit.NewText + text.Substring(edit.Range.End.Character);
            Assert.Equal(prefix + expected + ")", edited);
            if (expected.EndsWith(": ", StringComparison.Ordinal))
                edited = edited.Insert(edited.Length - 1, "\"wide\"");
            using var service = CorpusFixture.NewTypelessService();
            Assert.Empty(service.Analyze("props.heddle", edited, 2).Diagnostics);
        }

        [Theory]
        [InlineData(@"he§\u0061d:he\u0061d", "foot", "foot:foot")]
        [InlineData(@"he\U00000061§d:he\U00000061d", "foot", "foot:foot")]
        [InlineData("§", "foot", "foot:foot")]
        [InlineData("he§:head", "foot", "foot:foot")]
        [InlineData("§:head", "foot", "foot:foot")]
        [InlineData("he§:", "foot", "foot:foot")]
        [InlineData(" he§ad:head", "foot", " foot:foot")]
        [InlineData("he§ad:head", "foot", "foot:foot")]
        [InlineData("head§:head", "head", "head:head")]
        [InlineData("he§ad : head", "foot", "foot : foot")]
        [InlineData("he§ad:head @*keep*@", "foot", "foot:foot @*keep*@")]
        [InlineData("he§ad @*keep*@ : head", "foot", "foot @*keep*@ : foot")]
        [InlineData("he§", "head", "head:head")]
        public async Task AcceptingRegionCompletionReplacesBothNames(string marked, string choice, string expected)
        {
            const string uri = "file:///fill.heddle";
            const string panel = "@%<panel>{{@%<:head>{{H}}<:foot>{{F}}%@@head()}} :: object%@";
            var (text, offset) = CorpusFixture.At(panel + "@panel(){{@%<" + marked + ">{{Y}}%@}}");
            await InitAsync();
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, text)));
            TakePublished();
            var items = await _clientRpc.InvokeWithParameterObjectAsync<Heddle.LanguageServer.Protocol.CompletionItem[]>(
                "textDocument/completion", new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier(uri), Position = new Position(0, offset)
                });
            var item = Assert.Single(items, entry => entry.Label == choice);
            Assert.NotNull(item.TextEdit);
            string Apply(string s, Heddle.LanguageServer.Protocol.TextEdit edit) =>
                s.Substring(0, edit.Range.Start.Character) + edit.NewText + s.Substring(edit.Range.End.Character);
            if (item.AdditionalTextEdits != null)
                text = Apply(text, Assert.Single(item.AdditionalTextEdits));
            text = Apply(text, item.TextEdit);
            Assert.Equal(panel + "@panel(){{@%<" + expected + ">{{Y}}%@}}", text);
            using var service = CorpusFixture.NewTypelessService();
            Assert.Empty(service.Analyze("fill.heddle", text, 2).Diagnostics);
        }

        [Fact]
        public async Task InitializeAdvertisesCapabilities()
        {
            var result = await InitAsync();
            Assert.Equal("heddle-lsp", result.ServerInfo.Name);
            Assert.Equal(1, result.Capabilities.TextDocumentSync.Change);
            Assert.True(result.Capabilities.HoverProvider);
            Assert.True(result.Capabilities.DefinitionProvider);
            Assert.Contains("@", result.Capabilities.CompletionProvider.TriggerCharacters);
            Assert.Contains(".", result.Capabilities.CompletionProvider.TriggerCharacters);
            Assert.Equal(6, result.Capabilities.SemanticTokensProvider.Legend.TokenTypes.Length);
        }

        [Fact]
        public async Task DidOpenPublishesDiagnosticsWithCode()
        {
            await InitAsync();
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem("file:///doc.heddle", "heddle", 1, "@(Nonexistent)")));

            var published = TakePublished();
            Assert.Equal("file:///doc.heddle", published.Uri);
            Assert.Contains(published.Diagnostics, d => d.Code == "HED0001" && d.Severity == 1);
        }

        [Fact]
        public async Task DidCloseClearsDiagnostics()
        {
            await InitAsync();
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem("file:///doc.heddle", "heddle", 1, "@(X)")));
            TakePublished(); // the open publish

            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didClose",
                new DidCloseTextDocumentParams(new TextDocumentIdentifier("file:///doc.heddle")));
            var cleared = TakePublished();
            Assert.Empty(cleared.Diagnostics);
        }

        [Fact]
        public async Task SemanticTokensWalkthroughMatchesSpec()
        {
            await InitAsync();
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem("file:///t.heddle", "heddle", 1, "@(Name)\n@* hi *@")));
            TakePublished();

            var tokens = await _clientRpc.InvokeWithParameterObjectAsync<SemanticTokens>(
                "textDocument/semanticTokens/full",
                new SemanticTokensParams(new TextDocumentIdentifier("file:///t.heddle")));
            Assert.Equal(new[] { 0, 0, 1, 4, 0, 0, 2, 4, 0, 0, 1, 0, 8, 5, 0 }, tokens.Data);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(1)]
        public void EarlierDebounceCannotOverwriteNewerAnalysis(int nextVersion)
        {
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions());
            var delayed = service.PrepareAnalysis("doc.heddle", "@if(true){{a}}", 1);
            var current = service.Analyze("doc.heddle", "@if(false){{b}}", nextVersion);
            var original = delayed();
            Assert.Equal("@if(true){{a}}", original.Text);
            Assert.Same(current, service.GetAnalysis("doc.heddle"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DelayedWorkCannotRestoreAClosedBuffer(bool reopen)
        {
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions());
            var delayed = service.PrepareAnalysis("doc.heddle", "discarded", 1);
            service.Close("doc.heddle");
            var current = reopen ? service.Analyze("doc.heddle", "saved", 1) : null;
            delayed();
            Assert.Same(current, service.GetAnalysis("doc.heddle"));
        }

        [Fact]
        public async Task InvalidAssemblyPathDoesNotAbortStartupOrReload()
        {
            var settings = JsonSerializer.SerializeToElement(new { assemblies = new[] { "bad\0.dll" } });
            await _clientRpc.InvokeWithParameterObjectAsync<InitializeResult>("initialize",
                new InitializeParams { Capabilities = EmptyObject(), InitializationOptions = settings });
            const string uri = "file:///path-test.heddle";
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, "@(Nonexistent)")));
            Assert.Contains(TakePublished().Diagnostics, d => d.Code == "HED0001");
            await _clientRpc.NotifyWithParameterObjectAsync("workspace/didChangeConfiguration",
                new DidChangeConfigurationParams(settings));
            Assert.Contains(TakePublished().Diagnostics, d => d.Code == "HED0001");
            Assert.Contains(_sink.Logged, message => message.Contains("assemblies"));
        }

        [Fact]
        public async Task ConfigurationChangeDuringAnalysisCannotRepublishOldDiagnostics()
        {
            // Trigger a synchronous reconfiguration during analysis. A subsequent publication
            // for a different file acts as a barrier without relying on debounce timing.
            using var workspace = new SynthesizedWorkspace();
            const string key = "Heddle.Tests.ReconfigureDuringAnalysis";
            var assembly = workspace.Emit("ReconfigureDuringAnalysis",
                "[assembly: Heddle.Attributes.ExportExtensions(typeof(Refresh.Change))] namespace Refresh { " +
                "[Heddle.Attributes.ExtensionName(\"reconfigureprobe\")] public class Change : Heddle.Core.AbstractExtension { " +
                "public Change() { (System.AppContext.GetData(\"" + key + "\") as System.Action)?.Invoke(); } " +
                "public override object ProcessData(in Heddle.Data.Scope scope) => null; " +
                "public override void RenderData(in Heddle.Data.Scope scope) { } } }", SynthesizedWorkspace.RealEngine);
            await _clientRpc.InvokeWithParameterObjectAsync<InitializeResult>("initialize",
                new InitializeParams { Capabilities = EmptyObject(),
                    InitializationOptions = JsonSerializer.SerializeToElement(new { assemblies = new[] { assembly } }) });
            bool refreshed = false;
            try
            {
                AppContext.SetData(key, (Action)(() =>
                {
                    AppContext.SetData(key, null);
                    _server.DidChangeConfiguration(new DidChangeConfigurationParams(EmptyObject()));
                    refreshed = true;
                }));
                const string uri = "file:///refresh.heddle";
                _server.DidOpen(new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, "@reconfigureprobe()")));
                Assert.True(refreshed);
                const string barrier = "file:///barrier.heddle";
                _server.DidOpen(new DidOpenTextDocumentParams(new TextDocumentItem(barrier, "heddle", 1, "done")));
                Assert.Equal(uri, TakePublished().Uri);
                Assert.Equal(barrier, TakePublished().Uri);
            }
            finally
            {
                AppContext.SetData(key, null);
                _server.Shutdown();
            }
        }

        [Fact]
        public async Task BrokenConfigurationStillPublishesAtStartupAndOnLiveChanges()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string path = Path.Combine(root.FullName, WorkspaceConfig.FileName);
                File.WriteAllText(path, "{");
                string uri = LspServer.PathToUri(Path.Combine(root.FullName, "doc.heddle"));
                await _clientRpc.InvokeWithParameterObjectAsync<InitializeResult>("initialize",
                    new InitializeParams { RootUri = LspServer.PathToUri(root.FullName), Capabilities = EmptyObject() });
                await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                    new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, "@(Nonexistent)")));
                Assert.Contains(TakePublished().Diagnostics, d => d.Code == "HED0001");
                Assert.Contains(_sink.Logged, line => line.Contains("Invalid JSON"));

                File.WriteAllText(path, "[]");
                await _clientRpc.NotifyWithParameterObjectAsync("workspace/didChangeConfiguration",
                    new DidChangeConfigurationParams(EmptyObject()));
                Assert.Contains(TakePublished().Diagnostics, d => d.Code == "HED0001");
                Assert.Contains(_sink.Logged, line => line.Contains("Expected a JSON object"));
            }
            finally
            {
                root.Delete(true);
            }
        }

        [Fact]
        public async Task EmptyClientRootResolvesImportFromWorkspace()
        {
            string root = Path.Combine(AppContext.BaseDirectory, "Corpus");
            string uri = LspServer.PathToUri(Path.Combine(root, "sub", "doc.heddle"));
            await _clientRpc.InvokeWithParameterObjectAsync<InitializeResult>("initialize",
                new InitializeParams
                {
                    RootUri = LspServer.PathToUri(root),
                    Capabilities = EmptyObject(),
                    InitializationOptions = JsonSerializer.SerializeToElement(new { rootPath = "" })
                });
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, "@<<{{layout.heddle}}")));
            TakePublished();
            var location = await _clientRpc.InvokeWithParameterObjectAsync<Location>("textDocument/definition",
                new DefinitionParams(new TextDocumentIdentifier(uri), new Position(0, 7)));
            Assert.Equal(LspServer.PathToUri(Path.Combine(root, "layout.heddle")), location?.Uri);
        }

        [Fact]
        public async Task DefinitionUsesEditedBufferForItsRange()
        {
            await InitAsync();
            string path = Path.GetTempFileName();
            try
            {
                string uri = LspServer.PathToUri(path);
                const string saved = "@%<card>{{X}} :: object%@\n@card()";
                File.WriteAllText(path, saved);
                await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                    new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, saved)));
                TakePublished();
                await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didChange",
                    new DidChangeTextDocumentParams(new VersionedTextDocumentIdentifier(uri, 2),
                        new[] { new TextDocumentContentChangeEvent { Text = "\n" + saved } }));
                Assert.Equal(2, TakePublished().Version);
                var location = await _clientRpc.InvokeWithParameterObjectAsync<Location>("textDocument/definition",
                    new DefinitionParams(new TextDocumentIdentifier(uri), new Position(2, 2)));
                Assert.Equal(1, location.Range.Start.Line);
                Assert.Equal(1, location.Range.End.Line);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData("@card(style: \"x\")", 2, 2)]
        [InlineData("@card(style: \"x\")", 8, 3)]
        [InlineData("@%<fancy:card>{{Y}} :: object%@\n@fancy(style: \"x\")", 9, 3)]
        public async Task ImportedDeclarationTracksUnsavedAndClosedTargets(string call, int callColumn, int expectedLine)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string library = Path.Combine(root.FullName, "cards.heddle");
                string libraryUri = LspServer.PathToUri(library);
                string callerUri = LspServer.PathToUri(Path.Combine(root.FullName, "page.heddle"));
                const string saved = "@%<card(style: string = \"plain\")>{{X}} :: object%@";
                const string edited = "\n\n@%<card(\nstyle: string = \"plain\")>{{X}} :: object%@";
                string caller = "@<<{{cards.heddle}}\n" + call;
                File.WriteAllText(library, saved);
                await _clientRpc.InvokeWithParameterObjectAsync<InitializeResult>("initialize",
                    new InitializeParams { RootUri = LspServer.PathToUri(root.FullName), Capabilities = EmptyObject() });
                foreach (var (uri, text) in new[] { (libraryUri, saved), (callerUri, caller) })
                {
                    await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                        new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, text)));
                    TakePublished();
                }

                await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didChange",
                    new DidChangeTextDocumentParams(new VersionedTextDocumentIdentifier(libraryUri, 2),
                        new[] { new TextDocumentContentChangeEvent { Text = edited } }));
                // Request before waiting for the target's debounced diagnostics.
                var request = new DefinitionParams(new TextDocumentIdentifier(callerUri),
                    new Position(caller.Split('\n').Length - 1, callColumn));
                var location = await _clientRpc.InvokeWithParameterObjectAsync<Location>("textDocument/definition", request);
                Assert.NotNull(location);
                Assert.Equal(libraryUri, location.Uri);
                Assert.Equal(expectedLine, location.Range.Start.Line);

                Assert.Equal(2, TakePublished().Version);
                Assert.Equal(location, await _clientRpc.InvokeWithParameterObjectAsync<Location>(
                    "textDocument/definition", request));

                // The caller remains at version 1 while the library is saved and closed.
                File.WriteAllText(library, edited);
                var document = new TextDocumentIdentifier(libraryUri);
                await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didSave",
                    new DidSaveTextDocumentParams(document));
                await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didClose",
                    new DidCloseTextDocumentParams(document));
                Assert.Equal(libraryUri, TakePublished().Uri);
                Assert.Equal(location, await _clientRpc.InvokeWithParameterObjectAsync<Location>(
                    "textDocument/definition", request));

                // Reading the closed target for navigation must not cache it as an open document.
                File.WriteAllText(library, "\n" + edited);
                var moved = await _clientRpc.InvokeWithParameterObjectAsync<Location>("textDocument/definition", request);
                Assert.Equal(libraryUri, moved.Uri);
                Assert.Equal(expectedLine + 1, moved.Range.Start.Line);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("\n")]
        [InlineData("\r\n")]
        public async Task MultilineCommentOmitsLineBreaksAndEmptyLines(string newline)
        {
            await InitAsync();
            const string uri = "file:///comment.heddle";
            string text = string.Join(newline, "@* hi", "", "bye *@");
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, text)));
            TakePublished();
            var tokens = await _clientRpc.InvokeWithParameterObjectAsync<SemanticTokens>(
                "textDocument/semanticTokens/full", new SemanticTokensParams(new TextDocumentIdentifier(uri)));
            Assert.Equal(new[] { 0, 0, 5, 5, 0, 2, 0, 6, 5, 0 }, tokens.Data);
        }

        [Fact]
        public async Task CompletionReturnsCallableNames()
        {
            await InitAsync();
            await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                new DidOpenTextDocumentParams(new TextDocumentItem("file:///c.heddle", "heddle", 1, "@")));
            TakePublished();

            var items = await _clientRpc.InvokeWithParameterObjectAsync<Heddle.LanguageServer.Protocol.CompletionItem[]>(
                "textDocument/completion",
                new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier("file:///c.heddle"),
                    Position = new Position(0, 1)
                });
            Assert.Contains(items, i => i.Label == "list");
        }

        /// <summary>The server over the wire, started on a workspace built against a newer engine whose export
        /// attribute has a constructor this server lacks, then reconfigured to a workspace that exports a
        /// function. Pins both halves: <c>initialize</c> answers and the version note reaches the client's log,
        /// and the reconfigured workspace's export is offered without a restart.</summary>
        [Fact]
        public async Task AWorkspaceFromANewerEngineInitializesAndAReconfiguredOneOffersItsExports()
        {
            using (var workspace = new SynthesizedWorkspace())
            {
                string newer = workspace.Emit("Heddle",
                    "[assembly: System.Reflection.AssemblyVersion(\"99.0.0.0\")] namespace Heddle.Attributes { " +
                    "[System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)] public class ExportFunctionsAttribute : System.Attribute " +
                    "{ public ExportFunctionsAttribute(string newer, System.Type c) { } } }", subdirectory: "newer");
                string skewed = workspace.Emit("WsCtor",
                    "[assembly: Heddle.Attributes.ExportFunctions(\"x\", typeof(W.Fns))] namespace W { public static class Fns { " +
                    "public static string shout(string s) => s; } public class M { public string Open { get; set; } } }",
                    newer, "newer");
                string exporting = workspace.Emit("Exp",
                    "[assembly: Heddle.Attributes.ExportFunctions(typeof(B.Fns))] namespace B { public static class Fns { " +
                    "public static string shout(string s) => s; } public class M { public string Open { get; set; } } }",
                    SynthesizedWorkspace.RealEngine);

                var result = await _clientRpc.InvokeWithParameterObjectAsync<InitializeResult>("initialize",
                    new InitializeParams
                    {
                        Capabilities = EmptyObject(),
                        InitializationOptions = JsonSerializer.SerializeToElement(new { assemblies = new[] { skewed } })
                    });
                Assert.Equal("heddle-lsp", result.ServerInfo.Name);

                await _clientRpc.NotifyWithParameterObjectAsync("textDocument/didOpen",
                    new DidOpenTextDocumentParams(new TextDocumentItem("file:///s.heddle", "heddle", 1, "@model(){{B.M}} @()")));
                TakePublished();
                Assert.Contains(_sink.Logged, line => line.Contains("99.0.0.0"));

                await _clientRpc.NotifyWithParameterObjectAsync("workspace/didChangeConfiguration",
                    new DidChangeConfigurationParams(JsonSerializer.SerializeToElement(new { assemblies = new[] { exporting } })));
                TakePublished();

                var items = await _clientRpc.InvokeWithParameterObjectAsync<Heddle.LanguageServer.Protocol.CompletionItem[]>(
                    "textDocument/completion",
                    new CompletionParams
                    {
                        TextDocument = new TextDocumentIdentifier("file:///s.heddle"),
                        Position = new Position(0, 18)
                    });
                Assert.Contains(items, i => i.Label == "shout");
                Assert.Contains(items, i => i.Label == "Open");
            }
        }

        [Fact]
        public async Task ShutdownThenExitReturnsZero()
        {
            await InitAsync();
            await _clientRpc.InvokeAsync<object>("shutdown");
            Assert.True(_server.ShutdownReceived);
            await _clientRpc.NotifyAsync("exit");
            var code = await _server.ExitCode.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, code);
        }
    }
}
