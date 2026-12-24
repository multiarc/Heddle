using System;
using System.Collections.Generic;
using Heddle.Data;
using Heddle.Precompiled;
using Heddle.Runtime;
using Heddle.TestCorpus;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>Full-corpus parity: every intent row builds, round-trips,
    /// registers, validates, materializes and renders byte-identically to the dynamic tier across all
    /// three sinks. Engine-error rows assert the build fails; unresolvable late-bound rows assert both
    /// tiers refuse the same way; resolve-only rows assert materialization without rendering.
    /// Serialized — the registry is process-global static state.</summary>
    [Collection("PrecompiledRegistrySerial")]
    public class CompiledFormParityTests : IDisposable
    {
        private readonly Action<PrecompiledFallbackEvent> _savedCallback;

        public CompiledFormParityTests()
        {
            _savedCallback = PrecompiledTemplates.OnFallback;
            PrecompiledTemplates.ResetForTests();
            CorpusExtensionFixtures.Register();
        }

        public void Dispose()
        {
            PrecompiledTemplates.OnFallback = _savedCallback;
            PrecompiledTemplates.ResetForTests();
        }

        public static IEnumerable<object[]> BoundRows()
        {
            foreach (var row in CorpusIntent.Rows)
                if (row.Bound)
                    yield return new object[] { row.Name };
        }

        public static IEnumerable<object[]> EngineErrorRows()
        {
            foreach (var row in CorpusIntent.Rows)
                if (row.Tier == CorpusTier.EngineError)
                    yield return new object[] { row.Name };
        }

        private static CorpusIntentRow Find(string name)
        {
            foreach (var row in CorpusIntent.Rows)
                if (string.Equals(row.Name, name, StringComparison.Ordinal))
                    return row;
            throw new InvalidOperationException("No intent row names '" + name + "'.");
        }

        [Fact]
        public void StrictReplayReleasesEarlierSiblingsWhenCompilationAborts()
        {
            DisposalWitnessExtension.Register();
            const string text = "@p1witness()@toUpper(this)";
            var options = new TemplateOptions();
            using var recording = CompiledFormHarness.BuildRecording(text, options, typeof(string), out var context);
            Assert.True(recording.CompileResult.Success, recording.CompileResult.ToString());
            var artifact = context.FormRecord.ToArtifact("test", "test", "strict.heddle", ContentHash.HashText(text),
                null, null, typeof(string), false, false, "Html", "Native", options.TrimDirectiveLines);
            recording.Dispose();
            DisposalWitnessExtension.Reset();
            var entry = CompiledFormHarness.LoaderRow(artifact);
            options.PrecompiledStrictLoad = true;
            options.Functions = CompiledFormHarness.LateBoundFunctions();
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                Assert.Throws<PrecompiledStrictLoadException>(() => entry.GetStrategy(options));
                Assert.Equal(attempt, DisposalWitnessExtension.CreatedCount);
                Assert.Equal(attempt, DisposalWitnessExtension.DisposedCount);
                Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
            }
        }

        [Theory]
        [InlineData("@(this){{placeholder}}", "%3Cx%3E")]
        [InlineData("@for(10){{@if(false){{never}}}}", "")]
        public void EmbeddedPartialValuesUseTheRenderingRequestsPolicy(string child, string expected)
        {
            string root = FileWatcherTestSupport.NewTempDir();
            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(root, "child.heddle"), child);
                const string text = "@%<box>{{@out()}} :: object%@\n@box(this){{@partial(){{child}}}}";
                var options = new TemplateOptions("parent") { RootPath = root, FileNamePostfix = ".heddle" };
                using var recording = CompiledFormHarness.BuildRecording(text, options, typeof(string), out var context);
                Assert.True(recording.CompileResult.Success, recording.CompileResult.ToString());
                var artifact = context.FormRecord.ToArtifact("test", "test", "parent.heddle", ContentHash.HashText(text),
                    null, null, typeof(string), false, false, "Html", "Native", options.TrimDirectiveLines);
                var entry = CompiledFormHarness.LoaderRow(artifact);
                var strategy = entry.GetStrategy(options);
                Assert.NotNull(strategy);
                using var encoded = new HeddleTemplate(strategy, encoder: System.Text.Encodings.Web.UrlEncoder.Default);
                Assert.Equal(expected, encoded.Generate("<x>").Trim());
                using var limited = new HeddleTemplate(strategy, renderBudget: new RenderBudget
                {
                    MaxRenderTime = TimeSpan.Zero
                });
                Assert.Throws<Heddle.Exceptions.TemplateRenderBudgetException>(() => limited.Generate("<x>"));
            }
            finally
            {
                FileWatcherTestSupport.CleanupDir(root);
            }
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public void FailedReplayReleasesExecutableSiblings(bool delayed, bool refusal)
        {
            DisposalWitnessExtension.Register();
            ReentrantPublishExtension.Register();
            string source = refusal ? "@shroud(){{@p1witness()}}@p1reentrant()"
                : delayed ? "@p1witness()@p1reentrant()" : "@p1witness()@profile(){{html@p1reentrant()}}";
            var options = new TemplateOptions();
            using var recording = CompiledFormHarness.BuildRecording(source, options, typeof(string), out var context);
            Assert.True(recording.CompileResult.Success, recording.CompileResult.ToString());
            var artifact = context.FormRecord.ToArtifact("test", "test", "invalid.heddle", ContentHash.HashText(source),
                null, null, typeof(string), false, false, "Html", "Native", options.TrimDirectiveLines);
            recording.Dispose();
            DisposalWitnessExtension.Reset();
            try
            {
                ReentrantPublishExtension.FailCompletion = delayed;
                if (!delayed)
                    ReentrantPublishExtension.OnRender = () => throw new InvalidOperationException("replay");
                var entry = CompiledFormHarness.LoaderRow(artifact);
                Assert.Null(entry.GetStrategy(options));
                Assert.Equal(1, DisposalWitnessExtension.CreatedCount);
                Assert.Equal(1, DisposalWitnessExtension.DisposedCount);
                Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
            }
            finally
            {
                ReentrantPublishExtension.FailCompletion = false;
                ReentrantPublishExtension.OnRender = null;
            }
        }

        [Theory]
        [InlineData("", "")]
        [InlineData("literal", "literal")]
        [InlineData("@(this)", "x")]
        public void MaterializationReleasesRemovedDirectiveResourcesOnce(string output, string expected)
        {
            DisposalWitnessExtension.Register();
            string text = "@profile(){{html@p1witness()}}" + output;
            var options = new TemplateOptions();
            using var template = CompiledFormHarness.BuildRecording(text, options, typeof(string), out var context);
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            var artifact = context.FormRecord.ToArtifact("test", "test", "empty.heddle", ContentHash.HashText(text),
                null, null, typeof(string), false, false, "Html", "Native", options.TrimDirectiveLines);
            template.Dispose();
            DisposalWitnessExtension.Reset();
            var entry = CompiledFormHarness.LoaderRow(artifact);
            using (var loaded = new HeddleTemplate(entry.GetStrategy(options)))
            {
                Assert.Equal(output.Length == 0, loaded.Empty);
                Assert.Equal(expected, loaded.Generate("x"));
                Assert.Equal(expected, loaded.Generate("x"));
            }
            Assert.Equal(1, DisposalWitnessExtension.CreatedCount);
            Assert.Equal(1, DisposalWitnessExtension.DisposedCount);
            Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
        }

        [Theory]
        [InlineData("", "")]
        [InlineData("literal", "literal")]
        [InlineData("@if(true){{@%<card(style: string = \"plain\")>{{@(style)}} :: object%@ @card(style: \"A\")}}" +
                    "@if(true){{@%<card(color: string = \"plain\")>{{@(color)}} :: object%@ @card(color: \"B\")}}", "A B")]
        [InlineData("@for(3){{@int(out()){{D2}}}}", "000102")]
        [InlineData("@%<leaf>{{html}} :: object%@\n@%<outer>{{@leaf()}} :: object%@\n@%<wrapped>{{@profile(){{@outer()}}@outer()}} :: object%@\n@wrapped()", "html")]
        [InlineData("@%<leaf>{{html}} :: object%@\n@%<outer>{{@leaf()}} :: object%@\n@%<wrapped>{{@(this){{@profile(){{@outer()}}}}@outer()}} :: object%@\n@wrapped(this)", "&lt;x&gt;html")]
        [InlineData("@(this){{placeholder}}", "&lt;x&gt;")]
        [InlineData("@% <box>{{@out()}} :: object %@\n@box(this){{@for(3){{@out()}}}}", "012")]
        [InlineData("@% <box(out:: long)>{{@out(1)}} :: object %@\n@box(this){{@(this + 1)}}", "2")]
        [InlineData("@for(range(2147483646,2147483647,2)){{@out()}}", "2147483646")]
        public void BodyAndValueSemanticsSurviveCompiledFormRoundTrip(string text, string expected)
        {
            var options = new TemplateOptions
            {
                OutputProfile = OutputProfile.Html,
                RenderBudget = new RenderBudget { MaxOutputChars = 32, MaxRenderTime = TimeSpan.FromSeconds(1) }
            };
            using var template = CompiledFormHarness.BuildRecording(text, options, typeof(string), out var context);
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            Assert.Equal(text.Length == 0, template.Empty);
            Assert.Equal(expected, template.Generate("<x>").Trim());

            var artifact = context.FormRecord.ToArtifact("test", "test", "body.heddle", ContentHash.HashText(text),
                null, null, typeof(string), false, false, "Html", "Native", options.TrimDirectiveLines);
            var strategy = CompiledFormHarness.LoaderRow(artifact).GetStrategy(options);
            Assert.NotNull(strategy);
            using var loaded = new HeddleTemplate(strategy, renderBudget: options.RenderBudget);
            Assert.Equal(template.Empty, loaded.Empty);
            Assert.Equal(expected, loaded.Generate("<x>").Trim());
        }

        [Theory]
        [MemberData(nameof(BoundRows))]
        public void BoundRowRendersByteIdentically(string name)
        {
            // P3-R7: every row runs twice — Heddle.Precompiled.UseGeneratedSites on and off — both
            // byte-identical to the dynamic tier on all three sinks. The "without" arm proves the
            // data path is complete under the table.
            foreach (var useGeneratedSites in new[] { true, false })
            {
                var row = Find(name);
                PrecompiledTemplates.ResetForTests();
                if (CompiledFormHarness.IsUnresolvableRow(name))
                {
                    AssertSymmetricRefusal(row);
                    return;
                }
                // P1-R9: three passes — in-memory, file-backed (written under TestOutput/ and loaded
                // from bytes) and staged (the entry's real encoding on disk, staleness step on) — each
                // rendered under PrecompiledMismatchPolicy.Strict with the fallback sentinel armed.
                using (var guard = FallbackGuard.Install())
                {
                    foreach (var result in CompiledFormHarness.RegisterRowPasses(
                        row, TestCorpusIndex.CorpusDir, useGeneratedSites))
                    {
                        if (row.Render != CorpusRender.ResolveOnly)
                            CompiledFormHarness.AssertThreeSinkParity(row, result.Strategy,
                                TestCorpusIndex.CorpusDir, result.Pass);
                    }
                    guard.Verify();
                }
                CompiledFormHarness.AssertNoPendingRefusals();
                PrecompiledTemplates.ResetForTests();
            }
        }

        [Theory]
        [MemberData(nameof(EngineErrorRows))]
        public void EngineErrorRowFailsTheRecordedBuild(string name)
        {
            var row = Find(name);
            PrecompiledTemplates.ResetForTests();
            string text = CompiledFormHarness.CorpusText(name);
            var options = CompiledFormHarness.RowOptions(name, row, TestCorpusIndex.CorpusDir);
            Type modelType;
            object model;
            var modelEx = CompiledFormHarness.ModelExFor(row, out modelType, out model);
            CompileContext context;
            var template = CompiledFormHarness.BuildRecording(text, options, modelEx, out context);
            Assert.False(template.CompileResult.Success && context.CompileErrors.Count == 0,
                "Expected build errors for " + name + "; it compiled cleanly.");
        }

        private static void AssertSymmetricRefusal(CorpusIntentRow row)
        {
            // Both tiers refuse: the gate reports UnsupportedFunction, the dynamic text compile
            // (no deferral) fails the same call.
            PrecompiledTemplates.ResetForTests();
            string text = CompiledFormHarness.CorpusText(row.Name);
            var buildOptions = CompiledFormHarness.RowOptions(row.Name, row, TestCorpusIndex.CorpusDir);
            Type modelType;
            object model;
            var modelEx = CompiledFormHarness.ModelExFor(row, out modelType, out model);
            CompileContext context;
            var template = CompiledFormHarness.BuildRecording(text, buildOptions, modelEx, out context);
            Assert.True(template.CompileResult.Success && context.CompileErrors.Count == 0,
                "Unresolvable row should defer at build: " + CompiledFormHarness.Summarize(context) + ".");
            var artifact = CompiledFormHarness.ToArtifact(context, row.Name, text, modelEx, buildOptions, row);
            var image = Precompiled.CompiledForm.CompiledFormWriter.Write(artifact);
            CompiledFormHarness.RegisterImage(image, "HeddleTestAsm_ParityRefuse" + row.Name.Replace(".", "_"));
            var requestOptions = CompiledFormHarness.RequestOptions(row, TestCorpusIndex.CorpusDir);
            var report = PrecompiledTemplates.ValidateAll(requestOptions);
            bool unsupported = false;
            foreach (var failure in report.Failures)
                if (failure.Reason == PrecompiledFallbackReason.UnsupportedFunction)
                    unsupported = true;
            Assert.True(unsupported, "Gate should report UnsupportedFunction for " + row.Name + ".");
            PrecompiledTemplateInfo entry;
            Assert.False(
                PrecompiledTemplates.TryResolve(row.Name, requestOptions, out entry) && entry != null,
                "TryResolve should refuse " + row.Name + ".");
            var plain = new HeddleTemplate(text,
                new CompileContext(buildOptions, modelEx));
            Assert.False(plain.CompileResult.Success,
                "Dynamic tier should refuse " + row.Name + " without deferral.");
        }
    }
}
