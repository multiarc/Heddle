using System;
using System.IO;
using System.Linq;
using System.Threading;
using Heddle.LanguageServer;
using Heddle.LanguageServer.Protocol;
using Xunit;

namespace Heddle.LanguageServices.Tests
{
    public class RegionVisibilityTests
    {
        private const string Public = "@%<panel>{{@%<:head>{{H}}%@@head()}}%@";
        private const string Private = "@%<panel>{{@%<head>{{P}}%@@head()}}%@";
        private const string Page = "@<<{{./panel.heddle}} @panel(){{@%<head:head>{{@head()}}%@}}";
        private const string Caller = "page.heddle";
        private const string OrdinaryHead = "@%<head(label: string = \"old\")>{{local}}%@";

        [Fact]
        public void UncalledDefinitionDoesNotBorrowAListElementAfterAComment()
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Blog}}@list(Articles){{" +
                "@(@* hidden text before the local definition *@Title)@%<panel>{{@(§Rating)}}%@}}");
            using var service = CorpusFixture.NewTypedService();
            Assert.Empty(service.Analyze(Caller, text, 1).Scopes.GetModelTypesAt(offset));
            Assert.Null(service.GetHover(Caller, offset));
            Assert.DoesNotContain(service.GetCompletions(Caller, offset).Items, i => i.Label == "Rating");
        }

        [Theory]
        [InlineData("")]
        [InlineData("@* a long hidden comment before the member *@")]
        public void NestedAbstractBodyRequiresItsOwnCallSite(string trivia)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@if(true){{@(Title)" +
                "@%<widget>{{@(" + trivia + "§Title)}}%@}}");
            using var service = CorpusFixture.NewTypedService();
            var uncalled = service.Analyze(Caller, text, 1);
            Assert.Empty(uncalled.Scopes.GetModelTypesAt(offset));
            Assert.Null(service.GetHover(Caller, offset));
            Assert.DoesNotContain(service.GetCompletions(Caller, offset).Items, i => i.Label == "Title");
            var called = service.Analyze(Caller, text.Insert(text.Length - 2, "@widget()"), 2);
            Assert.Contains(called.Scopes.GetModelTypesAt(offset), t => t.Type.Name == "Article");
            Assert.Contains("Title", service.GetHover(Caller, offset)?.Markdown);
            Assert.Contains(service.GetCompletions(Caller, offset).Items, i => i.Label == "Title");
        }

        [Theory]
        [InlineData("@%<card(label: System.§String)>{{x}}%@")]
        [InlineData("@%<card(label: Sys§tem.String)>{{x}}%@")]
        [InlineData("@%<card>{{x}} :: System.§String%@")]
        [InlineData("@%<card(label: string = tr§ue)>{{x}}%@")]
        public void DeclarationTokensDoNotOfferExpressionEdits(string marked)
        {
            var (text, offset) = CorpusFixture.At(marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            Assert.Empty(service.GetCompletions(Caller, offset).Items);
        }

        [Theory]
        [InlineData("@badge(Author){{@(@* a long source note *@§Name)}}")]
        [InlineData("@badge(Author){{@if(true){{@(@* hidden 👋 *@\r\n§Name)}}}}")]
        [InlineData("@%<card>{{@(@* long hidden comment *@§Name)}}%@ @card(Author)")]
        public void NarrowedBodySpansIncludeHiddenTokens(string marked)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(Path.Combine(root.FullName, "panel.heddle"), Public);
                using var service = CorpusFixture.NewTypedService(root.FullName);
                var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@<<{{panel.heddle}}" + marked);
                var analysis = service.Analyze(Caller, text, 1);
                Assert.Contains(analysis.Scopes.GetModelTypesAt(offset), t => t.Type.Name == "Author");
                Assert.Contains("Name", service.GetHover(Caller, offset)?.Markdown);
                var items = service.GetCompletions(Caller, offset).Items;
                Assert.Contains(items, i => i.Label == "Name");
                Assert.DoesNotContain(items, i => i.Label == "Title");
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void ImportedWorkspaceExtensionCanSupplyARegionCallScope()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                const string panel = "@%<panel>{{@%<:head :: Corpus.Author>{{H}}%@@badge(Author){{@head(this)}}}} :: Corpus.Article%@";
                File.WriteAllText(Path.Combine(root.FullName, "panel.heddle"), panel);
                using var service = CorpusFixture.NewTypedService(root.FullName);
                var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@<<{{panel.heddle}}" +
                    "@panel(){{@%<head:head>{{@(§Name)}}%@}}");
                var original = service.Analyze(Caller, text, 1);
                Assert.Contains(original.Scopes.GetModelTypesAt(offset), t => t.Type.Name == "Author");
                Assert.Contains("Name", service.GetHover(Caller, offset)?.Markdown);
                Assert.Contains(service.GetCompletions(Caller, offset).Items, i => i.Label == "Name");
                Assert.Same(original, service.GetAnalysis(Caller));
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void UnrelatedImportPreservesLocalExtensionScopes()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(Path.Combine(root.FullName, "panel.heddle"), Public);
                using var service = CorpusFixture.NewTypedService(root.FullName);
                var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@<<{{panel.heddle}}@badge(Author){{@(§Name)}}");
                service.Analyze(Caller, text, 1);
                Assert.Contains("Name", service.GetHover(Caller, offset)?.Markdown);
                Assert.Contains(service.GetCompletions(Caller, offset).Items, i => i.Label == "Name");
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("@(§Title)", false)]
        [InlineData("@((true ? this : this).§Title)", false)]
        [InlineData("@list(rows){{@(§Title)}}", true)]
        [InlineData("@list(rows){{@if(true){{@((this).§Title)}}}}", true)]
        public void OpenImportRebindsTheActualRegionArgumentAndDependentList(string body, bool list)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                const string panel = "@%<panel(rows: Corpus.Article[] = null)>{{@%<:head>{{H}}%@@head()}} :: Corpus.Article%@";
                string library = Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, panel);
                using var service = CorpusFixture.NewTypedService(root.FullName);
                var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@<<{{panel.heddle}}" +
                    "@panel(){{@%<head:head>{{" + body + "}}%@}}");
                var original = service.Analyze(Caller, text, 1);
                Assert.Contains("Title", service.GetHover(Caller, offset)?.Markdown);
                string edited = list ? panel.Replace("Corpus.Article[]", "Corpus.Author[]")
                    : panel.Replace("@head()", "@head(Author)");
                service.Analyze(library, edited, 2);
                var items = service.GetCompletions(Caller, offset).Items;
                Assert.Contains(items, i => i.Label == "Name");
                Assert.DoesNotContain(items, i => i.Label == "Title");
                Assert.Null(service.GetHover(Caller, offset));
                Assert.Same(original, service.GetAnalysis(Caller));
                service.Close(library);
                Assert.Contains("Title", service.GetHover(Caller, offset)?.Markdown);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("@list(::Articles){{@(§Title)}}", true)]
        [InlineData("@list(::Articles){{@if(true){{@(§Title)}}}}", true)]
        [InlineData("@list(::Articles){{@((true ? this : this).§Title)}}", true)]
        [InlineData("@if(true){{@(§Title)}}", false)]
        [InlineData("@if(true){{@((true ? this : this).§Title)}}", false)]
        public void EditedFillOnlyChangesBodiesThatInheritItsModel(string body, bool list)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                const string panel = "@%<panel>{{@%<:head :: Corpus.Article>{{H}}%@@head()}} :: Corpus.Article%@";
                string library = Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, panel);
                using var service = CorpusFixture.NewTypedService(root.FullName);
                var (text, offset) = CorpusFixture.At("@model(){{Corpus.Blog}}@<<{{panel.heddle}}" +
                    "@panel(Articles[0]){{@%<head:head>{{" + body + "}}%@}}");
                var original = service.Analyze(Caller, text, 1);
                Assert.Contains("Title", service.GetHover(Caller, offset)?.Markdown);
                service.Analyze(library, panel.Replace(":head :: Corpus.Article", ":head :: Corpus.Author")
                    .Replace("@head()", "@head(Author)"), 2);
                var items = service.GetCompletions(Caller, offset).Items;
                Assert.Equal(list, items.Any(i => i.Label == "Title"));
                Assert.Equal(!list, items.Any(i => i.Label == "Name"));
                Assert.Equal(list, service.GetHover(Caller, offset)?.Markdown.Contains("Title") == true);
                Assert.Same(original, service.GetAnalysis(Caller));
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData("this.")]
        [InlineData("(true ? this : this).")]
        public void TypedFillModelTracksTheOpenRegionDeclaration(string receiver)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                const string panel = "@%<panel>{{@%<:head :: Corpus.Article>{{H}}%@@head()}} :: Corpus.Article%@";
                string library = Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, panel);
                using var service = CorpusFixture.NewTypedService(root.FullName);
                var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@<<{{panel.heddle}}" +
                    "@panel(){{@%<head:head>{{@(" + receiver + "§Title)}}%@}}");
                var original = service.Analyze(Caller, text, 1);
                Assert.Contains("Title", service.GetHover(Caller, offset)?.Markdown);
                service.Analyze(library, panel.Replace(":head :: Corpus.Article", ":head :: Corpus.Author")
                    .Replace("@head()", "@head(Author)"), 2);
                var items = service.GetCompletions(Caller, offset).Items;
                Assert.Contains(items, i => i.Label == "Name");
                Assert.DoesNotContain(items, i => i.Label == "Title");
                Assert.Null(service.GetHover(Caller, offset));
                Assert.Same(original, service.GetAnalysis(Caller));
                service.Close(library);
                Assert.Contains("Title", service.GetHover(Caller, offset)?.Markdown);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("Title", true)]
        [InlineData("Summary", false)]
        public void ComputedMembersRequireEveryCallerAndReportIdenticalTypesOnce(string property, bool common)
        {
            var (text, offset) = CorpusFixture.At("@%<panel>{{@(upper(" + property + ").§Length)}}%@" +
                "@model(){{Corpus.Page}}@panel(Article)@panel(Menu)");
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, offset).Items;
            Assert.Equal(common, items.Any(i => i.Label == "Length"));
            var hover = service.GetHover(Caller, offset);
            if (common)
            {
                Assert.Contains("Length", hover?.Markdown);
                Assert.DoesNotContain("varies by call site", hover.Markdown);
            }
            else
                Assert.Null(hover);
        }

        [Fact]
        public void TypeAnnotationsCannotHoverAsModelMembers()
        {
            const string text = "@using(){{Title = Corpus.Page}}@model(){{Corpus.Article}}" +
                "@%<card(label: Title)>{{x}} :: Title%@";
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            Assert.Null(service.GetHover(Caller, text.LastIndexOf("Title", StringComparison.Ordinal)));
            Assert.Null(service.GetHover(Caller, text.IndexOf("label: Title", StringComparison.Ordinal) + 7));
        }

        [Theory]
        [InlineData("(true ? Author : Author)", "Corpus.Author", "Name")]
        [InlineData("(true ? Author : Author)", "Corpus.Article", "Title")]
        [InlineData("Author[0]", "Corpus.Article[]", "Title")]
        public void ComputedMembersUseTheOpenComponentPropType(string receiver, string type, string member)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string library = Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, TypedPanel);
                using var service = CorpusFixture.NewTypedService(root.FullName);
                var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@<<{{panel.heddle}}" +
                    "@panel(){{@%<head:head>{{@(" + receiver + ".§" + member + ")}}%@}}");
                var original = service.Analyze(Caller, text, 1);
                string edited = TypedPanel.Replace("string = \"x\"", type + " = null");
                service.Analyze(library, edited, 2);
                var items = service.GetCompletions(Caller, offset).Items;
                Assert.Contains(items, i => i.Label == member);
                Assert.DoesNotContain(items, i => i.Label == "Length");
                Assert.Contains(member, service.GetHover(Caller, offset + 1)?.Markdown);
                service.Analyze(library, TypedPanel.Replace("string = \"x\"", "bool = true"), 3);
                Assert.Null(service.GetHover(Caller, offset + 1));
                Assert.DoesNotContain(service.GetCompletions(Caller, offset).Items, i => i.Label == "Length");
                Assert.Same(original, service.GetAnalysis(Caller));
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("Corpus.Article", "(Author).", "Name")]
        [InlineData("Corpus.Article", "(this).", "Title")]
        [InlineData("Corpus.Article", "(this.Author).", "Name")]
        [InlineData("Corpus.Blog", "Articles[0].", "Title")]
        [InlineData("Corpus.Blog", "(Articles[0]).Author.", "Name")]
        [InlineData("Corpus.Article", "upper(Title).", "Length")]
        [InlineData("Corpus.Article", "(true ? Title : Summary).", "Length")]
        public void NativeExpressionMembersKeepTheResolvedReceiver(string model, string path, string member)
        {
            string prefix = "@model(){{" + model + "}}@(" + path;
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, prefix + ")", 1);
            var items = service.GetCompletions(Caller, prefix.Length).Items;
            Assert.Contains(items, i => i.Label == member);
            service.Analyze(Caller, prefix + member + ")", 2);
            var hover = service.GetHover(Caller, prefix.Length + 1);
            Assert.Contains(member, hover?.Markdown);
            Assert.Equal(prefix.Length, hover.Offset);
        }

        [Fact]
        public void MemberCompletionDoesNotRestartAtTheModelAfterGroupingAProp()
        {
            const string text = "@model(){{Corpus.Article}}" +
                "@%<card(page: Corpus.Page = null)>{{@((page).Article.Author.Name.)}} :: Corpus.Article%@@card()";
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, text.IndexOf(".)", StringComparison.Ordinal) + 1).Items;
            Assert.Contains(items, i => i.Label == "Length");
            Assert.DoesNotContain(items, i => i.Label == "Title");
        }

        [Theory]
        [InlineData("@out(a():b§())")]
        [InlineData("@out(a() : @*keep*@ §)")]
        [InlineData("@out(a():§")]
        [InlineData("@out(b§():a())")]
        [InlineData("@out(a():out(a():b§()))")]
        public void NestedCallChainsOfferVisibleDefinitionsAndExtensions(string marked)
        {
            var (text, offset) = CorpusFixture.At("@%<a>{{A}}<b>{{B}}%@" + marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, offset).Items;
            Assert.Contains(items, i => i.Label == "b" && i.Kind == CompletionItemKind.Definition);
            Assert.Contains(items, i => i.Label == "if" && i.Kind == CompletionItemKind.Extension);
        }

        [Theory]
        [InlineData("@card(style: §)")]
        [InlineData("@(true ? Title : §)")]
        public void ValueColonKeepsExpressionCompletions(string marked)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}" + Card + marked);
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, offset).Items;
            Assert.Contains(items, i => i.Label == "Title");
            Assert.DoesNotContain(items, i => i.Kind == CompletionItemKind.Extension);
        }

        [Theory]
        [InlineData("@(Author. @* Na§me *@ Name)")]
        [InlineData("@* Ti§tle *@")]
        [InlineData("@(\"Ti§tle\")")]
        [InlineData("@{ Ti§tle }@")]
        [InlineData("Normal text Ti§tle")]
        public void HoverRequiresAnActualMemberToken(string marked)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}" + marked);
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            Assert.Null(service.GetHover(Caller, offset));
        }

        [Theory]
        [InlineData("@card(Art§)")]
        [InlineData("@card(Ar§ticle, style: \"wide\")")]
        [InlineData("@card(Art§, style: \"wide\")")]
        [InlineData("@card(§, style: \"wide\")")]
        public void FirstArgumentOffersThePositionalModelAsWellAsUnpassedProps(string argument)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Page}}" +
                "@%<card(style: string = \"plain\")>{{X}} :: Corpus.Article%@" + argument);
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, offset).Items;
            var model = Assert.Single(items, i => i.Label == "Article");
            Assert.Equal(CompletionItemKind.Property, model.Kind);
            Assert.Equal(!argument.Contains("style:"), items.Any(i => i.Label == "style"));
            int start = text.LastIndexOf("@card(", StringComparison.Ordinal) + "@card(".Length;
            int end = text.IndexOfAny(new[] { ',', ')' }, start);
            var edited = text.Remove(start, end - start).Insert(start, model.InsertText);
            Assert.Empty(service.Analyze(Caller, edited, 2).Diagnostics);
        }

        [Theory]
        [InlineData("@card(style: Author.§)")]
        [InlineData("@card(style: Author.Na§me)")]
        [InlineData("@card(style: Author. @* ( *@ §)")]
        [InlineData("@card(style: Author.§, compact: true)")]
        [InlineData("@card(compact: true, style: Author.§)")]
        [InlineData("@card(style: upper(Author.§))")]
        [InlineData("@card(style: \"(\" + Author.§)")]
        public void MemberCompletionPreservesTheNamedArgumentValue(string argument)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}" +
                "@%<card(style: string, compact: bool = false)>{{X}}%@" + argument);
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            Assert.Contains(service.GetCompletions(Caller, offset).Items, item => item.Label == "Name");
        }

        [Theory]
        [InlineData("st§")]
        [InlineData("s§tyle")]
        [InlineData("upper(st§)")]
        public void ExpressionCompletionRetainsLocalPropsDuringTyping(string expression)
        {
            var (text, offset) = CorpusFixture.At("@%<card(style: string = \"plain\")>{{@(" +
                expression + ")}}%@@card()");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            Assert.Contains(service.GetCompletions(Caller, offset).Items, item => item.Label == "style");
        }

        private const string TypedPanel = "@%<panel(Author: string = \"x\")>{{@%<:head>{{H}}%@@head()}} :: Corpus.Article%@";

        [Theory]
        [InlineData("Author.§", "Length", "Name")]
        [InlineData("Author @* keep *@ . §", "Length", "Name")]
        [InlineData("Author. @* keep *@ §", "Length", "Name")]
        [InlineData("Author. @* keep *@ Le§", "Length", "Name")]
        [InlineData("Author.Le§ngth", "Length", "Name")]
        [InlineData("this.Author.§", "Name", "Length")]
        [InlineData("::Author.§", "Name", "Length")]
        public void MemberCompletionUsesThePropUnlessExplicitlyBypassed(string path, string expected, string hidden)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}" + TypedPanel +
                "@panel(){{@%<head:head>{{@(" + path + ")}}%@}}");
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, offset).Items;
            Assert.Contains(items, item => item.Label == expected);
            Assert.DoesNotContain(items, item => item.Label == hidden);
        }

        [Theory]
        [InlineData("Author.§", "Length")]
        [InlineData("§", "Author")]
        [InlineData("Au§", "Author")]
        public void MemberCompletionFollowsTheLivePropInAFill(string path, string expected)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}@<<{{panel.heddle}}" +
                "@panel(){{@%<head:head>{{@(" + path + ")}}%@}}");
            using var service = CorpusFixture.NewTypedService();
            var caller = service.Analyze(Caller, text, 1);
            var items = service.CompleteSnapshot(caller, offset, CancellationToken.None, _ => TypedPanel).Items;
            Assert.Contains(items, item => item.Label == expected);
            Assert.DoesNotContain(items, item => item.Label == "Name");
            if (expected == "Author")
                Assert.Contains("string", Assert.Single(items, i => i.Label == "Author").Detail);
        }

        [Theory]
        [InlineData("Author.Le§ngth")]
        [InlineData("Author. @* keep *@ Le§ngth")]
        public void PropPathHoverFollowsTheSameRootAsCompletion(string path)
        {
            var (text, offset) = CorpusFixture.At("@model(){{Corpus.Article}}" + TypedPanel +
                "@panel(){{@%<head:head>{{@(" + path + ")}}%@}}");
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Caller, text, 1);
            Assert.Contains("Length", service.GetHover(Caller, offset)?.Markdown);
        }

        [Fact]
        public void RegionProjectionUsesTheOwningDocumentsCoordinates()
        {
            const string declared = "<:head>{{H}}";
            const string replacement = "<head:head>{{R}}";
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string library = Path.Combine(root.FullName, "panel.heddle");
                foreach (string extra in new[] { "", replacement })
                {
                    string text = "@* skipped *@\r\n@%<panel>{{@%" + declared + extra + "%@@head()}}%@";
                    File.WriteAllText(library, text);
                    using var service = CorpusFixture.NewTypelessService(root.FullName);
                    foreach (string prefix in new[] { text, "@<<{{panel.heddle}}" })
                    {
                        string page = prefix + "@panel(){{@%<head:head>{{X}}%@}}";
                        var analysis = service.Analyze(Caller, page, 1);
                        var region = Assert.Single(analysis.Definitions.Single(d => d.Name == "panel").Regions);
                        var target = service.GetDefinition(Caller, page.LastIndexOf("head", StringComparison.Ordinal));
                        Assert.Equal(target?.Offset, region.DeclarationOffset);
                        Assert.Equal(extra.Length == 0 ? declared : replacement,
                            text.Substring(region.DeclarationOffset, region.DeclarationLength));
                    }
                }
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void NativeFunctionHoverDoesNotUseAnIdenticallyNamedRegion()
        {
            const string text = "@%<panel>{{@%<:head>{{H}}<:upper>{{S}}%@@head()}}%@" +
                "@panel(){{@%<head:head>{{@(\"x\" + upper(\"a\"))}}%@}}";
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var hover = service.GetHover(Caller, text.LastIndexOf("upper", StringComparison.Ordinal));
            Assert.Contains("upper(", hover?.Markdown);
            Assert.DoesNotContain("region", hover.Markdown);
        }

        [Theory]
        [InlineData("@(st§yle)")]
        [InlineData("@(upper(st§yle) + \"!\")")]
        [InlineData("@if(true){{@(st§yle)}}")]
        [InlineData("@%<:title>{{@(st§yle)}}%@@title()")]
        public void LocalPropReadResolvesToTheEnclosingDefinition(string body)
        {
            var (text, offset) = CorpusFixture.At("@if(true){{@%<card(style: string = \"local\")>{{" + body +
                "}}%@@card(style: \"x\")}}@%<other(style: bool)>{{Y}}%@");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var hover = service.GetHover(Caller, offset);
            Assert.Contains("style: string", hover?.Markdown);
            Assert.Contains("<card>", hover.Markdown);
        }

        [Fact]
        public void LiveImportedComponentOwnsPropReadsInTheFill()
        {
            var (text, offset) = CorpusFixture.At("@<<{{panel.heddle}}@panel(){{@%<head:head>{{@(st§yle)}}%@}}");
            using var service = CorpusFixture.NewTypelessService();
            var caller = service.Analyze(Caller, text, 1);
            foreach (var type in new[] { "string", "bool" })
            {
                string library = Public.Replace("<panel>", "<panel(style: " + type + ")>");
                var hover = service.HoverSnapshot(caller, offset, _ => library);
                Assert.Contains("style: " + type, hover?.Markdown);
                Assert.Contains("<panel>", hover.Markdown);
            }
        }

        [Theory]
        [InlineData("@§")]
        [InlineData("@(§)")]
        [InlineData(Card + "@card(§)")]
        public void MemberPathsOnlyDoesNotOfferNativeExpressionsOrNamedArguments(string marked)
        {
            var (text, offset) = CorpusFixture.At(marked);
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions
            {
                ExpressionMode = Heddle.Data.ExpressionMode.MemberPathsOnly
            });
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, offset).Items;
            Assert.DoesNotContain(items, i => i.Kind is CompletionItemKind.Function or CompletionItemKind.Prop or CompletionItemKind.Keyword);
            if (marked == "@§")
                Assert.Contains(items, i => i.Label == "if" && i.Kind == CompletionItemKind.Extension);
        }

        [Theory]
        [InlineData("if")]
        [InlineData("upper")]
        public void CallableCompletionDoesNotOfferShadowedExtensionsOrFunctions(string name)
        {
            string panel = "@%<panel>{{@%<:head>{{H}}<:" + name + ">{{S}}%@@head()}}%@";
            var (text, offset) = CorpusFixture.At(panel + "@panel(){{@%<head:head>{{@§}}%@}}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var choice = Assert.Single(service.GetCompletions(Caller, offset).Items, item => item.Label == name);
            Assert.Equal(CompletionItemKind.Definition, choice.Kind);
            Assert.Equal(name, choice.InsertText);
            if (name == "upper")
            {
                service.Analyze(Caller, text.Insert(offset, "()"), 2);
                var function = Assert.Single(service.GetCompletions(Caller, offset + 1).Items, item => item.Label == name);
                Assert.Equal(CompletionItemKind.Function, function.Kind);
            }
        }

        [Theory]
        [InlineData("decorated")]
        [InlineData("list")]
        public void ChildWithADifferentNameFromItsRegionBaseHasAnOrdinarySignature(string name)
        {
            string text = "@%<panel>{{@%<:head>{{H}}<" + name + ":head>{{D}}%@@" + name + "()}}%@@panel()";
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var header = service.GetHover(Caller, text.IndexOf(name, StringComparison.Ordinal));
            var call = service.GetHover(Caller, text.LastIndexOf(name, StringComparison.Ordinal));
            Assert.Contains("<" + name + ">", header?.Markdown);
            Assert.Equal(call?.Markdown, header.Markdown);
            Assert.Contains("public region", service.GetHover(Caller, text.LastIndexOf("head", StringComparison.Ordinal))?.Markdown);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void NarrowedFillAndItsSiblingCallUseTheEffectiveTypeWhileTheBaseRemainsUntyped(bool imported)
        {
            const string component = "@%<panel>{{@%<:head>{{H}}<:foot>{{F}}%@@head()}}%@";
            string prefix = "@model(){{Corpus.Article}}" + (imported ? "@<<{{panel.heddle}}" : component);
            string text = prefix + "@panel(){{@%<head:head>{{@foot()}}<foot:foot>{{X@foot()}} :: Corpus.Article%@}}";
            using var service = CorpusFixture.NewTypedService();
            var caller = service.Analyze(Caller, text, 1);
            int next = prefix.Length;
            foreach (bool narrowed in new[] { true, true, false, false })
            {
                int name = text.IndexOf("foot", next, StringComparison.Ordinal);
                var hover = service.HoverSnapshot(caller, name, _ => component);
                Assert.Contains("public region of `<panel>`", hover?.Markdown);
                Assert.Equal(narrowed, hover.Markdown.Contains("Corpus.Article"));
                next = name + 4;
            }
        }

        [Fact]
        public void InnerRegionReplacementUpdatesThePublicSlotType()
        {
            const string panel = "@%<panel>{{@%<:head>{{H}}<head:head>{{R}} :: Corpus.Article%@@head()}}%@";
            var (text, offset) = CorpusFixture.At(panel + "@panel(){{@%<he§ad:head>{{X}}%@}}");
            using var service = CorpusFixture.NewTypedService();
            var analysis = service.Analyze(Caller, text, 1);
            var region = Assert.Single(analysis.Definitions.Single(d => d.Name == "panel").Regions);
            Assert.Equal("Corpus.Article", region.TypeName);
            Assert.Contains("Corpus.Article", service.GetHover(Caller, offset)?.Markdown);
            var item = Assert.Single(service.GetCompletions(Caller, offset).Items, i => i.Label == "head");
            Assert.Contains("Corpus.Article", item.Detail);
            Assert.DoesNotContain("Corpus.Article", service.GetHover(Caller, text.IndexOf(":head>", StringComparison.Ordinal) + 1)?.Markdown);
        }

        [Fact]
        public void IndependentHostsCanApplyBothRegionEditsFromThePublicResult()
        {
            var property = typeof(Heddle.LanguageServices.CompletionItem).GetProperty("RegionEdit");
            Assert.NotNull(property);
            Assert.True(property.GetMethod.IsPublic);
            Assert.True(property.PropertyType.IsVisible);
            const string panel = "@%<panel>{{@%<:head>{{H}}<:foot>{{F}}%@@head()}} :: object%@";
            var (text, offset) = CorpusFixture.At(panel + "@panel(){{@%<he§ad @*keep*@ : head>{{Y}}%@}}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var item = Assert.Single(service.GetCompletions(Caller, offset).Items, i => i.Label == "foot");
            var edit = Assert.IsType<RegionEdit>(property.GetValue(item));
            Assert.NotNull(edit.BaseStart);
            string changed = text.Remove(edit.BaseStart.Value, edit.BaseLength).Insert(edit.BaseStart.Value, item.Label);
            changed = changed.Remove(edit.Start, edit.Length).Insert(edit.Start, item.InsertText);
            Assert.Contains("<foot @*keep*@ : foot>", changed);
            Assert.Empty(service.Analyze(Caller, changed, 2).Diagnostics);
        }

        [Theory]
        [InlineData(" :: dynamic", ":: dynamic")]
        [InlineData("", "abstract")]
        public void LocalHoverAndCompletionDistinguishDynamicAndAbstractModels(string annotation, string expected)
        {
            var (text, offset) = CorpusFixture.At("@if(true){{@%<widget>{{X}}" + annotation + "%@@§widget()}}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            Assert.Contains(expected, service.GetHover(Caller, offset)?.Markdown);
            var prefix = text.Substring(0, offset) + "}}";
            service.Analyze(Caller, prefix, 2);
            var item = Assert.Single(service.GetCompletions(Caller, offset).Items, i => i.Label == "widget");
            Assert.Contains(expected, item.Detail);
        }

        [Theory]
        [InlineData("@§")]
        [InlineData("@if(true){{@§}}")]
        [InlineData("@head():§")]
        public void CallableNamesIncludeTheCurrentFillAndPublicSiblings(string marked)
        {
            const string panel = "@%<panel>{{@%<:head>{{H}}<:foot>{{F}}<secret>{{P}}%@@head()}}%@";
            var (text, offset) = CorpusFixture.At(panel + "@panel(){{@%<head:head>{{" + marked + "}}%@}}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var items = service.GetCompletions(Caller, offset).Items;
            Assert.Single(items, i => i.Label == "head");
            Assert.Single(items, i => i.Label == "foot");
            Assert.DoesNotContain(items, i => i.Label == "secret");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void InnerRegionReplacementRetainsItsOwnerAndVisibility(bool isPublic)
        {
            string text = "@%<panel>{{@%<" + (isPublic ? ":" : "") +
                "head>{{H}}<head:head>{{R}}%@@head()}}%@@panel()";
            using var service = CorpusFixture.NewTypelessService();
            var analysis = service.Analyze(Caller, text, 1);
            Assert.Single(analysis.Definitions.Single(d => d.Name == "panel").Regions);
            for (int name = text.IndexOf("head", StringComparison.Ordinal); name >= 0;
                 name = text.IndexOf("head", name + 1, StringComparison.Ordinal))
            {
                var hover = service.GetHover(Caller, name);
                Assert.NotNull(hover);
                Assert.Equal(name, hover.Offset);
                Assert.Contains((isPublic ? "public" : "private") + " region of `<panel>`", hover.Markdown);
            }
        }

        private const string Card = "@%<card(style: string = \"plain\")>{{X}}%@";
        private const string Raised = "@%<card(elevated: bool = false):card>{{Y}}%@";

        [Theory]
        [InlineData(Card + "@card(§)" + Raised, false)]
        [InlineData(Card + Raised + "@card(§)", true)]
        [InlineData("@if(true){{" + Card + "@card(§)}}", false)]
        [InlineData(Card + "@if(true){{" + Raised + "@card(§)}}", true)]
        [InlineData(Card + "@if(true){{" + Raised + "}}@card(§)", false)]
        [InlineData(Card + "@out(card(§))" + Raised, false)]
        [InlineData(Card + Raised + "@card(elevated: true, §)", false)]
        [InlineData(Card + Raised + "@card(§, elevated: true)", false)]
        [InlineData(Card + Raised + "@out(card(§, elevated: true))", false)]
        [InlineData(Card + Raised + "@out(card(§, elevated: true", false)]
        [InlineData(Card + Raised + "@if(true){{@card(§, elevated: true}}", false)]
        [InlineData(Card + Raised + "@card(§ @* ) *@, elevated: true)", false)]
        [InlineData(Card + Raised + "@card(elevated: true, @* ignored ( *@ §)", false)]
        [InlineData(Card + Raised + "@card(§\n)", true)]
        [InlineData(Card + "@card(@* ignored *@ §)" + Raised, false)]
        public void NamedArgumentsUseTheCallsOwnLayer(string marked, bool elevated)
        {
            var (text, offset) = CorpusFixture.At(marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var props = service.GetCompletions(Caller, offset).Items.Where(i => i.Kind == CompletionItemKind.Prop).ToList();
            Assert.Contains(props, p => p.Label == "style" && p.Detail.Contains("plain"));
            Assert.Equal(elevated, props.Any(p => p.Label == "elevated"));
        }

        [Theory]
        [InlineData(Card + "@§" + Raised, false)]
        [InlineData(Card + Raised + "@§", true)]
        [InlineData("@if(true){{" + Card + "@§}}", false)]
        public void CallableSignatureUsesTheVisibleLayer(string marked, bool elevated)
        {
            var (text, offset) = CorpusFixture.At(marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            var item = Assert.Single(service.GetCompletions(Caller, offset).Items, i => i.Label == "card");
            Assert.Contains("plain", item.Detail);
            Assert.Equal(elevated, item.Detail.Contains("elevated"));
        }

        [Fact]
        public void NamedArgumentCompletionUsesLiveImportedProps()
        {
            const string text = "@<<{{cards.heddle}}@card()";
            using var service = CorpusFixture.NewTypelessService();
            var caller = service.Analyze(Caller, text, 1);
            var result = service.CompleteSnapshot(caller, text.Length - 1, CancellationToken.None, _ => Card + Raised);
            Assert.Contains(result.Items, i => i.Label == "elevated");
            Assert.Contains(result.Items, i => i.Label == "style");
            Assert.Same(caller, service.GetAnalysis(Caller));
        }

        [Theory]
        [InlineData("")]
        [InlineData(Public + "@panel(){{@%<head:head>{{X}}%@}}")]
        public void OrdinaryHoverUsesTheLayerAtEachNameWithOrWithoutAnUnrelatedFill(string suffix)
        {
            const string original = "@%<card(style: string = \"plain\")>{{X}}%@";
            const string firstCall = "@card(style: \"a\")";
            const string replacement = "@%<card(style: string = \"new\"):card>{{@card()}}%@";
            string text = original + firstCall + replacement + "@card(style: \"b\")" + suffix;
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            int next = 0;
            foreach (var value in new[] { "plain", "plain", "new", "plain", "plain", "new" })
            {
                int name = text.IndexOf("card", next, StringComparison.Ordinal);
                var hover = service.GetHover(Caller, name + 1);
                Assert.NotNull(hover);
                Assert.Equal(name, hover.Offset);
                Assert.Equal(4, hover.Length);
                Assert.Contains($"style: string = \"{value}\"", hover.Markdown);
                next = name + 4;
            }
        }

        [Fact]
        public void OrdinaryHoverMatchesLocalDefinitionsAndTheirPropsWithoutFallingThrough()
        {
            const string text = "@if(true){{@card()@%<card(style: string = \"local\")>{{X}}%@@card(style: \"x\")}}" +
                "@%<other(style: bool)>{{Y}}%@";
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, text, 1);
            Assert.Null(service.GetHover(Caller, text.IndexOf("card", StringComparison.Ordinal)));
            Assert.Contains("local", service.GetHover(Caller, text.LastIndexOf("card", StringComparison.Ordinal))?.Markdown);
            var label = service.GetHover(Caller, text.IndexOf("style: \"x\"", StringComparison.Ordinal));
            Assert.Contains("style: string", label?.Markdown);
            Assert.Contains("<card>", label.Markdown);
        }

        [Theory]
        [InlineData(true, 0)]
        [InlineData(true, 1)]
        [InlineData(true, 2)]
        [InlineData(false, 0)]
        [InlineData(false, 1)]
        [InlineData(false, 2)]
        public void LiveImportCanSwitchAnOrdinaryOverrideAndARegionFill(bool ordinaryFirst, int occurrence)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string library = Path.Combine(root.FullName, "panel.heddle");
                string saved = ordinaryFirst ? Public + OrdinaryHead : Public;
                File.WriteAllText(library, saved);
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                var caller = service.Analyze(Caller, Page, 1);
                int first = Page.IndexOf("head", StringComparison.Ordinal);
                int start = occurrence == 0 ? first : occurrence == 1
                    ? Page.IndexOf("head", first + 1, StringComparison.Ordinal)
                    : Page.LastIndexOf("head", StringComparison.Ordinal);
                Check(ordinaryFirst, "old");
                service.Analyze(library, ordinaryFirst ? Public : Public + OrdinaryHead, 2);
                Check(!ordinaryFirst, "old");
                service.Analyze(library, Public + OrdinaryHead.Replace("old", "new"), 3);
                Check(true, "new");
                service.Analyze(library, Public, 4);
                Check(false, null);
                service.Analyze(library, "", 5);
                Assert.Null(service.GetHover(Caller, start + 1));
                service.Close(library);
                Check(ordinaryFirst, "old");
                Assert.Same(caller, service.GetAnalysis(Caller));

                void Check(bool ordinary, string value)
                {
                    var hover = service.GetHover(Caller, start + 1);
                    Assert.NotNull(hover);
                    Assert.Equal(start, hover.Offset);
                    Assert.Equal(4, hover.Length);
                    if (ordinary)
                    {
                        Assert.Contains($"head(label: string = \"{value}\")", hover.Markdown);
                        Assert.DoesNotContain("public region", hover.Markdown);
                    }
                    else
                    {
                        Assert.Contains("public region of `<panel>`", hover.Markdown);
                        Assert.DoesNotContain("label", hover.Markdown);
                    }
                    if (occurrence == 0)
                        return;
                    var target = service.GetDefinition(Caller, start + 1);
                    Assert.Equal(library, target?.SourcePath);
                    Assert.Equal(ordinary ? Public.Length + 2 : Public.IndexOf("<:head>", StringComparison.Ordinal),
                        target.Offset);
                }
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void UnchangedFillHoverFollowsTheLiveSiblingBinding(bool ordinaryFirst)
        {
            const string component = "@%<panel>{{@%<:head>{{H}}<:foot>{{F}}%@@head()}} :: object%@";
            const string shadow = "@%<foot(label: string = \"live\")>{{local}}%@";
            const string page = "@<<{{./panel.heddle}}@panel(){{@%<head:head>{{@foot()}}%@}}";
            int offset = page.IndexOf("foot", StringComparison.Ordinal) + 1;
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string library = Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, ordinaryFirst ? component + shadow : component);
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                var caller = service.Analyze(Caller, page, 1);
                Check(ordinaryFirst);
                service.Analyze(library, ordinaryFirst ? component : component + shadow, 2);
                Check(!ordinaryFirst);
                service.Analyze(library, component + shadow.Replace("live", "edited"), 3);
                Assert.Contains("edited", service.GetHover(Caller, offset)?.Markdown);
                service.Analyze(library, Public, 4);
                Assert.Null(service.GetDefinition(Caller, offset));
                Assert.Null(service.GetHover(Caller, offset));
                service.Close(library);
                Check(ordinaryFirst);
                Assert.Same(caller, service.GetAnalysis(Caller));

                void Check(bool ordinary)
                {
                    var target = service.GetDefinition(Caller, offset);
                    Assert.Equal(library, target?.SourcePath);
                    var hover = service.GetHover(Caller, offset);
                    Assert.NotNull(hover);
                    Assert.Equal(offset - 1, hover.Offset);
                    Assert.Equal(4, hover.Length);
                    if (ordinary)
                    {
                        Assert.Equal(component.Length + 2, target.Offset);
                        Assert.Contains("foot(label: string = \"live\")", hover.Markdown);
                        Assert.DoesNotContain("public region", hover.Markdown);
                    }
                    else
                    {
                        Assert.Equal(component.IndexOf("<:foot>", StringComparison.Ordinal), target.Offset);
                        Assert.Contains("public region of `<panel>`", hover.Markdown);
                        Assert.DoesNotContain("label", hover.Markdown);
                    }
                }
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void OrdinaryOverrideHoverDistinguishesTheReplacementAndTheInheritedBase(bool imported)
        {
            string prefix = imported ? "@<<{{panel.heddle}}" : Public + OrdinaryHead;
            string page = prefix + " @panel(){{@head()@%<head(label: string = \"replacement\"):head>{{@head()}}%@@head()}}@head()";
            using var service = CorpusFixture.NewTypelessService();
            var caller = service.Analyze(Caller, page, 1);
            int before = page.IndexOf("head", prefix.Length, StringComparison.Ordinal);
            int first = page.IndexOf("head", before + 1, StringComparison.Ordinal);
            int second = page.IndexOf("head", first + 1, StringComparison.Ordinal);
            int body = page.IndexOf("head", second + 1, StringComparison.Ordinal);
            int after = page.IndexOf("head", body + 1, StringComparison.Ordinal);
            int outside = page.LastIndexOf("head", StringComparison.Ordinal);
            string Hover(int offset) => imported
                ? service.HoverSnapshot(caller, offset, _ => Public + OrdinaryHead)?.Markdown
                : service.GetHover(Caller, offset)?.Markdown;
            Assert.Contains("old", Hover(before));
            Assert.Contains("replacement", Hover(first));
            Assert.Contains("old", Hover(second));
            Assert.Contains("old", Hover(body));
            Assert.Contains("replacement", Hover(after));
            Assert.Contains("old", Hover(outside));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ComponentRegionDeclarationAndCallUseTheirOwnLayer(bool publicFirst)
        {
            string first = publicFirst ? Public : Private;
            string second = (publicFirst ? Private : Public).Replace("<panel>", "<panel:panel>");
            const string other = "@%<other>{{@%<head>{{other}}%@}}%@";
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Caller, other + first + second, 1);
            Check(first, other.Length, publicFirst);
            Check(second, other.Length + first.Length, !publicFirst);

            void Check(string body, int start, bool isPublic)
            {
                foreach (int name in new[] { body.IndexOf("head", StringComparison.Ordinal), body.LastIndexOf("head", StringComparison.Ordinal) })
                {
                    var hover = service.GetHover(Caller, start + name + 1);
                    Assert.NotNull(hover);
                    Assert.Equal(start + name, hover.Offset);
                    Assert.Contains(isPublic ? "public region" : "private region", hover.Markdown);
                    Assert.Contains("<panel>", hover.Markdown);
                }
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void UnchangedCallerUsesOpenAndClosedImports(bool publicFirst)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string library = Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, publicFirst ? Public : Private);
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                var caller = service.Analyze(Caller, Page, 1);
                Check(publicFirst);
                service.Analyze(library, publicFirst ? Private : Public, 1);
                Check(!publicFirst);
                service.Close(library);
                Check(publicFirst);
                Assert.Null(service.GetAnalysis(library));
                File.WriteAllText(library, publicFirst ? Private : Public);
                Check(!publicFirst);
                Assert.Same(caller, service.GetAnalysis(Caller));

                void Check(bool visible)
                {
                    int offset = Page.IndexOf("head", StringComparison.Ordinal);
                    Assert.Equal(visible, CorpusFixture.Labels(service.GetCompletions(Caller, offset)).Contains("head"));
                    var hover = service.GetHover(Caller, offset + 1);
                    Assert.Contains(visible ? "public region" : "private region", hover?.Markdown);
                    Assert.Equal(visible, service.GetDefinition(Caller, Page.LastIndexOf("head", StringComparison.Ordinal)) != null);
                }
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void RepairedFillUsesUnsavedTransitiveImport()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string library = Path.Combine(root.FullName, "panel.heddle");
                File.WriteAllText(library, Private);
                File.WriteAllText(Path.Combine(root.FullName, "outer.heddle"), "@<<{{./panel.heddle}}");
                const string text = "@<<{{outer.heddle}} @panel(){{@%<he";
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Caller, text, 1);
                service.Analyze(library, Public, 1);
                Assert.Contains("head", CorpusFixture.Labels(service.GetCompletions(Caller, text.Length)));
                service.Analyze(library, Private, 2);
                Assert.DoesNotContain("head", CorpusFixture.Labels(service.GetCompletions(Caller, text.Length)));
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void ReferenceRequestsDoNotRunImportedExtensions()
        {
            using var workspace = new SynthesizedWorkspace();
            const string key = "Heddle.Tests.RegionVisibility";
            var assembly = workspace.Emit("RegionVisibilityProbe",
                "[assembly: Heddle.Attributes.ExportExtensions(typeof(Refresh.Change))] namespace Refresh { " +
                "[Heddle.Attributes.ExtensionName(\"regionprobe\")] public class Change : Heddle.Core.AbstractExtension { " +
                "public Change() { (System.AppContext.GetData(\"" + key + "\") as System.Action)?.Invoke(); } " +
                "public override object ProcessData(in Heddle.Data.Scope scope) => null; " +
                "public override void RenderData(in Heddle.Data.Scope scope) { } } }", SynthesizedWorkspace.RealEngine);
            var root = Path.GetDirectoryName(assembly);
            string library = Path.Combine(root, "panel.heddle");
            string content = "@regionprobe()" + Public;
            File.WriteAllText(library, content);
            using var service = new HeddleLanguageService(new HeddleLanguageServiceOptions
                { RootPath = root, AssemblyPaths = new[] { assembly } });
            int calls = 0;
            try
            {
                AppContext.SetData(key, (Action)(() => calls++));
                var original = service.Analyze(Caller, Page, 1);
                Assert.True(calls > 0);
                File.WriteAllText(library, content + OrdinaryHead);
                var shadowed = service.Analyze("shadowed", Page, 1);
                File.WriteAllText(library, content);
                const string incomplete = "@<<{{panel.heddle}} @panel(){{@%<";
                service.Analyze("incomplete", incomplete, 1);
                var siblingText = Page.Replace("@head()", "@foot()");
                var siblingCall = service.Analyze("sibling", siblingText, 1);
                int siblingOffset = siblingText.IndexOf("foot", StringComparison.Ordinal);
                string withSibling = content.Replace("<:head>{{H}}", "<:head>{{H}}<:foot>{{F}}");
                var memberText = Page.Replace("@head()", "@(Length)");
                var memberCall = service.Analyze("member", memberText, 1);
                int memberOffset = memberText.IndexOf("Length", StringComparison.Ordinal);
                var nested = "@%<panel>{{@%<:head :: string>{{H}}%@@regionprobe(this){{@head(this)}}}} :: string%@";
                var nestedText = "@model(){{string}}@<<{{panel.heddle}}@panel(){{@%<head:head>{{@(Length)}}%@}}";
                File.WriteAllText(library, nested);
                var nestedAnalysis = service.Analyze("nested", nestedText, 1);
                int lengthOffset = nestedText.IndexOf("Length", StringComparison.Ordinal);
                Assert.NotEmpty(nestedAnalysis.Scopes.GetModelTypesAt(lengthOffset));
                calls = 0;
                Assert.Contains("Length", service.HoverSnapshot(nestedAnalysis, lengthOffset, _ => nested)?.Markdown);
                Assert.Contains(service.CompleteSnapshot(nestedAnalysis, lengthOffset, CancellationToken.None, _ => nested).Items,
                    i => i.Label == "Length");
                string changedBody = nested.Replace("{{H}}", "{{changed}}");
                Assert.Contains("Length", service.HoverSnapshot(nestedAnalysis, lengthOffset, _ => changedBody)?.Markdown);
                Assert.Contains(service.CompleteSnapshot(nestedAnalysis, lengthOffset, CancellationToken.None, _ => changedBody).Items,
                    i => i.Label == "Length");
                File.WriteAllText(library, content);
                string latest = content.Replace("<:head>", "<:head :: string>");
                service.HoverSnapshot(memberCall, memberOffset, _ => latest);
                service.CompleteSnapshot(memberCall, memberOffset, CancellationToken.None, _ => latest);
                int offset = Page.IndexOf("head", StringComparison.Ordinal);
                Assert.NotNull(service.GetHover(Caller, offset));
                Assert.Contains("head", CorpusFixture.Labels(service.GetCompletions(Caller, offset)));
                Assert.Contains("head", CorpusFixture.Labels(service.GetCompletions("incomplete", incomplete.Length)));
                Assert.NotNull(service.GetDefinition(Caller, Page.LastIndexOf("head", StringComparison.Ordinal)));
                var publicHover = service.HoverSnapshot(siblingCall, siblingOffset, _ => withSibling);
                Assert.Contains("public region", publicHover?.Markdown);
                var ordinaryHover = service.HoverSnapshot(siblingCall, siblingOffset, _ =>
                    withSibling + "@%<base(label: string = \"base\")>{{base}} <foot:base>{{local}}%@");
                Assert.Contains("foot(label: string = \"base\")", ordinaryHover?.Markdown);
                foreach (int name in new[] { offset, offset + 5, Page.LastIndexOf("head", StringComparison.Ordinal) })
                {
                    Assert.Contains("label", service.HoverSnapshot(original, name, _ => content + OrdinaryHead)?.Markdown);
                    Assert.Contains("public region", service.HoverSnapshot(shadowed, name, _ => content)?.Markdown);
                }
                Assert.Equal(0, calls);
            }
            finally
            {
                AppContext.SetData(key, null);
            }
        }

        [Fact]
        public void ServerReadsEditedBufferBeforeItsDebouncedDiagnostics()
        {
            var root = Directory.CreateTempSubdirectory();
            var server = new LspServer();
            string library = Path.Combine(root.FullName, "panel.heddle");
            string uri = LspServer.PathToUri(library);
            var caller = new TextDocumentIdentifier(LspServer.PathToUri(Path.Combine(root.FullName, Caller)));
            try
            {
                File.WriteAllText(library, Public);
                server.Initialize(new InitializeParams { RootUri = LspServer.PathToUri(root.FullName) });
                server.DidOpen(new DidOpenTextDocumentParams(new TextDocumentItem(uri, "heddle", 1, Public)));
                server.DidOpen(new DidOpenTextDocumentParams(new TextDocumentItem(caller.Uri, "heddle", 1, Page)));
                server.DidChange(new DidChangeTextDocumentParams(new VersionedTextDocumentIdentifier(uri, 2),
                    new[] { new TextDocumentContentChangeEvent { Text = Private } }));
                var position = new Position(0, Page.IndexOf("head", StringComparison.Ordinal));
                var hover = server.Hover(new HoverParams(caller, position));
                Assert.Contains("private region", hover?.Contents.Value);
                var items = server.Completion(new CompletionParams { TextDocument = caller, Position = position },
                    CancellationToken.None);
                Assert.DoesNotContain(items, item => item.Label == "head");
            }
            finally
            {
                server.DidClose(new DidCloseTextDocumentParams(new TextDocumentIdentifier(uri)));
                server.Shutdown();
                root.Delete(recursive: true);
            }
        }
    }
}
