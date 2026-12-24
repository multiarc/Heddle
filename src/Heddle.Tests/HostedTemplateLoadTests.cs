using System;
using System.Collections.Generic;
using System.IO;
using Heddle.Data;
using Heddle.Runtime;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>
    /// A hosted arm must be able to <b>load</b> the file its own search just found. The search returns
    /// <c>&lt;root&gt;/views/{controller}/{view}.heddle</c>, but the options a hosted arm built kept only the file
    /// name, so <see cref="TemplateOptions.FullPath"/> composed <c>&lt;root&gt;/{view}.heddle</c> — the
    /// <c>views/{controller}/</c> segment the search itself had inserted was dropped, and the reader looked for a
    /// file nobody had probed.
    /// <para>The sibling suite stops at <c>Search</c>, which is why this survived: every hosted assertion there
    /// reads the returned path with <c>File.ReadAllText</c> rather than through the resolver's own compile.</para>
    /// <para>The meanings this pins: <c>RootPath</c> is the resolver root, and <c>TemplateName</c> is the
    /// template's path <b>relative to it</b>, without the extension — the same reading the precompiled partial
    /// path already used.</para>
    /// </summary>
    public class HostedTemplateLoadTests : IDisposable
    {
        private readonly string _root;

        public HostedTemplateLoadTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "heddle-hosted-load-" + Guid.NewGuid().ToString("N"));
            Write("views/home/index.heddle", "[home-index]");
            Write("views/index.heddle", "[shared-index]");
            Write("views/partial/home/bit.heddle", "[home-bit]");
            Write("views/partial/bit.heddle", "[shared-bit]");
        }

        private void Write(string relativePath, string content)
        {
            var full = Path.Combine(_root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, content);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, true);
            }
            catch (IOException)
            {
            }
        }

        // The ctor takes a file *inside* the root and resolves to its directory.
        private TemplateResolver Resolver() => new TemplateResolver(Path.Combine(_root, "anchor.txt"), false);

        [Fact]
        public void CachedViewDoesNotShareMutableBindingWithLaterPartialRequests()
        {
            var resolver = Resolver();
            HeddleTemplate Lookup() => resolver.GetTemplate("index", "home", out _,
                new CompileContext(new TemplateOptions
                {
                    RenderBudget = new RenderBudget { MaxOutputChars = 1 }
                }, typeof(string)), TemplatePathType.View);

            using var view = Lookup();
            var first = view.Context;
            first.Options.RenderBudget.MaxOutputChars = 2000;
            first.OutputProfile = OutputProfile.Text;
            first.ScopeType = typeof(int);

            var cached = Lookup();
            Assert.Same(view, cached);
            using var partial = resolver.GetTemplate("bit", "home", out _, cached.Context, TemplatePathType.PartialView);
            Assert.Throws<Heddle.Exceptions.TemplateRenderBudgetException>(() => partial.Generate(null));
            Assert.Equal(OutputProfile.Html, partial.Context.OutputProfile);
            Assert.Equal(typeof(string), partial.Context.ScopeType.Type);
        }

        [Fact]
        public void ExplicitCreateDistinguishesFilesWithTheSameAlias()
        {
            Write("a.heddle", "A");
            Write("b.heddle", "B");
            var resolver = Resolver();
            HeddleTemplate Lookup(string name) => resolver.Create("alias.heddle",
                new CompileContext(new TemplateOptions(name) { RootPath = _root, FileNamePostfix = ".heddle" }));
            Assert.Equal("A", Lookup("a").Generate(null));
            Assert.Equal("B", Lookup("b").Generate(null));
            Assert.Equal("A", Lookup("a").Generate(null));
        }

        public interface INamed { string Name { get; } }

        public sealed class Named : INamed
        {
            public string Name => "class";
            string INamed.Name => "interface";
        }

        public sealed class Rows
        {
            public string Name => "outer";
            public Named[] Items => new[] { new Named() };
        }

        [Fact]
        public void EmbeddedPartialUsesTheItemAsItsRoot()
        {
            Write("row.heddle", "@(::Name)");
            using var template = new HeddleTemplate("@list(Items){{@partial(){{row}}}}",
                new CompileContext(new TemplateOptions { RootPath = _root, FileNamePostfix = ".heddle" }, typeof(Rows)));
            Assert.True(template.Compiled, template.CompileResult.ToString());
            Assert.Equal("class", template.Generate(new Rows()));
        }

        [Fact]
        public void EmbeddedPartialCannotBindTheEnclosingDefinitionProps()
        {
            Write("row.heddle", "@(style)");
            const string text = "@%<card(style: string = \"plain\")>{{@partial(){{row}}}} :: object%@\n@card(this)";
            using var template = new HeddleTemplate(text,
                new CompileContext(new TemplateOptions { RootPath = _root, FileNamePostfix = ".heddle" }, typeof(object)));
            Assert.False(template.Compiled);
            Assert.Contains(template.CompileResult.ErrorList, e => e.DiagnosticId == "HED0001" && e.Error.Contains("style"));
        }

        [Fact]
        public void ExplicitCreateKeysRootAndCurrentModelsSeparately()
        {
            Write("names.heddle", "@(::Name)");
            var resolver = Resolver();
            var options = new TemplateOptions("names") { RootPath = _root, FileNamePostfix = ".heddle" };
            using var contract = resolver.Create("names.heddle",
                new CompileContext(options, typeof(INamed)) { ScopeType = typeof(Named) });
            using var concrete = resolver.Create("names.heddle", new CompileContext(options, typeof(Named)));
            Assert.Equal("interface", contract.Generate(new Named()));
            Assert.Equal("class", concrete.Generate(new Named()));
        }

        [Fact]
        public void StandalonePartialBindsRootToTheModelPassedToGenerate()
        {
            Write("views/partial/home/root.heddle", "@(::Length)");
            var context = new CompileContext(new TemplateOptions { RootPath = _root }, typeof(int))
            {
                ScopeType = typeof(string)
            };
            using var template = Resolver().GetTemplate("root", "home", out _, context, TemplatePathType.PartialView);
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            Assert.Equal("3", template.Generate("abc"));
        }

        [Fact]
        public void HostedViewsRetainCallerBudgetAndEncoderAcrossCacheHits()
        {
            Write("views/home/encoded.heddle", "@(this)");
            var resolver = Resolver();
            var options = new TemplateOptions();
            HeddleTemplate View() => resolver.GetTemplate("encoded", "home", out _,
                new CompileContext(options), TemplatePathType.View);
            Assert.Equal("&lt;", View().Generate("<"));
            var unrestricted = View();
            options.MaxRecursionCount = 2;
            Assert.NotSame(unrestricted, View());
            Assert.Equal(2, View().Context.Options.MaxRecursionCount);
            options.Encoder = System.Text.Encodings.Web.UrlEncoder.Default;
            Assert.Equal("%3C", View().Generate("<"));
            options.RenderBudget = new RenderBudget { MaxOutputChars = 1 };
            Assert.Throws<Heddle.Exceptions.TemplateRenderBudgetException>(() => View().Generate("<"));
        }

        [Fact]
        public void ReplacingACachedBindingDoesNotReplaceTheFileForOtherCallers()
        {
            var resolver = Resolver();
            HeddleTemplate View() => resolver.GetTemplate("index", "home", out _, null, TemplatePathType.View);
            var original = View();
            Assert.True(original.Recompile("replacement").Success);
            Assert.Equal("replacement", original.Generate(null));
            Assert.Equal("[home-index]", View().Generate(null));
            var cached = View();
            cached.Dispose();
            Assert.Equal("[home-index]", View().Generate(null));
        }

        [Fact]
        public void InvalidPartialDoesNotPoisonSiblingOrParentDiagnostics()
        {
            Write("views/partial/home/bad.heddle", "@(Missing)");
            var context = new CompileContext(new TemplateOptions { RootPath = _root }, typeof(string));
            var resolver = Resolver();
            using var invalid = resolver.GetTemplate("bad", "home", out _, context, TemplatePathType.PartialView);
            Assert.False(invalid.CompileResult.Success);
            Assert.Empty(context.CompileErrors);
            Assert.Equal("[home-bit]", resolver.GetTemplate("bit", "home", out _, context,
                TemplatePathType.PartialView).Generate("valid"));
        }

        [Theory]
        [InlineData(TemplatePathType.View)]
        [InlineData(TemplatePathType.PartialView)]
        public void HostedGetTemplateReturnsMissingLocations(TemplatePathType kind)
        {
            var template = Resolver().GetTemplate("missing", "home", out var locations, null, kind);
            Assert.Null(template);
            Assert.NotEmpty(locations);
            Assert.All(locations, path => Assert.Contains("missing.heddle", path));
        }

        [Fact]
        public void PartialUsesMatchedPathAndInheritsParentBinding()
        {
            Write("parent.heddle", "parent");
            Write("views/partial/home/typed.heddle", "part @(Length)");
            var context = new CompileContext(new TemplateOptions("parent")
            {
                RootPath = _root, FileNamePostfix = ".heddle"
            }, typeof(string)) { ControllerName = "parent" };
            var resolver = Resolver();
            var template = resolver.GetTemplate("typed", "home", out _, context, TemplatePathType.PartialView);
            Assert.Equal("part 3", template.Generate("abc"));
            Assert.Equal("parent", context.ControllerName);
            Assert.Equal("part 1", resolver.GetTemplate("typed", "home", out _, context,
                TemplatePathType.PartialView).Generate("x"));
        }

        [Theory]
        [InlineData("index", "home", TemplatePathType.View, "[home-index]")]
        [InlineData("index", "", TemplatePathType.View, "[shared-index]")]
        [InlineData("index.heddle", "home", TemplatePathType.View, "[home-index]")]
        [InlineData("~/index", "home", TemplatePathType.View, "[home-index]")]
        [InlineData("bit", "home", TemplatePathType.PartialView, "[home-bit]")]
        [InlineData("bit", "", TemplatePathType.PartialView, "[shared-bit]")]
        public void AHostedGetTemplateLoadsTheFileTheSearchFound(string viewName, string controllerName,
            TemplatePathType searchType, string expected)
        {
            var template = Resolver().GetTemplate(viewName, controllerName, out var searched, null, searchType);

            Assert.NotNull(template);
            Assert.Null(searched);
            Assert.True(template.CompileResult.Success,
                viewName + " => " + template.CompileResult);
            Assert.Equal(expected, template.Generate(null));
        }

        /// <summary>The composition itself: the options a hosted arm builds must name the file on disk, with the
        /// root still the root — the staleness check re-derives a path from <c>RootPath</c> and the manifest key,
        /// so pushing the directory into the root instead would double the segment.</summary>
        [Theory]
        [InlineData("index", "home", TemplatePathType.View, "views/home/index.heddle")]
        [InlineData("bit", "", TemplatePathType.PartialView, "views/partial/bit.heddle")]
        public void TheComposedFullPathIsThePathThatWasProbed(string viewName, string controllerName,
            TemplatePathType searchType, string expectedRelative)
        {
            var resolver = Resolver();
            var found = resolver.Search(viewName, controllerName, searchType, out _, out _);
            var template = resolver.GetTemplate(viewName, controllerName, out _, null, searchType);

            Assert.NotNull(found);
            Assert.Equal(Path.GetFullPath(Path.Combine(_root, expectedRelative)), Path.GetFullPath(found));
            Assert.True(template.CompileResult.Success);
            // What the reader actually opened is the file the search returned.
            Assert.Equal(File.ReadAllText(found), template.Generate(null));
        }

        /// <summary>The near-neighbour that must keep working: the non-hosted arm, whose caller supplies the
        /// root-relative path itself and which was never broken.</summary>
        [Fact]
        public void TheNonHostedArmStillLoads()
        {
            var template = Resolver().GetTemplate("views/home/index.heddle", string.Empty, out var searched);

            Assert.NotNull(template);
            Assert.Null(searched);
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            Assert.Equal("[home-index]", template.Generate(null));
        }

        /// <summary>A miss still reports the locations it probed and returns nothing, rather than throwing on the
        /// way to composing options for a path that was never found.</summary>
        [Fact]
        public void AMissStillReportsTheProbedLocations()
        {
            var resolver = Resolver();
            var found = resolver.Search("nosuchview", "home", TemplatePathType.View, out var searched, out _);

            Assert.Null(found);
            var locations = new List<string>(searched);
            Assert.NotEmpty(locations);
            foreach (var location in locations)
            {
                Assert.DoesNotContain("{0}", location);
                Assert.DoesNotContain("{1}", location);
                Assert.Contains("nosuchview.heddle", location);
            }
        }
    }
}
