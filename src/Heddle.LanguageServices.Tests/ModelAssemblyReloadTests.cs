using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Heddle.Data;
using Heddle.LanguageServices;
using Xunit;

namespace Heddle.LanguageServices.Tests
{
    /// <summary>
    /// Collectible AssemblyLoadContext reload: load → analyze → reload → the old model context's
    /// <see cref="WeakReference"/> collects within the GC polling loop. The engine's register/unregister seam
    /// drops the static references that would otherwise pin the context.
    /// </summary>
    public class ModelAssemblyReloadTests
    {
        [Fact]
        public void ReloadPreservesRegistrationOrderUntilTheFirstWorkspaceCloses()
        {
            using var workspace = new SynthesizedWorkspace();
            string Emit(string folder, string member) => workspace.Emit("SharedIdentity",
                "namespace SharedModel { public class M { public string " + member + " { get; set; } } }",
                subdirectory: folder);
            using var first = workspace.Open(Emit("first", "Original"), new List<string>());
            using var second = workspace.Open(Emit("second", "Waiting"), new List<string>());
            AssertVisibleMember(first, "Original");
            AssertVisibleMember(second, "Original");

            first.ReloadModelAssemblies();
            AssertCollects(first.LastUnloadedModelContext);
            AssertVisibleMember(first, "Original");
            AssertVisibleMember(second, "Original");

            Emit("first", "Rebuilt");
            first.ReloadModelAssemblies();
            AssertCollects(first.LastUnloadedModelContext);
            AssertVisibleMember(second, "Rebuilt");
            Emit("second", "Promoted");
            second.ReloadModelAssemblies();
            AssertCollects(second.LastUnloadedModelContext);
            AssertVisibleMember(first, "Rebuilt");
            AssertVisibleMember(second, "Rebuilt");

            first.Dispose();
            AssertCollects(first.LastUnloadedModelContext);
            AssertVisibleMember(second, "Promoted");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReloadWithoutUsableImagesWithdrawsTheOldRegistration(bool missingFile)
        {
            using var workspace = new SynthesizedWorkspace();
            var paths = new List<string> { workspace.Emit("NoLongerPresent",
                "namespace SharedModel { public class M { public string Original { get; set; } } }") };
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions { AssemblyPaths = paths });
            AssertVisibleMember(service, "Original");
            if (missingFile)
                paths[0] += ".missing";
            else
                paths.Clear();
            service.ReloadModelAssemblies();
            AssertCollects(service.LastUnloadedModelContext);
            var (text, offset) = CorpusFixture.At("@model(){{SharedModel.M}} @(§)");
            service.Analyze("doc.heddle", text, 2);
            Assert.DoesNotContain("Original", CorpusFixture.Labels(service.GetCompletions("doc.heddle", offset)));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AssertVisibleMember(HeddleLanguageService service, string member)
        {
            var (text, offset) = CorpusFixture.At("@model(){{SharedModel.M}} @(§)");
            service.Analyze("doc.heddle", text, 1);
            Assert.Contains(member, CorpusFixture.Labels(service.GetCompletions("doc.heddle", offset)));
            // Both services resolve against the process-wide winner. Release the snapshot before
            // checking collection of that winner's previous context.
            service.Close("doc.heddle");
        }

        [Fact]
        public void FailedReplacementReleasesTheOldContextAndLayerAndCanRetry()
        {
            var paths = new List<string> { CorpusFixture.ModelAssemblyPath };
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions { AssemblyPaths = paths });
            // Interrupt loading after the new model image has been read, before publication.
            paths.Add(SynthesizedWorkspace.RealEngine);
            service.LogSink = _ =>
            {
                service.LogSink = null;
                throw new System.IO.IOException("Log stream closed");
            };
            service.ReloadModelAssemblies();
            AssertCollects(service.LastUnloadedModelContext);
            Assert.Null(service.Functions);
            service.Analyze("doc.heddle", "@", 1);
            Assert.DoesNotContain("badge", CorpusFixture.Labels(service.GetCompletions("doc.heddle", 1)));

            paths.RemoveAt(1);
            service.ReloadModelAssemblies();
            Assert.True(service.Functions.Contains("titlecase"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ClosingOneWorkspaceKeepsOtherWorkspaceModelsResolvable(bool sameIdentity)
        {
            using var workspace = new SynthesizedWorkspace();
            string first = workspace.Emit("FirstModel",
                "namespace FirstWorkspace { public class M { public string Old { get; set; } } }");
            string second = workspace.Emit(sameIdentity ? "FirstModel" : "SecondModel",
                "namespace SecondWorkspace { public class M { public string Current { get; set; } } }",
                subdirectory: "second");
            using var firstService = workspace.Open(first, new List<string>());
            using var secondService = workspace.Open(second, new List<string>());
            firstService.Dispose();

            var (text, offset) = CorpusFixture.At("@model(){{SecondWorkspace.M}} @(§)");
            secondService.Analyze("second.heddle", text, 1);
            Assert.Contains("Current", CorpusFixture.Labels(secondService.GetCompletions("second.heddle", offset)));
        }

        [Theory]
        [InlineData("reload")]
        [InlineData("close")]
        [InlineData("reopen")]
        public void InvalidatedAnalysisCannotRepublishTheOldSnapshot(string action)
        {
            // Invalidate the path during compilation, after the model resolves and before cache publication.
            const string key = "Heddle.Tests.ReloadDuringAnalysis";
            using var workspace = new SynthesizedWorkspace();
            string path = workspace.Emit("ReloadDuringAnalysis",
                "[assembly: Heddle.Attributes.ExportExtensions(typeof(Probe.Reload))] namespace Probe { " +
                "public class M { public string Title { get; set; } } " +
                "[Heddle.Attributes.ExtensionName(\"reloadprobe\")] public class Reload : Heddle.Core.AbstractExtension { " +
                "public Reload() { (System.AppContext.GetData(\"" + key + "\") as System.Action)?.Invoke(); } " +
                "public override object ProcessData(in Heddle.Data.Scope scope) => null; " +
                "public override void RenderData(in Heddle.Data.Scope scope) { } } }", SynthesizedWorkspace.RealEngine);
            using var service = workspace.Open(path, new List<string>());
            try
            {
                AppContext.SetData(key, (Action)(() =>
                {
                    AppContext.SetData(key, null);
                    if (action == "reload")
                        service.ReloadModelAssemblies();
                    else
                    {
                        service.Close("doc.heddle");
                        if (action == "reopen")
                            service.Analyze("doc.heddle", "saved", 1);
                    }
                }));
                const string text = "@model(){{Probe.M}} @(Title) @reloadprobe()";
                var previous = service.Analyze("doc.heddle", text, 1);
                if (action == "reload")
                    Assert.NotNull(service.LastUnloadedModelContext);
                Assert.Equal(1, previous.Version);
                if (action == "reopen")
                    Assert.Equal("saved", service.GetAnalysis("doc.heddle").Text);
                else
                    Assert.Null(service.GetAnalysis("doc.heddle"));
                var current = service.Analyze("doc.heddle", text, 2);
                Assert.Same(current, service.GetAnalysis("doc.heddle"));
            }
            finally
            {
                AppContext.SetData(key, null);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference LoadAnalyzeAndReload()
        {
            var service = CorpusFixture.NewTypedService();
            try
            {
                // Analyze a document that resolves a model-ALC type, so the analysis holds ExType→Type→ALC refs.
                service.Analyze("doc.heddle", "@model(){{Corpus.Blog}}\n@(Title)", 1);
                service.ReloadModelAssemblies();
                return service.LastUnloadedModelContext;
            }
            finally
            {
                service.Dispose();
            }
        }

        [Fact]
        public void ReloadCollectsPreviousModelContext()
        {
            AssertCollects(LoadAnalyzeAndReload());
        }

        /// <summary>
        /// The C# tier caches what an expression preparsed to, and the entry carries the expression's result
        /// <see cref="Type"/> — which, for an expression naming a workspace model type, belongs to the collectible
        /// context. The cache is keyed on generated source and evicted only for failures, so one successful C#-tier
        /// analysis pinned the context for the life of the process: unloading it freed nothing, and every reload of
        /// a workspace leaked another copy of its model assemblies.
        /// </summary>
        [Fact]
        public void ReloadCollectsPreviousModelContextAfterACSharpTierAnalysis()
        {
            AssertCollects(LoadAnalyzeCSharpAndReload());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference LoadAnalyzeCSharpAndReload()
        {
            var options = new HeddleLanguageServiceOptions
            {
                AssemblyPaths = new List<string> { CorpusFixture.ModelAssemblyPath },
                ExpressionMode = ExpressionMode.FullCSharp
            };
            var service = new HeddleLanguageService(options);
            try
            {
                // The C# tier's preparse cache stores the expression's result type, here a model-ALC type.
                var analysis = service.Analyze("doc.heddle",
                    "@model(){{Corpus.Blog}}\n@(@ new Corpus.Article())", 1);
                // Naming the model type proves the preparse resolved to it — which is what the cache then holds.
                Assert.True(analysis.CSharpTierUsed, "the C# tier did not run, so nothing was preparsed");
                service.ReloadModelAssemblies();
                return service.LastUnloadedModelContext;
            }
            finally
            {
                service.Dispose();
            }
        }

        private static void AssertCollects(WeakReference weak)
        {
            Assert.NotNull(weak);

            for (int i = 0; i < 10 && weak.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.False(weak.IsAlive, "the previous model AssemblyLoadContext should collect after reload");
        }
    }
}
