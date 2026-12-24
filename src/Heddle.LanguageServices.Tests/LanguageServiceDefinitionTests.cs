using System;
using System.IO;
using Heddle.LanguageServices;
using Xunit;

namespace Heddle.LanguageServices.Tests
{
    /// <summary>Go-to-definition: definition calls resolve to the header span; import sites resolve to the file.</summary>
    public class LanguageServiceDefinitionTests
    {
        private const string Path = "doc.heddle";
        private static string CorpusDir => System.IO.Path.Combine(AppContext.BaseDirectory, "Corpus");
        private const string Card = "@%<card(style: string = \"plain\", compact: bool = false)>{{X}} :: object%@\n";
        private const string LocalCard = "@%<card(style: string = \"local\")>{{X}} :: object%@";
        private const string Colors = "@%<blue(style: string = \"b\")>{{B}} <red(style: string = \"r\")>{{R}} ";

        [Theory]
        [InlineData("@%<card>{{Y}}%@ @ca§rd()", "<card>")]
        [InlineData(LocalCard + " @ca§rd(style: \"x\")", "<card(")]
        [InlineData(LocalCard + " @card(st§yle: \"x\")", "style: string")]
        [InlineData(LocalCard + " @%<fancy:ca§rd>{{Y}}%@", "<card(")]
        [InlineData(LocalCard + " @%<fancy:card>{{Y}}%@ @fancy(st§yle: \"x\")", "style: string")]
        [InlineData("@%<card(style: string = \"local\")>{{}}%@ @card(st§yle: \"x\")", "style: string")]
        [InlineData("@%<inner>{{" + LocalCard + " @card(st§yle: \"x\")}}%@", "style: string")]
        public void LaterImportsPreserveLocalDeclarationsInAnIsolatedOverride(string marked, string expected)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "lib.heddle");
                File.WriteAllText(library, "");
                var (text, offset) = CorpusFixture.At("@%<wrapper>{{X}} <wrapper:wrapper>{{" + marked + "}}%@");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                var version = 0;
                foreach (var suffix in new[] { "", " @<<{{lib.heddle}}", " @<<{{lib.heddle}} @<<{{lib.heddle}}" })
                {
                    service.Analyze(Path, text + suffix, ++version);
                    var target = service.GetDefinition(Path, offset);
                    Assert.Equal(Path, target?.SourcePath);
                    Assert.Equal(text.IndexOf(expected, StringComparison.Ordinal), target.Offset);
                    Assert.StartsWith(expected, text.Substring(target.Offset, target.Length));
                }
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("():ca§rd()", "<card:card>")]
        [InlineData("():out(ca§rd())", "<card:card>")]
        [InlineData("():card(st§yle: \"x\")", "style: string")]
        public void DefaultOutputTracksOverridesInLaterImports(string marked, string declaration)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "lib.heddle");
                File.WriteAllText(library, "");
                var (text, offset) = CorpusFixture.At("@%<card>{{C}} <page> -> " + marked +
                    " {{@out()}}%@ @<<{{lib.heddle}}");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                var before = service.GetDefinition(Path, offset);
                Assert.Equal(declaration == "style: string" ? null : Path, before?.SourcePath);
                string edited = declaration == "style: string"
                    ? "@%<card(style: string = \"new\"):card>{{New}}%@"
                    : "@%<card:card>{{New}}%@";
                service.Analyze(library, edited, 2);
                var target = service.GetDefinition(Path, offset);
                Assert.Equal(library, target?.SourcePath);
                Assert.Equal(edited.IndexOf(declaration, StringComparison.Ordinal), target.Offset);
                service.Close(library);
                Assert.Equal(before?.SourcePath, service.GetDefinition(Path, offset)?.SourcePath);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("@%<fancy:card>{{Y}}%@", "@fancy(style: \"x\")")]
        [InlineData("@%<fancy:card>{{}}%@", "@fancy(style: \"x\")")]
        [InlineData("@%<card:card>{{}}%@", "@card(style: \"x\")")]
        public void ImportedChildKeepsCallerOwnedBase(string imported, string call)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "lib.heddle");
                File.WriteAllText(library, imported);
                var text = Card + "@<<{{lib.heddle}} @card() " + call;
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                var analysis = service.Analyze(Path, text, 1);
                bool overridden = imported.Contains("<card:card", StringComparison.Ordinal);
                var card = service.GetDefinition(Path, text.IndexOf("@card()", StringComparison.Ordinal) + 2);
                Assert.Equal(overridden ? library : Path, card?.SourcePath);
                Assert.Equal(overridden ? library : Path, Assert.Single(analysis.Definitions, d => d.Name == "card").SourcePath);
                var prop = service.GetDefinition(Path, text.LastIndexOf("style", StringComparison.Ordinal));
                Assert.Equal(Path, prop?.SourcePath);
                Assert.Equal(Card.IndexOf("style", StringComparison.Ordinal), prop?.Offset);
                Assert.Equal(library, service.GetDefinition(Path, text.LastIndexOf('@') + 2)?.SourcePath);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("cards.heddle", "./cards.heddle", "@card(st§yle: \"x\")")]
        [InlineData("./cards.heddle", "cards.heddle", "@card(st§yle: \"x\")")]
        [InlineData("cards.heddle", "cards.heddle", "@if(true){{@%<fancy:card>{{Y}}%@ @fancy(st§yle: \"x\")}}")]
        public void UnchangedCallerFollowsLiveBaseAndPropChanges(string openPath, string import, string marked)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, openPath);
                const string saved = Colors + "<card:blue>{{C}}%@";
                File.WriteAllText(library, saved);
                var (text, offset) = CorpusFixture.At("@<<{{" + import + "}}\n" + marked);
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                Assert.Equal(saved.IndexOf("style", StringComparison.Ordinal), service.GetDefinition(Path, offset)?.Offset);
                const string edited = "\r\n" + Colors + "<card:red>{{C}}%@";
                service.Analyze(library, edited, 2);
                var moved = service.GetDefinition(Path, offset);
                Assert.Equal(edited.LastIndexOf("style", StringComparison.Ordinal), moved?.Offset);
                Assert.Equal(1, moved.Lines.OffsetToPosition(moved.Offset).Line);
                service.Analyze(library, Colors + "<card>{{C}}%@", 3);
                Assert.Null(service.GetDefinition(Path, offset));
                service.Analyze(library, "@%<broken", 4);
                Assert.Null(service.GetDefinition(Path, offset));
                service.Close(library);
                Assert.Equal(saved.IndexOf("style", StringComparison.Ordinal), service.GetDefinition(Path, offset)?.Offset);
                Assert.Null(service.GetAnalysis(library));
                File.Delete(library);
                Assert.Null(service.GetDefinition(Path, offset));
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void PreviouslyUnknownPropCanBeInheritedAcrossNestedImports()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "cards.heddle");
                var bases = System.IO.Path.Combine(root.FullName, "base.heddle");
                File.WriteAllText(library, "@<<{{base.heddle}} @%<card>{{C}}%@");
                File.WriteAllText(bases, Colors + "%@");
                var (text, offset) = CorpusFixture.At("@<<{{cards.heddle}} @card(st§yle: \"x\")");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                Assert.Null(service.GetDefinition(Path, offset));
                service.Analyze(library, "@<<{{base.heddle}} @%<card:red>{{C}}%@", 2);
                const string edited = "\n\n" + Colors + "%@";
                service.Analyze(bases, edited, 2);
                var prop = service.GetDefinition(Path, offset);
                Assert.Equal(bases, prop?.SourcePath);
                Assert.Equal(edited.LastIndexOf("style", StringComparison.Ordinal), prop?.Offset);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("plain ca§rd text")]
        [InlineData("@* @ca§rd() *@")]
        [InlineData("@{ @ca§rd() }@")]
        [InlineData("@* @<<{{lay§out.heddle}} *@")]
        [InlineData("@<<@* no§te *@{{layout.heddle}}")]
        [InlineData("@{ @partial(){{lay§out.heddle}} }@")]
        public void OnlyParsedReferencesNavigate(string marked)
        {
            var (text, offset) = CorpusFixture.At(Card + marked);
            using var service = CorpusFixture.NewTypelessService(CorpusDir);
            service.Analyze(Path, text, 1);
            Assert.Null(service.GetDefinition(Path, offset));
        }

        [Theory]
        [InlineData("@part§ial(){{a@@b.heddle}}")]
        [InlineData("@partial(){{a@@§b.heddle}}")]
        [InlineData("@partial(){{@{a@§b.heddle}@}}")]
        public void PartialFileLinkUsesRenderedLiteral(string marked)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var file = System.IO.Path.Combine(root.FullName, "a@b.heddle");
                File.WriteAllText(file, "body");
                var (text, offset) = CorpusFixture.At(marked);
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                var snapshot = service.Analyze(Path, text, 1);
                Assert.Empty(snapshot.Diagnostics);
                Assert.Equal(file, service.GetDefinition(Path, offset)?.SourcePath);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("cafe\u0301card")]
        [InlineData("cafe\u203fcard")]
        [InlineData("cafe\u200dcard")]
        public void EveryPositionInAParsedIdentifierResolvesTheSameTarget(string name)
        {
            var text = "@%<" + name + ">{{Y}}%@ @" + name + "()";
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            var first = text.LastIndexOf(name, StringComparison.Ordinal);
            for (var i = 0; i < name.Length; ++i)
                Assert.Equal(2, service.GetDefinition(Path, first + i)?.Offset);
        }

        [Theory]
        [InlineData("@<<{{./em§pty.heddle}}")]
        [InlineData("@<<@* note *@{{em§pty.heddle}}")]
        [InlineData("@if(true){{@if(true){{@partial(){{ em§pty.heddle }}}}}}")]
        [InlineData("@%<wrapper>{{@partial(){{em§pty.heddle}}}}%@")]
        public void ParsedFileLinksTrackEmptyAndDeletedTargets(string marked)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var file = System.IO.Path.Combine(root.FullName, "empty.heddle");
                File.WriteAllText(file, "");
                var (text, offset) = CorpusFixture.At(marked);
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                var link = service.GetDefinition(Path, offset);
                Assert.Equal(file, link?.SourcePath);
                Assert.Equal(0, link.Length);
                File.Delete(file);
                Assert.Null(service.GetDefinition(Path, offset));
                service.Analyze(file, "", 2);
                Assert.Equal(file, service.GetDefinition(Path, offset)?.SourcePath);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("@partial(ca§rd()){{layout.heddle}}", "<card")]
        [InlineData("@partial(ca§rd()){{missing.heddle}}", "<card")]
        [InlineData("@partial(card(st§yle: \"x\")){{layout.heddle}}", "style")]
        [InlineData("@partial():ca§rd(){{layout.heddle}}", "<card")]
        [InlineData("@partial():card(st§yle: \"x\"){{layout.heddle}}", "style")]
        [InlineData("@partial(){{@ca§rd()}}", "<card")]
        public void PartialDoesNotMaskOtherReferences(string marked, string declaration)
        {
            var (text, offset) = CorpusFixture.At(Card + marked);
            using var service = CorpusFixture.NewTypelessService(CorpusDir);
            service.Analyze(Path, text, 1);
            var target = service.GetDefinition(Path, offset);
            Assert.Equal(Path, target?.SourcePath);
            Assert.Equal(Card.IndexOf(declaration, StringComparison.Ordinal), target?.Offset);
        }

        [Theory]
        [InlineData("@partial():card(){{lay§out.heddle}}", true)]
        [InlineData("@par§tial():card(){{layout.heddle}}", true)]
        [InlineData("@if(true){{@partial(card()){{ lay§out.heddle }}}}", true)]
        [InlineData("@partial(na§me){{layout.heddle}}", false)]
        [InlineData("@partial(\"la§yout.heddle\"){{layout.heddle}}", false)]
        [InlineData("@partial(@* no§te *@){{layout.heddle}}", false)]
        [InlineData("@partial(){{lay@* no§te *@out.heddle}}", false)]
        [InlineData("@card():partial(){{lay§out.heddle}}", false)]
        public void OnlyThePartialOwnerAndItsLiteralPathLinkToAFile(string marked, bool isFile)
        {
            var (text, offset) = CorpusFixture.At(Card + marked);
            using var service = CorpusFixture.NewTypelessService(CorpusDir);
            service.Analyze(Path, text, 1);
            var target = service.GetDefinition(Path, offset);
            if (isFile)
                Assert.Equal(System.IO.Path.Combine(CorpusDir, "layout.heddle"), target?.SourcePath);
            else
                Assert.Null(target);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void LiveImportsCanShadowAndRestorePartial(bool initiallyShadowed)
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "lib.heddle");
                var sidebar = System.IO.Path.Combine(root.FullName, "sidebar.heddle");
                const string shadow = "\n@%<partial>{{X}}%@";
                const string caller = "@<<{{lib.heddle}} @partial(){{sidebar.heddle}}";
                File.WriteAllText(library, initiallyShadowed ? shadow : "");
                File.WriteAllText(sidebar, "sidebar");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, caller, 1);
                Check(initiallyShadowed);
                service.Analyze(library, initiallyShadowed ? "" : shadow, 2);
                Check(!initiallyShadowed);
                service.Close(library);
                Check(initiallyShadowed);

                void Check(bool shadowed)
                {
                    var owner = service.GetDefinition(Path, caller.IndexOf("partial", StringComparison.Ordinal));
                    var body = service.GetDefinition(Path, caller.IndexOf("sidebar", StringComparison.Ordinal));
                    Assert.Equal(shadowed ? library : sidebar, owner?.SourcePath);
                    Assert.Equal(shadowed ? shadow.IndexOf("<partial", StringComparison.Ordinal) : 0, owner?.Offset);
                    if (shadowed)
                        Assert.Null(body);
                    else
                        Assert.Equal(sidebar, body?.SourcePath);
                }
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void LocalHeaderAndNonReferencesDoNotReadImports()
        {
            var text = "@<<{{layout.heddle}} " + LocalCard + " plain card";
            using var service = CorpusFixture.NewTypelessService(CorpusDir);
            var analysis = service.Analyze(Path, text, 1);
            int lookups = 0;
            DocumentAnalysis Read(string path) { lookups++; return null; }
            var call = service.GetDefinition(analysis, text.IndexOf("<card", StringComparison.Ordinal) + 2, Read);
            Assert.Equal(text.IndexOf("<card", StringComparison.Ordinal), call?.Offset);
            Assert.Null(service.GetDefinition(analysis, text.LastIndexOf("card", StringComparison.Ordinal), Read));
            Assert.Equal(0, lookups);
        }

        [Fact]
        public void BaseReferenceTracksAnEditedImportedDeclaration()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var file = System.IO.Path.Combine(root.FullName, "cards.heddle");
                File.WriteAllText(file, Card);
                var (text, offset) = CorpusFixture.At("@<<{{cards.heddle}} @%<fancy:ca§rd>{{Y}}%@");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                var opened = OperatingSystem.IsWindows() ? file.ToUpperInvariant() : file;
                var edited = "\n\n\n" + Card;
                service.Analyze(opened, edited, 2);
                var target = service.GetDefinition(Path, offset);
                Assert.Equal(edited.IndexOf("<card", StringComparison.Ordinal), target?.Offset);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("@if(true){{" + LocalCard + " @card(§style: \"x\")}}")]
        [InlineData("@if(true){{" + LocalCard + " @card(st§yle: \"x\")}}" + Card)]
        [InlineData("@if(true){{" + LocalCard + " @ca§rd()}}" + Card, true)]
        [InlineData("@if(true){{" + LocalCard + " @card():card(st§yle: \"x\")}}" + Card)]
        [InlineData("@%<wrapper>{{" + LocalCard + " @card(st§yle: \"x\")}}%@" + Card)]
        [InlineData(Card + "@if(true){{@%<card(style: string = \"local\"):card>{{Y}}%@ @card(st§yle: \"x\")}}")]
        [InlineData("@if(true){{" + LocalCard + " @if(true){{@out(card(st§yle: \"x\"))}}}}")]
        [InlineData("@if(true){{" + LocalCard + " @%<fancy:card>{{Y}}%@ @fancy(st§yle: \"x\")}}")]
        [InlineData("@if(true){{" + Card + " @card()}}@if(true){{" + LocalCard + " @card(st§yle: \"x\")}}")]
        [InlineData("@* prefix *@\r\n@if(true){{@* skipped *@\r\n  " + LocalCard + " @card(\r\n st§yle: \"x\")}}")]
        [InlineData("@if(true){{@%<card(style: string = \"local\")>{{}}%@ @card(st§yle: \"x\")}}")]
        public void CallTargetsItsLexicallyVisibleLocalDeclaration(string marked, bool header = false)
        {
            var (text, offset) = CorpusFixture.At(marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            var target = service.GetDefinition(Path, offset);
            Assert.NotNull(target);
            Assert.Equal(Path, target.SourcePath);
            const string prop = "style: string = \"local\"";
            Assert.Equal(text.IndexOf(header ? "<card(" + prop : prop, StringComparison.Ordinal), target.Offset);
            Assert.Equal(header ? LocalCard[2..^2] : prop, text.Substring(target.Offset, target.Length));
        }

        [Theory]
        [InlineData("@if(true){{@ca§rd()}}" + Card)]
        [InlineData("@if(true){{@card(st§yle: \"x\")}}" + Card)]
        [InlineData("@if(true){{" + LocalCard + " @card(com§pact: true)}}" + Card)]
        [InlineData("@if(true){{" + LocalCard + "}}@ca§rd()")]
        public void UnresolvedBodyReferencesDoNotFallThroughToOtherDeclarations(string marked)
        {
            var (text, offset) = CorpusFixture.At(marked);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Null(service.GetDefinition(Path, offset));
        }

        [Fact]
        public void CallsOnEitherSideOfAnOverrideTargetTheirOwnLayer()
        {
            const string original = "@card(style: \"a\")";
            const string replacement = "@%<card(style: string = \"new\"):card>{{Y}}%@";
            const string text = Card + original + replacement + "@card(style: \"b\")";
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Equal(Card.IndexOf("style", StringComparison.Ordinal),
                service.GetDefinition(Path, Card.Length + original.IndexOf("style", StringComparison.Ordinal))?.Offset);
            Assert.Equal(text.IndexOf("style: string = \"new\"", StringComparison.Ordinal),
                service.GetDefinition(Path, text.LastIndexOf("style", StringComparison.Ordinal))?.Offset);
        }

        [Fact]
        public void LocalDerivedCallTracksEditedImportedBaseProp()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var library = System.IO.Path.Combine(root.FullName, "cards.heddle");
                File.WriteAllText(library, Card);
                var (text, offset) = CorpusFixture.At("@<<{{cards.heddle}}\n@if(true){{" +
                    "@%<fancy:card>{{Y}}%@ @fancy(st§yle: \"x\")}}");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                var edited = "\r\n\r\n" + Card;
                service.Analyze(library, edited, 2);
                var target = service.GetDefinition(Path, offset);
                Assert.NotNull(target);
                Assert.Equal(library, target.SourcePath);
                Assert.Equal(edited.IndexOf("style", StringComparison.Ordinal), target.Offset);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("@card(\n  st§yle: \"x\")")]
        [InlineData("@card(this,\r\n  compact: false,\r\n  §style\n  : \"x\")")]
        [InlineData("@card(compact: true, style§: \"(,\")")]
        [InlineData("@%<wrapper>{{@card(\n  st§yle: \"x\")}}%@")]
        [InlineData("@card():card(\n  st§yle: \"x\")")]
        [InlineData("@out(card(st§yle: \"x\"))")]
        [InlineData("@if(true){{@card(§style: \"x\")}}")]
        [InlineData("@if(true) {{\r\n  @if(true){{ @card(\n    st§yle : \"x\") }}\r\n}}")]
        [InlineData("@if(true){{@* comment *@\r\n@\\\r\n  @card(@* label *@ style§: \"x\")}}")]
        [InlineData("@if(true){{@card():card(\n  st§yle: \"x\")}}")]
        [InlineData("@if(true){{@out(card(st§yle: \"x\"))}}")]
        [InlineData("@if(true){{@%<inline>{{@card(st§yle: \"x\")}}%@}}")]
        [InlineData("@%<wrapper>{{@if(true){{@card(st§yle: \"x\")}}}}%@")]
        [InlineData("@%<wrapper>{{X}} <wrapper:wrapper>{{@card(st§yle: \"x\")}}%@")]
        public void NamedArgumentTargetsTheDeclaredProp(string markedCall)
        {
            var (text, offset) = CorpusFixture.At(Card + markedCall);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            var target = service.GetDefinition(Path, offset);
            Assert.NotNull(target);
            Assert.Equal(Card.IndexOf("style", StringComparison.Ordinal), target.Offset);
            Assert.Equal("style: string = \"plain\"", text.Substring(target.Offset, target.Length));
        }

        [Fact]
        public void BodyReferenceAndDeclarationUseOffsetsInTheOriginalDocument()
        {
            const string preamble = "@* skipped 👋 *@\r\n@\\\r\n    ";
            var (text, offset) = CorpusFixture.At(preamble + Card +
                "  @if(true) {{\r\n    @* skipped *@\r\n    @card (\r\n      st§yle: \"x\")\r\n  }}");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            var target = service.GetDefinition(Path, offset);
            Assert.NotNull(target);
            Assert.Equal(text.IndexOf("style", StringComparison.Ordinal), target.Offset);
            Assert.Equal("style: string = \"plain\"", text.Substring(target.Offset, target.Length));
        }

        [Theory]
        [InlineData("@card(Ti§tle)")]
        [InlineData("@card(Ti§tle, compact: true)")]
        [InlineData("@card(Title: Ti§tle)")]
        [InlineData("@card(true ? Ti§tle : \"x\")")]
        public void ModelExpressionsDoNotTargetAnIdenticallyNamedProp(string markedCall)
        {
            var (text, offset) = CorpusFixture.At(Card.Replace("style", "Title") +
                "@model(){{Corpus.Blog}}\n" + markedCall);
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Path, text, 1);
            Assert.Null(service.GetDefinition(Path, offset));
        }

        [Theory]
        [InlineData("@card(st§yle)")]
        [InlineData("@if(true){{@card(st§yle)}}")]
        [InlineData("@if(true){{@card(style: st§yle)}}")]
        [InlineData("@if(true){{@card(style: \"st§yle\")}}")]
        [InlineData("@if(true){{@card(@* st§yle *@ style: \"x\")}}")]
        public void AnArgumentValueIsNotACallEvenWhenItsNameIsAlsoADefinition(string markedCall)
        {
            var (text, offset) = CorpusFixture.At(Card + "@%<style>{{Y}}%@\n" + markedCall);
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Null(service.GetDefinition(Path, offset));
        }

        [Fact]
        public void ANestedCallStillTargetsItsHeader()
        {
            var (text, offset) = CorpusFixture.At(Card + "@out(ca§rd(style: \"x\"))");
            using var service = CorpusFixture.NewTypelessService();
            service.Analyze(Path, text, 1);
            Assert.Equal(Card.IndexOf("<card", StringComparison.Ordinal), service.GetDefinition(Path, offset)?.Offset);
        }

        [Fact]
        public void ImportedCallsCannotClaimTheCallersArgumentOffsets()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                const string import = "@<<{{cards.heddle}}\n";
                // The imported named argument starts exactly where the local positional argument starts.
                File.WriteAllText(System.IO.Path.Combine(root.FullName, "cards.heddle"),
                    Card + new string(' ', import.Length) + "@card(style: \"x\")");
                var (text, offset) = CorpusFixture.At(import + new string(' ', Card.Length) + "@card(st§yle)");
                using var service = CorpusFixture.NewTypelessService(root.FullName);
                service.Analyze(Path, text, 1);
                Assert.NotNull(service.GetDefinition(Path, text.LastIndexOf("@card", StringComparison.Ordinal) + 2));
                Assert.Null(service.GetDefinition(Path, offset));
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        [Fact]
        public void DefinitionCallTargetsHeaderSpan()
        {
            var template = "@%<card>{{X}} :: Corpus.Article%@\n@card()";
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Path, template, 1);
            int callOffset = template.LastIndexOf("card") + 1;
            var target = service.GetDefinition(Path, callOffset);
            Assert.NotNull(target);
            Assert.Equal(Path, target.SourcePath);
            // The header span begins at the '<card>' declaration, before the call.
            Assert.True(target.Offset < callOffset);
        }

        [Fact]
        public void ImportSiteTargetsResolvedFile()
        {
            var template = "@<<{{layout.heddle}}";
            using var service = CorpusFixture.NewTypedService(CorpusDir);
            service.Analyze(Path, template, 1);
            var target = service.GetDefinition(Path, 5); // inside the @<< site
            Assert.NotNull(target);
            Assert.Contains("layout.heddle", target.SourcePath);
            Assert.Equal(0, target.Offset);
        }

        [Fact]
        public void UnresolvableReturnsNull()
        {
            var template = "@model(){{Corpus.Blog}}\nplain text here";
            using var service = CorpusFixture.NewTypedService();
            service.Analyze(Path, template, 1);
            Assert.Null(service.GetDefinition(Path, template.IndexOf("plain") + 1));
        }
    }
}
