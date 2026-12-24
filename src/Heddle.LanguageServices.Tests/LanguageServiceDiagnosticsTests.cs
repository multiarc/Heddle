using System;
using System.IO;
using System.Linq;
using Heddle.Data;
using Heddle.LanguageServices;
using Heddle.Runtime;
using Xunit;

namespace Heddle.LanguageServices.Tests
{
    /// <summary>
    /// Diagnostics projection scenarios: engine <c>HED*</c> diagnostics are projected with ID + span,
    /// imported diagnostics are re-anchored to the import site, and exported functions are resolved (no false HED1001).
    /// </summary>
    public class LanguageServiceDiagnosticsTests
    {
        private const string Path = "doc.heddle";
        private static string CorpusDir => System.IO.Path.Combine(AppContext.BaseDirectory, "Corpus");

        private static DocumentAnalysis Analyze(string template, bool typed = true, string rootPath = null)
        {
            var service = typed ? CorpusFixture.NewTypedService(rootPath) : CorpusFixture.NewTypelessService(rootPath);
            try
            {
                return service.Analyze(Path, template, 1);
            }
            finally
            {
                service.Dispose();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DelayedPartialDiagnosticsUseTheOutermostImportOffset(bool missing)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                void Write(string file, string text) => File.WriteAllText(System.IO.Path.Combine(root.FullName, file), text);
                Write("a.heddle", "mid @<<{{b.heddle}}");
                Write("b.heddle", "@partial(){{leaf.heddle}}");
                if (!missing)
                    Write("leaf.heddle", "<a href=\"@(1)\">x</a>");
                const string text = "prefix @<<{{a.heddle}}";
                var diagnostic = Assert.Single(Analyze(text, typed: false, rootPath: root.FullName).Diagnostics);
                Assert.Equal("leaf.heddle", diagnostic.ImportedFrom);
                Assert.Equal(text.IndexOf("@<<", StringComparison.Ordinal), diagnostic.Offset);
                Assert.Equal(0, diagnostic.Length);
                Assert.Equal(missing ? HeddleDiagnosticSeverity.Error : HeddleDiagnosticSeverity.Warning, diagnostic.Severity);
            }
            finally
            {
                root.Delete(true);
            }
        }

        [Fact]
        public void HiddenCommentDoesNotMaskScriptContext()
        {
            const string text = "@*abcdefgh*@<script>@(1){{placeholder}}</script>";
            var warning = Assert.Single(Analyze(text, typed: false).Diagnostics, d => d.Id == "HED2004");
            Assert.Contains("<script>", warning.Message);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BrokenPartialDoesNotSuppressItsSiblings(bool missingFirst)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(System.IO.Path.Combine(root.FullName, "wrapper.heddle"), "@partial(){{leaf.heddle}}");
                File.WriteAllText(System.IO.Path.Combine(root.FullName, "leaf.heddle"), "@(Missing)");
                const string missing = "@partial(){{absent.heddle}} ";
                const string nested = "@partial(){{wrapper.heddle}} ";
                var text = missingFirst ? missing + nested : nested + missing;
                var snapshot = Analyze(text, typed: false, rootPath: root.FullName);
                Assert.Equal(2, snapshot.Diagnostics.Count);
                Assert.Contains(snapshot.Diagnostics, d => d.ImportedFrom == "absent.heddle");
                Assert.Contains(snapshot.Diagnostics, d => d.ImportedFrom == "leaf.heddle" &&
                    d.Id == "HED0001" && d.Offset == text.IndexOf(nested, StringComparison.Ordinal) + 1);
            }
            finally
            {
                root.Delete(true);
            }
        }

        [Fact]
        public void RepeatedBrokenPartialsReportOneErrorAtEachSite()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                const int count = 512;
                const string call = "@partial(){{leaf.heddle}} ";
                File.WriteAllText(System.IO.Path.Combine(root.FullName, "leaf.heddle"), "@(Missing)");
                string text = string.Concat(Enumerable.Repeat(call, count));
                var snapshot = Analyze(text, typed: false, rootPath: root.FullName);
                var errors = snapshot.Diagnostics.Where(d => d.Id == "HED0001").ToArray();
                Assert.Equal(count, errors.Length);
                Assert.Equal(Enumerable.Range(0, count).Select(i => i * call.Length + 1),
                    errors.Select(error => error.Offset).OrderBy(offset => offset));
            }
            finally
            {
                root.Delete(true);
            }
        }

        [Fact]
        public void MissingPartialHasOneDiagnosticAtTheRootSite()
        {
            const string text = "before @partial(){{trycompile-parity-missing}}";
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions
            {
                RootPath = CorpusDir,
                FileNamePostfix = ".heddle"
            });
            var snapshot = service.Analyze(Path, text, 1);
            Assert.False(snapshot.CSharpTierUsed);
            var error = Assert.Single(snapshot.Diagnostics);
            Assert.Equal(HeddleDiagnosticSeverity.Error, error.Severity);
            Assert.Contains("File not found", error.Message);
            Assert.Equal("trycompile-parity-missing.heddle", error.ImportedFrom);
            Assert.Equal(text.IndexOf("partial", StringComparison.Ordinal), error.Offset);
            Assert.Equal(0, error.Length);
        }

        [Theory]
        [InlineData("")]
        [InlineData(".heddle")]
        public void MalformedPartialPathDoesNotEndAnalysis(string postfix)
        {
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions
            {
                RootPath = CorpusDir,
                FileNamePostfix = postfix
            });
            var error = Assert.Single(service.Analyze(Path, "@partial(){{bad\0name}}", 1).Diagnostics);
            Assert.Contains("File not found", error.Message);
            Assert.Empty(service.Analyze(Path, "valid", 2).Diagnostics);
        }

        [Theory]
        [InlineData("", "child.heddle", "leaf.heddle")]
        [InlineData(".heddle", "child", "leaf")]
        public void NestedPartialsRetainDeepestOriginAndRootSite(string postfix, string child, string leaf)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                void Write(string name, string body) =>
                    File.WriteAllText(System.IO.Path.Combine(root.FullName, name + postfix), body);
                Write(child, "spacer @partial(){{" + leaf + "}}");
                Write(leaf, "@(Missing)");
                using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions
                {
                    RootPath = root.FullName,
                    FileNamePostfix = postfix,
                    MaxRecursionCount = 1 // Only definition recursion is capped by this option.
                });
                string text = "root prefix @partial(){{" + child + "}}";
                var error = Assert.Single(service.Analyze(Path, text, 1).Diagnostics);
                Assert.Equal("HED0001", error.Id);
                Assert.Equal("leaf.heddle", error.ImportedFrom);
                Assert.Equal(text.IndexOf("partial", StringComparison.Ordinal), error.Offset);
                Assert.Equal(0, error.Length);
                Write(leaf, "<a href=\"@(1)\">x</a>");
                var warning = Assert.Single(service.Analyze(Path, text, 2).Diagnostics);
                Assert.Equal("HED2004", warning.Id);
                Assert.Equal("leaf.heddle", warning.ImportedFrom);
                Assert.Equal(error.Offset, warning.Offset);
                Write(leaf, "valid");
                Assert.Empty(service.Analyze(Path, text + text, 3).Diagnostics);
            }
            finally
            {
                root.Delete(true);
            }
        }

        [Fact]
        public void CSharpPassInsidePartialCountsForTheAnalysis()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(System.IO.Path.Combine(root.FullName, "child.heddle"), "@(@ new System.Object())");
                using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions
                {
                    RootPath = root.FullName,
                    ExpressionMode = ExpressionMode.FullCSharp
                });
                var snapshot = service.Analyze(Path, "@partial(){{child.heddle}}", 1);
                Assert.Empty(snapshot.Diagnostics);
                Assert.True(snapshot.CSharpTierUsed);
                // A fresh symbol forces the Roslyn preparse, even though no method can be emitted.
                string unknown = "no_such_member_" + Guid.NewGuid().ToString("N");
                File.WriteAllText(System.IO.Path.Combine(root.FullName, "child.heddle"), "@(@ " + unknown + ")");
                var invalid = service.Analyze(Path, "@partial(){{child.heddle}}", 2);
                Assert.True(invalid.CSharpTierUsed);
                Assert.Contains(invalid.Diagnostics, d => d.ImportedFrom == "child.heddle" &&
                    d.Message.Contains(unknown));
            }
            finally
            {
                root.Delete(true);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CyclicAndDeepPartialGraphsAreBounded(bool cycle)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                for (int i = 0; i < (cycle ? 2 : 72); i++)
                {
                    string child = cycle && i == 1 ? "./0" : (i + 1).ToString();
                    File.WriteAllText(System.IO.Path.Combine(root.FullName, i + ".heddle"), "@partial(){{" + child + "}}");
                }
                using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions
                {
                    RootPath = root.FullName,
                    FileNamePostfix = ".heddle"
                });
                const string text = "root prefix @partial(){{0}}";
                var error = Assert.Single(service.Analyze(Path, text, 1).Diagnostics);
                Assert.Contains(cycle ? "cycle" : "too deeply", error.Message);
                Assert.Equal(text.IndexOf("partial", StringComparison.Ordinal), error.Offset);
                Assert.Empty(service.Analyze(Path, "valid", 2).Diagnostics);
                if (cycle)
                {
                    using var template = new HeddleTemplate(text, new CompileContext(new TemplateOptions
                    {
                        RootPath = root.FullName,
                        FileNamePostfix = ".heddle"
                    }));
                    Assert.False(template.CompileResult.Success);
                    Assert.Contains("cycle", Assert.Single(template.CompileResult.ErrorList).Error);
                }
            }
            finally
            {
                root.Delete(true);
            }
        }

        [Fact]
        public void MemberTypoProducesHed0001AtSpan()
        {
            var a = Analyze("@model(){{Corpus.Blog}}\n@(Nonexistent)");
            var d = a.Diagnostics.FirstOrDefault(x => x.Message.Contains("Nonexistent"));
            Assert.NotNull(d);
            Assert.Equal("HED0001", d.Id);
            Assert.Equal(HeddleDiagnosticSeverity.Error, d.Severity);
            Assert.True(d.Length > 0);
        }

        [Fact]
        public void UnclosedBlockProducesHed0003()
        {
            var a = Analyze("@list(x){{ unterminated");
            Assert.Contains(a.Diagnostics, x => x.Id == "HED0003");
        }

        [Fact]
        public void ScannedExportedFunctionCallDrawsNoHed1001()
        {
            // titlecase is a scanned export registered in the workspace registry, so the engine resolves it.
            var a = Analyze("@model(){{Corpus.Blog}}\n@(titlecase(Title))");
            Assert.DoesNotContain(a.Diagnostics, x => x.Id == "HED1001");
        }

        [Fact]
        public void UnknownFunctionStillDrawsHed1001()
        {
            var a = Analyze("@model(){{Corpus.Blog}}\n@(nosuchfunc(Title))");
            Assert.Contains(a.Diagnostics, x => x.Id == "HED1001");
        }

        [Fact]
        public void ImportedSyntaxErrorReAnchorsToImportSite()
        {
            var a = Analyze("@<<{{broken-lib.heddle}}", rootPath: CorpusDir);
            var d = a.Diagnostics.FirstOrDefault(x => x.ImportedFrom != null);
            Assert.NotNull(d);
            Assert.Contains("broken-lib.heddle", d.ImportedFrom);
            Assert.StartsWith("imported '", d.Message);
            Assert.Equal(0, d.Offset);   // zero-width anchor at the @<< site (document start)
            Assert.Equal(0, d.Length);
        }

        /// <summary>
        /// A syntax error inside an import must cost the importing document nothing: its own diagnostics stay,
        /// in their order and first, and the import's are attributed to the import and anchored at its site.
        /// The import is parsed twice when it has a syntax error, and the second parse once dropped every
        /// diagnostic collected so far — the importer's included — and with them the mark the attribution
        /// starts from.
        /// </summary>
        [Fact]
        public void ASyntaxErrorInAnImportKeepsTheImportersDiagnosticsAndIsAttributedToTheImport()
        {
            const string own = "@%<x:nosuch>{{X}}%@";
            var alone = Analyze(own + "tail", rootPath: CorpusDir);
            Assert.NotEmpty(alone.Diagnostics);

            var a = Analyze(own + "@<<{{broken-lib.heddle}}tail", rootPath: CorpusDir);

            Assert.True(a.Diagnostics.Count > alone.Diagnostics.Count,
                string.Join(" | ", a.Diagnostics.Select(x => x.Id + "@" + x.Offset + " " + x.ImportedFrom)));
            for (int i = 0; i < alone.Diagnostics.Count; i++)
            {
                Assert.Equal(alone.Diagnostics[i].Id, a.Diagnostics[i].Id);
                Assert.Equal(alone.Diagnostics[i].Offset, a.Diagnostics[i].Offset);
                Assert.Null(a.Diagnostics[i].ImportedFrom);
            }

            foreach (var imported in a.Diagnostics.Skip(alone.Diagnostics.Count))
            {
                Assert.Contains("broken-lib.heddle", imported.ImportedFrom);
                Assert.Equal(own.Length, imported.Offset);
                Assert.Equal(0, imported.Length);
            }
        }

        /// <summary>
        /// A buffer whose import does not exist yet is an ordinary editing state — the path is half typed, or the
        /// file is mid-rename. The read runs inside the parse tree walk, which the analyzer's own guard does not
        /// cover, so it threw straight out of the analysis and the document got no diagnostics at all: not for the
        /// missing import, and not for anything else in it either.
        /// </summary>
        [Fact]
        public void AMissingImportIsReportedInsteadOfEndingTheAnalysis()
        {
            var a = Analyze("@model(){{Corpus.Blog}}\n@<<{{no-such-lib.heddle}}@\\\n@(Nonexistent)",
                rootPath: CorpusDir);

            Assert.Contains(a.Diagnostics, x => x.Id == "HED4009");
            // The rest of the document is still analysed.
            Assert.Contains(a.Diagnostics, x => x.Id == "HED0001");
        }

        // ---- Extension parameters surface transitively through HeddleCompiler.Compile ----

        [Fact]
        public void ParameterDeclaringExtensionCallCompilesCleanInLsp()
        {
            var a = Analyze("@model(){{Corpus.Blog}}\n@gridlsp(Title, columns: 4)");
            Assert.Empty(a.Diagnostics);
        }

        [Fact]
        public void UnknownExtensionParameterProducesHed5001InLsp()
        {
            var a = Analyze("@model(){{Corpus.Blog}}\n@gridlsp(Title, rows: 4)");
            var d = a.Diagnostics.FirstOrDefault(x => x.Id == "HED5001");
            Assert.NotNull(d);
            Assert.Equal(HeddleDiagnosticSeverity.Error, d.Severity);
        }

        [Fact]
        public void NamedArgsOnParameterLessExtensionProduceHed5005InLsp()
        {
            var a = Analyze("@model(){{Corpus.Blog}}\n@badge(Title, p: 1)");
            Assert.Contains(a.Diagnostics, x => x.Id == "HED5005");
        }

        [Fact]
        public void CleanTemplateHasNoDiagnostics()
        {
            var a = Analyze("@model(){{Corpus.Blog}}\n@(Title)");
            Assert.Empty(a.Diagnostics);
        }
    }
}
