using System;
using System.Reflection;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Runtime;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>
    /// The model-type guard. A wrong-typed model is refused with "Type mismatch. Need X but got Y"
    /// in every configuration — without it the value reaches the compiled accessor's cast and escapes as a
    /// raw <see cref="InvalidCastException"/>, which is not the shape any other render fault has.
    /// Untyped precompiled adapters accept any model. Typed entries check the manifest model.
    /// </summary>
    public class HeddleTemplateModelTypeGuardTests
    {
        public class Flag { public bool A { get; set; } }

        [Fact]
        public void RecompilingByTypeRetainsTheCallersEffectiveProfile()
        {
            var options = new TemplateOptions { OutputProfile = OutputProfile.Text };
            var context = new CompileContext(options, typeof(string)) { OutputProfile = OutputProfile.Html };
            using var template = new HeddleTemplate("@(this)", context);
            Assert.Equal("&lt;", template.Generate("<"));
            Assert.True(template.Recompile(typeof(string)).Success);
            Assert.Equal("&lt;", template.Generate("<"));
        }

        [Fact]
        public void InlineCompilePublishesSuccessAndFailure()
        {
            using var template = new HeddleTemplate();
            var failure = template.Compile("@(Missing)", typeof(Flag));
            Assert.False(failure.Success);
            Assert.Same(failure, template.CompileResult);
            Assert.Throws<TemplateCompileException>(() => template.Generate(new Flag()));
            var success = template.Compile("ok");
            Assert.True(success.Success);
            Assert.Same(success, template.CompileResult);
        }

        [Fact]
        public void TypeOnlyRecompileRetainsBoundEncoderAfterOptionsReuse()
        {
            var options = new TemplateOptions { Encoder = System.Text.Encodings.Web.UrlEncoder.Default };
            using var template = new HeddleTemplate("@(this)", new CompileContext(options, typeof(string)));
            options.Encoder = null;
            Assert.True(template.Recompile(typeof(string)).Success);
            Assert.Equal("%3Cx%3E", template.Generate("<x>"));
        }

        [Fact]
        public void TypeOnlyRecompilePreservesOriginalSourceAndOptions()
        {
            var options = new TemplateOptions { OutputProfile = OutputProfile.Text,
                RenderBudget = new RenderBudget { MaxOutputChars = 3 } };
            using var template = new HeddleTemplate("@* comment *@\n@(this)", new CompileContext(options, typeof(string)));
            Assert.Equal("<x>", template.Generate("<x>"));
            options.RenderBudget.MaxOutputChars = 100;
            options.OutputProfile = OutputProfile.Html;
            Assert.True(template.Recompile(typeof(string)).Success);
            Assert.Equal("<x>", template.Generate("<x>"));
            Assert.Throws<TemplateRenderBudgetException>(() => template.Generate("four"));
        }

        /// <summary>
        /// A wrong-typed model throws the mismatch exception in every configuration, naming both the type the
        /// template was compiled against and the one it was handed; a correctly-typed model still renders. The
        /// check is unconditional — it is what keeps the fault Heddle-shaped on the path that has no guard to
        /// fall back on.
        /// </summary>
        [Fact]
        public void AWrongTypedModelThrowsOnMismatch()
        {
            HeddleTemplate.Configure(typeof(HeddleTemplateModelTypeGuardTests).GetTypeInfo().Assembly);
            using var template = new HeddleTemplate("STATIC", new CompileContext(typeof(Flag)));
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

            var exception = Assert.Throws<TemplateProcessingException>(() => template.Generate(new object()));
            Assert.StartsWith("Type mismatch. Need ", exception.Message);
            Assert.Contains(typeof(Flag).FullName, exception.Message);
            Assert.Contains(typeof(object).FullName, exception.Message);

            Assert.Equal("STATIC", template.Generate(new Flag()));
        }

        /// <summary>
        /// A precompiled-adapter template binds a strategy directly, so there is no compile-time model type to
        /// check a model against. It is skipped rather than guessed at.
        /// </summary>
        [Fact]
        public void PrecompiledPathHasNoModelTypeToValidateAgainst()
        {
            using var template = new HeddleTemplate(new StaticStrategy("P"));   // the internal precompiled-adapter ctor (IVT)

            Assert.Equal("P", template.Generate(new object()));
        }

        private sealed class StaticStrategy : IProcessStrategy
        {
            private readonly string _text;

            public StaticStrategy(string text)
            {
                _text = text;
            }

            public string Execute(in Scope scope) => _text;

            public void Render(in Scope scope)
            {
                scope.Renderer.Render(_text);
            }
        }
    }
}
