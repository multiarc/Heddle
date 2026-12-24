using System;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Runtime;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>
    /// The guard that stops a definition calling itself forever. Its counter is per thread and lives on the compiled
    /// extension, which is cached and reused for the life of the process — so what the counter does on the way out
    /// of a failed render decides whether the template still works afterwards.
    /// </summary>
    public sealed class RecursionProbeModel
    {
        public bool Explode { get; set; }

        public string Value => Explode ? throw new InvalidOperationException("boom") : "ok";
    }

    public class DefinitionRecursionTests
    {
        private const string Template =
            "@%<card>{{@(Value)}} :: Heddle.Tests.RecursionProbeModel%@\\\n@card()";

        /// <summary>
        /// A definition body can fail for entirely ordinary reasons, and the failure is the caller's to handle. If
        /// the recursion counter is not given back on the way out, each failure spends one of a fixed budget and
        /// never returns it: after enough of them the template answers every request — including healthy ones — with
        /// a recursion error describing nothing that happened.
        /// </summary>
        [Fact]
        public void AFailedRenderDoesNotSpendTheRecursionBudget()
        {
            var template = new HeddleTemplate(Template, new CompileContext(typeof(RecursionProbeModel)));
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

            // What the template renders when nothing is wrong, taken before the failures rather than written down
            // here: the assertion is that the failures changed nothing, not what the output happens to look like.
            var healthy = template.Generate(new RecursionProbeModel { Explode = false });

            var options = new TemplateOptions();
            for (var i = 0; i < options.MaxRecursionCount * 2; i++)
                Assert.ThrowsAny<Exception>(() => template.Generate(new RecursionProbeModel { Explode = true }));

            Assert.Equal(healthy, template.Generate(new RecursionProbeModel { Explode = false }));
        }

        /// <summary>
        /// The same rule on the other entry point. A definition reached for its <i>value</i> rather than for its
        /// rendering — which is what a call inside another definition's caller content is — runs through
        /// <c>ProcessData</c>, and that copy of the counter is a separate one to get wrong. Every existing test
        /// reaches the rendering half; this shape is the one that does not.
        /// </summary>
        [Fact]
        public void AFailedValueProducingRenderDoesNotSpendTheRecursionBudgetEither()
        {
            const string document =
                "@%<card>{{@(Value)}} :: Heddle.Tests.RecursionProbeModel%@\\\n" +
                "@%<frame>{{[@out()]}} :: Heddle.Tests.RecursionProbeModel%@\\\n" +
                "@frame(){{@card()}}";
            var template = new HeddleTemplate(document, new CompileContext(typeof(RecursionProbeModel)));
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

            var healthy = template.Generate(new RecursionProbeModel { Explode = false });

            var options = new TemplateOptions();
            for (var i = 0; i < options.MaxRecursionCount * 2; i++)
                Assert.ThrowsAny<Exception>(() => template.Generate(new RecursionProbeModel { Explode = true }));

            Assert.Equal(healthy, template.Generate(new RecursionProbeModel { Explode = false }));
        }

        [Theory]
        [InlineData("@raw(p1reentrant():p1witness())", true)]
        [InlineData("@if(true){{@p1witness()@p1reentrant()}}", false)]
        public void FailedNestedCompilationReleasesEarlierSiblings(string source, bool duringInitialization)
        {
            HeddleTemplate.Configure(typeof(DefinitionRecursionTests).Assembly);
            DisposalWitnessExtension.Register();
            ReentrantPublishExtension.Register();
            DisposalWitnessExtension.Reset();
            using var template = new HeddleTemplate("initial");
            try
            {
                ReentrantPublishExtension.FailInitialization = duringInitialization;
                ReentrantPublishExtension.FailCompletion = !duringInitialization;
                Assert.False(template.Recompile(source).Success);
                Assert.Equal("initial", template.Generate(null));
                Assert.Equal(1, DisposalWitnessExtension.CreatedCount);
                Assert.Equal(1, DisposalWitnessExtension.DisposedCount);
                Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
            }
            finally
            {
                ReentrantPublishExtension.FailInitialization = false;
                ReentrantPublishExtension.FailCompletion = false;
            }
        }

        [Fact]
        public void AbandonedNestedArgumentsCannotCompleteAfterDisposal()
        {
            HeddleTemplate.Configure(typeof(DefinitionRecursionTests).Assembly);
            DisposalWitnessExtension.Register();
            ReentrantPublishExtension.Register();
            DisposalWitnessExtension.Reset();
            int completions = 0;
            try
            {
                DisposalWitnessExtension.OnCompletion = () => completions++;
                ReentrantPublishExtension.FailInitialization = true;
                using var template = new HeddleTemplate("@if(true){{@raw(p1reentrant():p1witness())}}");
                Assert.False(template.CompileResult.Success);
                Assert.Equal(1, DisposalWitnessExtension.DisposedCount);
                Assert.Equal(0, completions);
            }
            finally
            {
                DisposalWitnessExtension.OnCompletion = null;
                ReentrantPublishExtension.FailInitialization = false;
            }
        }

        [Fact]
        public void FailedDirectiveInitializationReleasesItsCompiledBody()
        {
            HeddleTemplate.Configure(typeof(DefinitionRecursionTests).Assembly);
            DisposalWitnessExtension.Register();
            ReentrantPublishExtension.Register();
            DisposalWitnessExtension.Reset();
            using var template = new HeddleTemplate("initial");
            try
            {
                for (int i = 1; i <= 2; i++)
                {
                    ReentrantPublishExtension.OnRender = () => throw new InvalidOperationException("initialization");
                    var result = template.Recompile("@profile(){{html@p1witness()@p1reentrant()}}");
                    Assert.False(result.Success);
                    Assert.Equal("initial", template.Generate(null));
                    Assert.Equal(i, DisposalWitnessExtension.CreatedCount);
                    Assert.Equal(i, DisposalWitnessExtension.DisposedCount);
                    Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
                }
            }
            finally
            {
                ReentrantPublishExtension.OnRender = null;
            }
        }

        [Fact]
        public void RemovedDirectiveReleasesItsNestedExtensions()
        {
            HeddleTemplate.Configure(typeof(DefinitionRecursionTests).Assembly);
            DisposalWitnessExtension.Register();
            DisposalWitnessExtension.Reset();
            using (var template = new HeddleTemplate("@profile(){{html@p1witness()}}"))
            {
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
                Assert.Equal(1, DisposalWitnessExtension.CreatedCount);
                Assert.Equal("", template.Generate(null));
            }
            Assert.Equal(1, DisposalWitnessExtension.DisposedCount);
            Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
        }

        [Fact]
        public void ReplacementAndDisposalReleaseSharedDefinitionAndCallerBodiesOnce()
        {
            HeddleTemplate.Configure(typeof(DefinitionRecursionTests).Assembly);
            DisposalWitnessExtension.Register();
            DisposalWitnessExtension.Reset();
            const string document =
                "@% <box>{{@p1witness()@out()}} :: object %@\n@box(){{@p1witness()}}@box()";
            using var template = new HeddleTemplate(document, new CompileContext(typeof(object)));
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            int first = DisposalWitnessExtension.CreatedCount;
            Assert.True(first >= 2);
            Assert.Equal(0, DisposalWitnessExtension.DisposedCount);

            var replacement = template.Recompile("@%<loop>{{@p1witness()@loop()}}%@\n@loop()",
                new CompileContext(typeof(object)));
            Assert.True(replacement.Success, replacement.ToString());
            Assert.Equal(first, DisposalWitnessExtension.DisposedCount);
            Assert.True(DisposalWitnessExtension.CreatedCount > first);
            template.Dispose();
            Assert.Equal(DisposalWitnessExtension.CreatedCount, DisposalWitnessExtension.DisposedCount);
            Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
        }

        /// <summary>The guard itself still fires — giving the budget back on failure must not give it back on the
        /// way down a genuine recursion.</summary>
        [Fact]
        public void ASelfCallingDefinitionIsStoppedRatherThanRunningOutOfStack()
        {
            const string recursive = "@%<loop>{{@loop()}}%@\\\n@loop()";
            var template = new HeddleTemplate(recursive, new CompileContext(new TemplateOptions(), typeof(object)));
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

            var error = Assert.Throws<TemplateProcessingException>(() => template.Generate(null));
            Assert.Contains("Recursion", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
