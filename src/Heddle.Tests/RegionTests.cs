using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Heddle.Data;
using Heddle.Runtime;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>
    /// Named content regions for the dynamic tier. Covers fixture scenarios: the flagship worked example
    /// (with the BLOCKER-A depth trap), call-scoping, emit-then-retract additivity, HED5019/HED5020
    /// diagnostics, the reused narrowing/member errors, the self-call→base rule, and the sibling-idiom regression.
    /// </summary>
    public class RegionTests
    {
        // The flagship 'feed' component: two public regions (one typed), one private region, props, and the
        // single @out() slot. The @item(this) call is nested inside the @list body — the depth trap.
        private const string Feed =
            "@%<feed(theme: string = \"light\", title: string = \"Home\")>{{" +
            "@%<:heading>{{<h2 class=\"@(theme)\">@(title)</h2>}}" +
            "<:item :: RegionArticle>{{<li>@(Title)</li>}}" +
            "<divider>{{<hr class=\"@(theme)\">}}%@" +
            "@heading()<ul>@list(Articles){{@item(this)}}</ul>@divider()@out()}} :: RegionFeedModel%@";

        private static HeddleTemplate Compile(string document, Type modelType, TemplateOptions options = null)
        {
            HeddleTemplate.Configure(typeof(RegionTests).GetTypeInfo().Assembly);
            return new HeddleTemplate(document, new CompileContext(options ?? new TemplateOptions(), modelType));
        }

        private static RegionFeedModel Model() => new RegionFeedModel
        {
            Articles = new System.Collections.Generic.List<RegionArticle>
            {
                new RegionArticle { Title = "A", Id = 1 },
                new RegionArticle { Title = "B", Id = 2 }
            },
            ShowHeading = true
        };

        [Fact]
        public void DefaultsRenderWhenNoOverrideBlock()
        {
            var t = Compile(Feed + "@feed()", typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal(
                "<h2 class=\"light\">Home</h2><ul><li>A</li><li>B</li></ul><hr class=\"light\">",
                t.Generate(Model()).Trim());
        }

        [Fact] // The ratified worked example including the @item(this) fill at depth
        public void FillsRenderIncludingTypedFillAtDepth()
        {
            var t = Compile(Feed +
                "@feed(){{@%<heading:heading>{{<h2 class=\"hero\">Latest</h2>}}" +
                "<item:item>{{<li>@(Title)#@(Id)</li>}}%@<p class=\"lede\">intro</p>}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal(
                "<h2 class=\"hero\">Latest</h2><ul><li>A#1</li><li>B#2</li></ul><hr class=\"light\"><p class=\"lede\">intro</p>",
                t.Generate(Model()).Trim());
        }

        [Fact] // Minimal isolate: region call nested in an @if body
        public void FillReachesRegionCallNestedInBranchBody()
        {
            var t = Compile(
                "@%<panel>{{@%<:head>{{[default]}}%@@if(ShowHeading){{@head()}}}} :: RegionFeedModel%@" +
                "@panel(){{@%<head:head>{{[filled]}}%@}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal("[filled]", t.Generate(Model()).Trim());
        }

        [Fact] // Call-scoped, no leak
        public void SecondCallWithoutOverridesRendersDefaults()
        {
            var t = Compile(Feed +
                "@feed(){{@%<heading:heading>{{<h2 class=\"hero\">Latest</h2>}}%@}}|@feed()",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            var output = t.Generate(Model()).Trim();
            var parts = output.Split('|');
            Assert.StartsWith("<h2 class=\"hero\">Latest</h2>", parts[0]);
            Assert.StartsWith("<h2 class=\"light\">Home</h2>", parts[1]);
        }

        [Fact] // HED5019, positioned, single error; candidate error is retracted
        public void PrivateRegionOverrideRaisesHed5019AndRetractsBaseNotFound()
        {
            var t = Compile(Feed + "@feed(){{@%<divider:divider>{{<hr class=\"dark\">}}%@}}",
                typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            var errors = t.CompileResult.Errors;
            var hed5019 = errors.Where(e => e.DiagnosticId == HeddleDiagnosticIds.RegionNotPublic).ToList();
            Assert.Single(hed5019);
            Assert.NotEqual(default, hed5019[0].Position);
            Assert.Contains("divider", hed5019[0].Error);
            Assert.DoesNotContain(errors, e => e.Error.Contains("couldn't be found"));
        }

        [Fact] // Base is in scope: a normal local override, no region routing
        public void InScopeBaseStaysANormalOverride()
        {
            var t = Compile(
                "@%<masthead>{{[site]}}%@" + Feed +
                "@%<masthead:masthead>{{[page]}}%@@masthead()@feed()",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.StartsWith("[page]", t.Generate(Model()).Trim());
        }

        [Fact] // No region, base unresolved: the error stays, byte-identical text
        public void DanglingOverrideKeepsBaseNotFoundError()
        {
            var t = Compile(Feed + "@feed(){{@%<ghost:ghost>{{x}}%@}}", typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            Assert.Contains(t.CompileResult.Errors,
                e => e.Error == "Base definition ghost couldn't be found" &&
                     !e.Position.Equals(default(Heddle.Strings.Core.BlockPosition)));
        }

        [Fact] // dangling override outside any definition-call body keeps today's error too
        public void DanglingOverrideAtDocumentScopeKeepsError()
        {
            var t = Compile("@%<ghost:ghost>{{x}}%@text", typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            Assert.Contains(t.CompileResult.Errors, e => e.Error == "Base definition ghost couldn't be found");
        }

        [Fact] // HED5020 at the second declaration
        public void DuplicatePublicRegionRaisesHed5020()
        {
            var t = Compile(
                "@%<card>{{@%<:head>{{a}}<:head>{{b}}%@@head()}}%@@card()",
                typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            var errors = t.CompileResult.Errors
                .Where(e => e.DiagnosticId == HeddleDiagnosticIds.DuplicateRegionDeclaration).ToList();
            Assert.Single(errors);
            Assert.Contains("card", errors[0].Error);
            Assert.Contains("head", errors[0].Error);
        }

        [Fact] // Public colliding with private keeps the id-less message
        public void PublicRegionCollidingWithPrivateKeepsIdlessMessage()
        {
            var t = Compile(
                "@%<card>{{@%<head>{{a}}<:head>{{b}}%@@head()}}%@@card()",
                typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            Assert.DoesNotContain(t.CompileResult.Errors,
                e => e.DiagnosticId == HeddleDiagnosticIds.DuplicateRegionDeclaration);
            Assert.Contains(t.CompileResult.Errors,
                e => e.Error.Contains("with the same name already exists"));
        }

        [Fact] // A <:x> at document scope is an id-less positioned parse error
        public void DocumentScopePublicRegionIsIdlessError()
        {
            var t = Compile("@%<:x>{{a}}%@text", typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            Assert.Contains(t.CompileResult.Errors,
                e => e.Error == "A public region '<:x>' can only be declared inside a definition body." &&
                     e.DiagnosticId == null);
        }

        [Fact] // Typed override body reading a non-Article member → HED0001
        public void TypedOverrideBodyBadMemberIsHed0001()
        {
            var t = Compile(Feed + "@feed(){{@%<item:item>{{<li>@(Nope)</li>}}%@}}", typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            Assert.Contains(t.CompileResult.Errors,
                e => e.DiagnosticId == HeddleDiagnosticIds.PropertyNotFound && e.Error.Contains("Nope"));
        }

        [Fact] // Non-assignable narrowing: pre-existing id-less error, positioned, fired twice
        public void NonAssignableNarrowingFiresPreexistingIdlessError()
        {
            var t = Compile(Feed + "@feed(){{@%<item:item>{{<li>x</li>}} :: PropSite%@}}",
                typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            var narrows = t.CompileResult.Errors
                .Where(e => e.Error.Contains("isn't assignable to base")).ToList();
            Assert.NotEmpty(narrows);
            Assert.Equal(2, narrows.Count); // the accepted, documented pre-existing double-report (review E)
            Assert.All(narrows, e => Assert.NotEqual(default, e.Position));
        }

        [Fact] // assignable narrowing is accepted and the body types against the narrowed model
        public void AssignableNarrowingTypesTheOverrideBody()
        {
            var t = Compile(Feed +
                "@feed(){{@%<item:item>{{<li>@(Title)/@(Badge)</li>}} :: RegionSpecialArticle%@}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            var model = new RegionFeedModel
            {
                Articles = new System.Collections.Generic.List<RegionArticle>
                {
                    new RegionSpecialArticle { Title = "A", Id = 1, Badge = "hot" }
                }
            };
            Assert.Contains("<li>A/hot</li>", t.Generate(model));
        }

        [Fact] // A fill body calling its own region name resolves to the base default
        public void SelfCallInsideFillResolvesToBaseDefault()
        {
            var t = Compile(Feed +
                "@feed(){{@%<heading:heading>{{[wrap:@heading()]}}%@}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.StartsWith("[wrap:<h2 class=\"light\">Home</h2>]", t.Generate(Model()).Trim());
        }

        [Fact] // A fill body calling a sibling region resolves the sibling's scope entry
        public void SiblingCallInsideFillResolvesSiblingFill()
        {
            var t = Compile(
                "@%<panel>{{@%<:head>{{[h-default]}}<:foot>{{[f-default]}}%@@head()}} :: RegionFeedModel%@" +
                "@panel(){{@%<head:head>{{[h:@foot()]}}<foot:foot>{{[f-filled]}}%@}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal("[h:[f-filled]]", t.Generate(Model()).Trim());
        }

        private const string Panel = "@%<panel>{{@%<:head>{{H}}<:foot>{{F}}%@@head()}} :: object%@";
        private const string FillHead = "@panel(){{@%<head:head>{{[h:@foot()]}}%@}}";

        [Theory]
        [InlineData(Panel, FillHead, "[h:F]")]
        [InlineData(Panel, "@panel(){{@%<head:head>{{@if(true){{@foot()}}}}%@}}", "F")]
        [InlineData("@%<panel>{{@%<:head>{{H}}<:foot>{{@head()}}%@@head()}} :: object%@", FillHead, "[h:H]")]
        [InlineData(Panel, "@panel(){{@%<head:head>{{@foot()}}<foot:foot>{{@head()}}%@}}", "H")]
        [InlineData(Panel + "@%<foot>{{local}}%@", FillHead, "[h:local]")]
        public void SiblingCallsInFillsRespectDefaultsAndExistingBindings(string component, string call, string expected)
        {
            using var t = Compile(component + call, typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal(expected, t.Generate(Model()).Trim());
        }

        [Fact]
        public void ARegionNamedIfDoesNotOpenABranchSet()
        {
            const string fill = "@panel(){{@%<head:head>{{@if()@else(){{B}}}}%@}}";
            using var t = Compile(Panel.Replace("<:foot>", "<:if>") + fill, typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            Assert.Contains(t.CompileResult.Errors, e => e.DiagnosticId == HeddleDiagnosticIds.ElseWithoutIf);
        }

        [Theory]
        [InlineData("else", "@else()", "", "F")]
        [InlineData("else", "@if(true){{A}}KEEP@else()", "", "AKEEPF")]
        [InlineData("elif", "@if(true){{A}}KEEP@elif()", "", "AKEEPF")]
        [InlineData("else", "@if(true){{@else()}}", "", "F")]
        [InlineData("else", "@else()", "<else:else>{{[override:@else()]}}", "[override:F]")]
        public void SiblingRegionsDoNotParticipateInBranchSets(string name, string body, string siblingFill,
            string expected)
        {
            string component = Panel.Replace("<:foot>", "<:" + name + ">");
            string fill = "@panel(){{@%<head:head>{{" + body + "}}" + siblingFill + "%@}}";
            using var t = Compile(component + fill, typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.DoesNotContain(t.Context.CompileWarnings, w => w.DiagnosticId?.StartsWith("HED3") == true);
            Assert.Equal(expected, t.Generate(Model()));
        }

        [Fact]
        public void APrivateSiblingNamedElseLeavesTheBranchExtensionVisible()
        {
            const string fill = "@panel(){{@%<head:head>{{@if(false){{A}}STRIP@else(){{B}}}}%@}}";
            using var t = Compile(Panel.Replace("<:foot>", "<else>") + fill, typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Single(t.Context.CompileWarnings, w => w.DiagnosticId == HeddleDiagnosticIds.BranchTextStripped);
            Assert.Equal("B", t.Generate(Model()));
        }

        [Fact]
        public void FillsCannotReachPrivateSiblings()
        {
            using var t = Compile(Panel.Replace("<:foot>", "<foot>") + FillHead, typeof(RegionFeedModel));
            Assert.False(t.CompileResult.Success);
            Assert.Contains(t.CompileResult.Errors, e => e.Error.Contains("foot"));
        }

        [Fact]
        public void UnfilledSiblingComesFromTheCurrentComponentCall()
        {
            const string first = "@panel(){{@%<head:head>{{@foot()}}<foot:foot>{{filled}}%@}}";
            using var t = Compile(Panel + first + "|" + FillHead + "|@panel()", typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal("filled|[h:F]|H", t.Generate(Model()).Trim());
        }

        [Fact]
        public void OverrideMakesANewlyPublicRegionFillableAfterTheEarlierCall()
        {
            const string original = "@%<panel>{{@%<head>{{A}}%@@head()}} :: object%@";
            const string replacement = "@%<panel:panel>{{@%<:head>{{B}}%@@head()}}%@";
            const string fill = "@panel(){{@%<head:head>{{[X:@head()]}}%@}}";
            using var t = Compile(original + "@panel()|" + replacement + fill, typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal("A|[X:B]", t.Generate(Model()).Trim());
        }

        [Fact]
        public void OverrideMakesAPublicRegionPrivateOnlyForLaterCalls()
        {
            const string replacement = "@%<panel:panel>{{@%<head>{{B}}%@@head()}}%@";
            const string fill = "@panel(){{@%<head:head>{{X}}%@}}";
            const string text = Panel + fill + replacement + fill;
            using var t = Compile(text, typeof(RegionFeedModel));
            var error = Assert.Single(t.CompileResult.Errors, e => e.DiagnosticId == HeddleDiagnosticIds.RegionNotPublic);
            Assert.Equal(text.LastIndexOf("<head:head>", StringComparison.Ordinal), error.Position.StartIndex);
        }

        [Fact] // Typed props and named regions compose independently
        public void PropsAndRegionsCompose()
        {
            var t = Compile(Feed +
                "@feed(theme: \"dark\"){{@%<heading:heading>{{<h2 class=\"@(theme)\">@(title)</h2>}}%@}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            var output = t.Generate(Model()).Trim();
            Assert.StartsWith("<h2 class=\"dark\">Home</h2>", output);
            Assert.Contains("<hr class=\"dark\">", output);
        }

        [Fact] // The documented sibling-override idiom renders unchanged (regression)
        public void SiblingOverrideIdiomStillRenders()
        {
            var t = Compile(
                "@%<shell_header>{{<header>[default]</header>}}" +
                "<page_shell>{{<body>@shell_header()<main>@out()</main></body>}}%@" +
                "@%<shell_header:shell_header>{{<header class=\"hero\">[hero]</header>}}%@" +
                "@page_shell(){{<article>x</article>}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal(
                "<body><header class=\"hero\">[hero]</header><main><article>x</article></main></body>",
                t.Generate(Model()).Trim());
        }

        [Fact] // A self-calling plain sibling override terminates at the base
        public void SelfCallingSiblingOverrideTerminatesAtBase()
        {
            var t = Compile(
                "@%<x>{{[base]}}%@@%<x:x>{{[over:@x()]}}%@@x()",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.Equal("[over:[base]]", t.Generate(Model()).Trim());
        }

        [Fact] // Region state is compile-time only; concurrent renders are identical
        public void ConcurrentRendersAreIdentical()
        {
            var t = Compile(Feed +
                "@feed(){{@%<heading:heading>{{<h2 class=\"hero\">Latest</h2>}}" +
                "<item:item>{{<li>@(Title)#@(Id)</li>}}%@<p>i</p>}}",
                typeof(RegionFeedModel));
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            var model = Model();
            var expected = t.Generate(model);
            var results = new string[64];
            Parallel.For(0, results.Length, i => results[i] = t.Generate(model));
            Assert.All(results, r => Assert.Equal(expected, r));
        }

        [Fact] // LSP-facing seam: the retract clears the error from the parse list too (reference removal)
        public void RetractClearsParseErrorListAsWell()
        {
            HeddleTemplate.Configure(typeof(RegionTests).GetTypeInfo().Assembly);
            var context = new CompileContext(new TemplateOptions(), typeof(RegionFeedModel));
            var t = new HeddleTemplate(Feed + "@feed(){{@%<heading:heading>{{<h2>x</h2>}}%@}}", context);
            Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
            Assert.DoesNotContain(context.CompileErrors, e => e.Error.Contains("couldn't be found"));
        }
    }
}
