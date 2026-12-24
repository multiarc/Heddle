using System;
using System.IO;
using System.Linq;
using Heddle.LanguageServices;
using Xunit;

namespace Heddle.LanguageServices.Tests
{
    /// <summary>
    /// LSP region projection and diagnostics: <c>DefinitionInfo.Regions</c> projects the parse model; completion
    /// offers PUBLIC region names at call-body override positions; HED5019/HED5020 appear as editor diagnostics;
    /// matched fills no longer show base-not-found errors in either diagnostic source.
    /// </summary>
    public class RegionProjectionTests
    {
        private const string Path = "doc.heddle";

        private const string Panel =
            "@%<panel>{{@%<:head>{{[h-default]}}<:foot>{{[f-default]}}%@@head()}} :: object%@";
        [Theory]
        [InlineData("cafe\u0301card")]
        [InlineData("cafe\u203fcard")]
        [InlineData("cafe\u200dcard")]
        public void CompletionRecognizesUnicodeRegionPrefixes(string name)
        {
            var (text, offset) = CorpusFixture.At(Panel.Replace("head", name) +
                "@panel(){{@%<" + name.Substring(0, 6) + "§%@}}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            var item = Assert.Single(service.GetCompletions(Path, offset).Items, next => next.Label == name);
            Assert.Equal(name + ":" + name, item.InsertText);
            Assert.Equal(6, item.RegionEdit?.Length);
            Assert.Null(item.RegionEdit?.BaseStart);
        }

        [Theory]
        [InlineData("@panel(){{@%<he§ad:head>{{Y}}%@")]
        [InlineData("@panel(){{@% @* note *@ <§head:head>{{Y}}%@}}")]
        [InlineData("@panel(){{@% @* note *@ <he§")]
        [InlineData("@panel(){{@% @* example @foo( *@ <he§ad:head>{{Y}}%@}}")]
        [InlineData("@panel(){{@%< he§ad:head>{{Y}}%@}}")]
        [InlineData("@panel(){{@%< @* leading *@ he§ad:head>{{Y}}%@}}")]
        public void RegionCompletionWithTriviaAndOpenBodies(string marked)
        {
            var (text, offset) = CorpusFixture.At(Panel + marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Contains("foot", CorpusFixture.Labels(service.GetCompletions(Path, offset)));
        }

        [Theory]
        [InlineData("@panel(){{@if(true){{A}}<§h1>Title</h1>}}")]
        [InlineData("@panel(){{@if(true){{A}}<h§")]
        [InlineData("@%<foot>{{local}}%@@panel(){{@%<head§:head>{{Y}}%@}}")]
        [InlineData("@panel(){{@%<foot>{{local}}<he§ad:head>{{Y}}%@}}")]
        public void RegionCompletionExcludesLiteralHtmlAndLocallyBoundNames(string marked)
        {
            var (text, offset) = CorpusFixture.At(Panel + marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.DoesNotContain("foot", CorpusFixture.Labels(service.GetCompletions(Path, offset)));
        }

        private const string Mutual = "@panel(){{@%<head:head>{{@foot()}}<foot:foot>{{@head()}}%@}}";

        [Theory]
        [InlineData("head", "@foot()", "<foot:foot>")]
        [InlineData("head", "@head()", "<:head>")]
        [InlineData("foot", "@head()", "<head:head>")]
        [InlineData("foot", "@foot()", "<:foot>")]
        public void ReciprocalFillsUseTheFirstEnteredRegion(string entry, string reference, string target)
        {
            string text = Panel.Replace("@head()", "@" + entry + "()") + Mutual;
            using var service = CorpusFixture.NewTypelessService();
            var analysis = service.Analyze(Path, text, 1);
            Assert.Empty(analysis.Diagnostics);
            int offset = text.LastIndexOf(reference, StringComparison.Ordinal) + 2;
            Assert.Equal(text.IndexOf(target, StringComparison.Ordinal), service.GetDefinition(Path, offset)?.Offset);
        }

        [Fact]
        public void NestedRegionCallsKeepTransitiveRebindings()
        {
            const string component = "@%<panel>{{@%<:a>{{A}}<:b>{{B}}<:c>{{C}}%@@if(true){{@a()}}}}%@";
            var (text, offset) = CorpusFixture.At(component +
                "@panel(){{@%<a:a>{{@b()}}<b:b>{{@if(true){{@c()}}}}<c:c>{{@§a()}}%@}}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Equal(text.IndexOf("<:a>", StringComparison.Ordinal), service.GetDefinition(Path, offset)?.Offset);
        }

        [Fact]
        public void EditedComponentCanChangeTheEntryRegionThroughAnImportAlias()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, Panel);
                const string text = "@<<{{./panel.heddle}}" + Mutual;
                int offset = text.LastIndexOf("@head()", StringComparison.Ordinal) + 2;
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                var original = service.GetDefinition(Path, offset);
                Assert.Equal(library, original?.SourcePath);
                Assert.Equal(Panel.IndexOf("<:head>", StringComparison.Ordinal), original.Offset);
                service.Analyze(library, Panel.Replace("@head()", "@foot()"), 2);
                var moved = service.GetDefinition(Path, offset);
                Assert.Equal(Path, moved?.SourcePath);
                Assert.Equal(text.IndexOf("<head:head>", StringComparison.Ordinal), moved.Offset);
                service.Close(library);
                Assert.Equal(library, service.GetDefinition(Path, offset)?.SourcePath);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("@panel(title: \"(\"){{@%<§%@}}")]
        [InlineData("@panel(title: \"(\"){{@%<§")]
        [InlineData("@panel(title: \"(\"){{@%<he§")]
        [InlineData("@panel(title: \")\"){{@%<he§%@}}")]
        [InlineData("@panel(title: \"(\"){{@%<he§ad:head>{{Y}}%@}}")]
        [InlineData("@panel(title: \"{{)\"){{@%<§%@}}")]
        [InlineData("@panel(@* ) *@ title: \"text\"){{@%<§%@}}")]
        public void CompletionUsesTheParsedOwnerAcrossLiteralsAndComments(string marked)
        {
            var (text, offset) = CorpusFixture.At(Panel.Replace("<panel>", "<panel(title: string)>") + marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            var names = CorpusFixture.Labels(service.GetCompletions(Path, offset));
            Assert.Contains("head", names);
            Assert.Contains("foot", names);
        }

        [Fact]
        public void UnfilledPublicSiblingCompilesAndNavigatesToItsDefault()
        {
            var (text, offset) = CorpusFixture.At(Panel + "@panel(){{@%<head:head>{{[h:@fo§ot()]}}%@}}");
            using var service = CorpusFixture.NewTypelessService();
            var analysis = service.Analyze(Path, text, 1);
            Assert.Empty(analysis.Diagnostics);
            Assert.Equal(text.IndexOf("<:foot>", StringComparison.Ordinal), service.GetDefinition(Path, offset)?.Offset);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void VisibilityFollowsTheBodyAtEachCall(bool publicFirst)
        {
            const string fill = "@panel(){{@%<head:head>{{X:@head()}}%@}}";
            var first = publicFirst ? Panel : Panel.Replace("<:head>", "<head>");
            var second = "@%<panel:panel>{{@%<" + (publicFirst ? "" : ":") + "head>{{B}}%@@head()}}%@";
            var text = first + fill + second + fill;
            using var service = CorpusFixture.NewTypelessService();
            var analysis = service.Analyze(Path, text, 1);
            var active = Assert.Single(analysis.Definitions, d => d.Name == "panel");
            var region = Assert.Single(active.Regions);
            Assert.Equal("head", region.Name);
            Assert.Equal(!publicFirst, region.IsPublic);
            var privacy = Assert.Single(analysis.Diagnostics, d => d.Id == "HED5019");
            int firstCall = first.Length;
            int secondCall = first.Length + fill.Length + second.Length;
            int header = fill.IndexOf("<head:head>", StringComparison.Ordinal);
            Assert.Equal((publicFirst ? secondCall : firstCall) + header, privacy.Offset);
            Check(firstCall, publicFirst);
            Check(secondCall, !publicFirst);

            void Check(int start, bool isPublic)
            {
                var target = service.GetDefinition(Path, start + fill.IndexOf("@head()", StringComparison.Ordinal) + 2);
                if (isPublic)
                {
                    Assert.Equal(text.IndexOf("<:head>", StringComparison.Ordinal), target?.Offset);
                    var hover = service.GetHover(Path, start + fill.IndexOf("@head()", StringComparison.Ordinal) + 2);
                    Assert.Contains("public region", hover?.Markdown);
                    Assert.Contains("<panel>", hover.Markdown);
                }
                else
                    Assert.Null(target);
                var names = CorpusFixture.Labels(service.GetCompletions(Path, start + header + 1));
                Assert.Equal(isPublic, names.Contains("head"));
                Assert.Equal(start == firstCall, names.Contains("foot"));
                foreach (var identifier in new[] { header + 1, header + 5, header + 6, header + 10 })
                {
                    var hover = service.GetHover(Path, start + identifier);
                    Assert.NotNull(hover);
                    Assert.Contains(isPublic ? "public region" : "private region", hover.Markdown);
                    Assert.Contains("<panel>", hover.Markdown);
                }
            }
        }

        [Fact]
        public void FillHoverUsesTheComponentAndRegionTypeAtTheCallSite()
        {
            const string first = "@%<other>{{@%<head>{{private}}%@}}%@";
            const string typed = "@%<panel>{{@%<:head :: Corpus.Article>{{original}}%@@head()}}%@";
            const string replacement = "@%<panel:panel>{{@%<:head :: Corpus.Menu>{{edited}}%@@head()}}%@";
            const string call = "@panel(){{@%<head:head>{{fill}}%@}}";
            const string text = first + typed + call + replacement + call;
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Path, text, 1);
            Assert.Contains("Corpus.Article", service.GetHover(Path, text.IndexOf("<head:head>", StringComparison.Ordinal) + 2)?.Markdown);
            Assert.Contains("Corpus.Menu", service.GetHover(Path, text.LastIndexOf("<head:head>", StringComparison.Ordinal) + 7)?.Markdown);
        }

        [Fact]
        public void RemovingAllRegionsDoesNotKeepOldVisibility()
        {
            const string text = Panel + "@%<panel:panel>{{blank}}%@@panel(){{@%<head:head>{{Y}}%@}}";
            using var service = CorpusFixture.NewTypelessService();
            var analysis = service.Analyze(Path, text, 1);
            Assert.Empty(Assert.Single(analysis.Definitions, d => d.Name == "panel").Regions);
            Assert.Contains(analysis.Diagnostics, d => d.Message.Contains("couldn't be found"));
        }

        [Theory]
        [InlineData("@panel(){{@%<head:head>{{[h:@he§ad()]}}%@}}", "<:head>")]
        [InlineData("@panel(){{@%<head:head>{{[h:@fo§ot()]}}<foot:foot>{{[f-filled]}}%@}}", "<foot:foot>")]
        [InlineData("@panel(){{@%<head:head>{{@if(true){{@out(fo§ot())}}}}<foot:foot>{{X}}%@}}", "<foot:foot>")]
        [InlineData("@panel(){{@%<head:he§ad>{{Y}}%@}}", "<:head>")]
        [InlineData("@panel(){{@%<head:head>{{@* note *@ @fo§ot()}}%@}}", "<:foot>")]
        public void FillReferencesResolveInTheCallingComponent(string marked, string declaration)
        {
            var (text, offset) = CorpusFixture.At("@* before *@\r\n" + Panel + "\n" + marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            var target = service.GetDefinition(Path, offset);
            Assert.Equal(Path, target?.SourcePath);
            Assert.Equal(text.IndexOf(declaration, StringComparison.Ordinal), target.Offset);
            Assert.StartsWith(declaration, text.Substring(target.Offset, target.Length));
        }

        [Fact]
        public void DistinctCallsDoNotShareSiblingFills()
        {
            const string first = "@panel(){{@%<head:head>{{@foot()}}<foot:foot>{{first}}%@}}";
            var (text, offset) = CorpusFixture.At(Panel + first +
                "@panel(){{@%<head:head>{{@fo§ot()}}<foot:foot>{{second}}%@}}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Equal(text.LastIndexOf("<foot:foot>", StringComparison.Ordinal),
                service.GetDefinition(Path, offset)?.Offset);
        }

        [Theory]
        [InlineData("@panel(){{@%<head:head>{{@* @fo§ot() *@}}<foot:foot>{{X}}%@}}")]
        [InlineData("@panel(){{@%<head:head>{{@foot()}}<foot:foot>{{X}}%@@fo§ot()}}")]
        [InlineData("@panel(){{@%<unknown:unknown>{{@fo§ot()}}<foot:foot>{{X}}%@}}")]
        [InlineData("@panel(){{@%<head:head>{{@fo§ot()}}<foot:foot>{{X}}%@}}", false)]
        public void FillsDoNotEscapeTheirPublicScope(string marked, bool publicFoot = true)
        {
            var (text, offset) = CorpusFixture.At((publicFoot ? Panel : Panel.Replace("<:foot>", "<foot>")) + marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Null(service.GetDefinition(Path, offset));
        }

        [Fact]
        public void FillSelfCallTracksEditedImportedDefault()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, Panel);
                var (text, offset) = CorpusFixture.At("@<<{{panel.heddle}}\n@panel(){{@%<head:head>{{@he§ad()}}%@}}");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                const string edited = "\r\n@* edited *@\r\n" + Panel;
                service.Analyze(library, edited, 2);
                var target = service.GetDefinition(Path, offset);
                Assert.Equal(library, target?.SourcePath);
                Assert.Equal(edited.IndexOf("<:head>", StringComparison.Ordinal), target.Offset);
                Assert.Equal(2, target.Lines.OffsetToPosition(target.Offset).Line);
                service.Analyze(library, Panel.Replace("<:head>", "<head>"), 3);
                Assert.Null(service.GetDefinition(Path, offset));
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        private const string Feed =
            "@%<feed>{{" +
            "@%<:heading>{{<h2>d</h2>}}" +
            "<:item :: Corpus.Article>{{<li>@(Title)</li>}}" +
            "<divider>{{<hr>}}%@" +
            "@heading()@divider()@out()}}%@\n";

        [Fact]
        public void DefinitionInfoProjectsRegions()
        {
            using var service = CorpusFixture.NewTypedService();
            var analysis = service.Analyze(Path, "@model(){{Corpus.Blog}}\n" + Feed + "@feed()", 1);
            var feed = analysis.Definitions.FirstOrDefault(d => d.Name == "feed");
            Assert.NotNull(feed);
            Assert.Equal(3, feed.Regions.Count);
            var heading = feed.Regions.First(r => r.Name == "heading");
            Assert.True(heading.IsPublic);
            var item = feed.Regions.First(r => r.Name == "item");
            Assert.True(item.IsPublic);
            Assert.Equal("Corpus.Article", item.TypeName);
            var divider = feed.Regions.First(r => r.Name == "divider");
            Assert.False(divider.IsPublic);
        }

        [Fact]
        public void CompletionOffersPublicRegionsAtOverridePosition()
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Blog}}\n" + Feed + "@feed(){{@%<§%@}}");
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Path, text, 1);
            var labels = CorpusFixture.Labels(service.GetCompletions(Path, offset));
            Assert.Contains("heading", labels);
            Assert.Contains("item", labels);
            Assert.DoesNotContain("divider", labels); // private — not offered
        }

        [Fact]
        public void HoverShowsRegionVisibilityAndType()
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Blog}}\n" + Feed + "@feed(){{@%<it§em:item>{{x}}%@}}");
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Path, text, 1);
            var hover = service.GetHover(Path, offset);
            Assert.NotNull(hover);
            Assert.Contains("<:item> :: Corpus.Article", hover.Markdown);
            Assert.Contains("public region", hover.Markdown);
        }

        [Fact]
        public void Hed5019SurfacesAsEditorDiagnostic()
        {
            using var service = CorpusFixture.NewTypedService();
            var analysis = service.Analyze(Path,
                "@model(){{Corpus.Blog}}\n" + Feed + "@feed(){{@%<divider:divider>{{y}}%@}}", 1);
            Assert.Contains(analysis.Diagnostics, d => d.Id == "HED5019");
            // The retracted base-not-found error is gone from both diagnostic sources.
            Assert.DoesNotContain(analysis.Diagnostics, d => d.Message.Contains("couldn't be found"));
        }

        [Fact]
        public void Hed5020SurfacesAsEditorDiagnostic()
        {
            using var service = CorpusFixture.NewTypedService();
            var analysis = service.Analyze(Path,
                "@model(){{Corpus.Blog}}\n@%<card>{{@%<:head>{{a}}<:head>{{b}}%@@head()}}%@@card()", 1);
            Assert.Contains(analysis.Diagnostics, d => d.Id == "HED5020");
        }

        [Fact]
        public void MatchedFillLeavesNoDiagnostics()
        {
            using var service = CorpusFixture.NewTypedService();
            var analysis = service.Analyze(Path,
                "@model(){{Corpus.Blog}}\n" + Feed + "@feed(){{@%<heading:heading>{{<h2>x</h2>}}%@}}", 1);
            Assert.DoesNotContain(analysis.Diagnostics, d => d.Message.Contains("couldn't be found"));
        }
    }
}
