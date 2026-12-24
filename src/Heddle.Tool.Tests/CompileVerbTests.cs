using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Heddle.Data;
using Heddle.Precompiled;
using Heddle.Precompiled.CompiledForm;
using Heddle.Tool;
using Heddle.Tool.Compile;
using Xunit;

[assembly: Heddle.Attributes.ExportExtensions(typeof(Heddle.Tool.Tests.CompileVerbTests.UnfreezableFixtureExtension))]

namespace Heddle.Tool.Tests
{
    public class VerbModel
    {
        public string Name { get; set; }
    }

    /// <summary>The <c>heddle compile</c> verb through the real engine: response-file handling,
    /// option parsing, key derivation, artifact/source/stamp outputs, incrementality, probe and
    /// stubs modes, and MSBuild-format diagnostics with the specified exit codes. Every compile
    /// runs in a temp directory; assertions read the outputs back, never the harness.</summary>
    [Collection("PrecompiledProcessStateSerial")]
    public class CompileVerbTests : IDisposable
    {
        private readonly string _dir;

        public CompileVerbTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "heddle-compile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_dir, true);
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public void UnknownOptionIsExitTwo()
        {
            var result = Run("compile", "--project", Project(), "--bogus", "x");
            Assert.Equal(2, result.Exit);
            Assert.Contains("--bogus", result.Stderr);
        }

        [Fact]
        public void HostLoadedImageIsSharedNeverReloaded()
        {
            // An image the host already loaded (its engine assemblies, or this assembly in an
            // in-process run) must resolve to the loaded instance: a second copy in the build ALC
            // splits attribute identity and export discovery silently misses.
            string engine = typeof(Heddle.HeddleTemplate).Assembly.Location;
            using (var images = new ImageLoadContext())
            {
                var image = images.LoadImage(engine);
                Assert.Same(typeof(Heddle.HeddleTemplate).Assembly, image);
            }
        }

        [Fact]
        public void MissingProjectIsExitTwo()
        {
            var result = Run("compile", "--artifact-out", Out("form.bin"));
            Assert.Equal(2, result.Exit);
        }

        [Theory]
        [InlineData("@")]
        [InlineData("@  ")]
        public void MissingResponseFilePathIsExitTwo(string token)
        {
            var result = Run("compile", token);
            Assert.Equal(2, result.Exit);
            Assert.Contains("response file path", result.Stderr);
        }

        [Theory]
        [InlineData("--root")]
        [InlineData("")]
        [InlineData("  ")]
        public void MissingCompileOptionValueIsExitTwo(string token)
        {
            var result = Run("compile", "--project", token);
            Assert.Equal(2, result.Exit);
            Assert.Contains("Missing value for option '--project'", result.Stderr);
        }

        [Fact]
        public void UnreadableResponseFileIsExitTwo()
        {
            var result = Run("compile", "@" + Path.Combine(_dir, "missing.rsp"));
            Assert.Equal(2, result.Exit);
        }

        [Fact]
        public void BlankResponseLineIsExitTwo()
        {
            string rsp = WriteRsp("--project", Project(), "", "--artifact-out", Out("form.bin"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(2, result.Exit);
        }

        [Fact]
        public void UnparsableOptionReportsHED7009()
        {
            string template = WriteTemplate("t.heddle", "static\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--output-profile", "Watercolor",
                "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(1, result.Exit);
            Assert.Contains("error HED7009", result.Stdout);
            Assert.Contains("HeddleOutputProfile", result.Stdout);
        }

        [Fact]
        public void MissingTemplateFileReportsHED7001()
        {
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", Path.Combine(_dir, "gone.heddle") + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(1, result.Exit);
            Assert.Contains("error HED7001", result.Stdout);
        }

        [Fact]
        public void TwoTemplatesCompileToOneTwoRowArtifact()
        {
            string first = WriteTemplate("hello.heddle", "Hello, @(Name)!\n");
            string second = WriteTemplate("static.heddle", "static text\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--output-profile", "Text",
                "--template", first + "||||", "--template", second + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            var artifact = CompiledFormReader.Read(File.ReadAllBytes(Out("form.bin")));
            Assert.Equal(2, artifact.Templates.Count);
            Assert.Equal("hello.heddle", artifact.Templates[0].Key);
            Assert.Equal("static.heddle", artifact.Templates[1].Key);
            string source = File.ReadAllText(Out("gen.g.cs"));
            Assert.Contains("[assembly: global::Heddle.Precompiled.HeddleCompiledTemplates(typeof(global::Heddle.Generated.HeddleArtifact), 3,",
                source);
            Assert.Contains("public static class Hello", source);
            Assert.Contains("public static class Static", source);
            Assert.True(File.Exists(Out("stamp.txt")));
        }

        [Fact]
        public void UnchangedRebuildIsUpToDateWithoutRewriting()
        {
            string first = WriteTemplate("hello.heddle", "Hello, @(Name)!\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", first + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            byte[] artifact = File.ReadAllBytes(Out("form.bin"));
            string source = File.ReadAllText(Out("gen.g.cs"));
            var second = Run("compile", "@" + rsp);
            Assert.Equal(0, second.Exit);
            Assert.Contains("up to date", second.Stdout);
            Assert.Equal(artifact, File.ReadAllBytes(Out("form.bin")));
            Assert.Equal(source, File.ReadAllText(Out("gen.g.cs")));
        }

        [Fact]
        public void ChangedTemplateRecompiles()
        {
            string first = WriteTemplate("hello.heddle", "Hello, @(Name)!\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", first + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            byte[] before = File.ReadAllBytes(Out("form.bin"));
            File.WriteAllText(first, "Hello, @(Name)! Welcome.\n");
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            Assert.NotEqual(before, File.ReadAllBytes(Out("form.bin")));
        }

        [Fact]
        public void EngineErrorReportsPositionedHEDLine()
        {
            string template = WriteTemplate("typed.heddle",
                "@model(){{Heddle.Tool.Tests.VerbModel}}\n@(NoSuchMember)\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--reference", typeof(VerbModel).Assembly.Location,
                "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(1, result.Exit);
            Assert.Matches(@"typed\.heddle\(\d+,\d+,\d+,\d+\): error HED\d+:", result.Stdout);
            Assert.False(File.Exists(Out("form.bin")));
        }

        [Fact]
        public void UnresolvableModelTypeReportsHED7007()
        {
            string template = WriteTemplate("m.heddle", "Hello\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", template + "|||No.Such.Type|",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(1, result.Exit);
            Assert.Contains("error HED7007", result.Stdout);
        }

        [Fact]
        public void DuplicateExplicitKeyReportsHED7002()
        {
            string template = WriteTemplate("t.heddle", "static\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", template + "|same|||",
                "--template", template + "|same|||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(1, result.Exit);
            Assert.Contains("error HED7002", result.Stdout);
        }

        [Fact]
        public void LateBoundCallIsInfoHED7031()
        {
            string template = WriteTemplate("late.heddle", "@toUpper(Name)\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            Assert.Contains("info HED7031", result.Stdout);
            Assert.Contains("toUpper", result.Stdout);
        }

        [Fact]
        public void CommentCannotSelectTheAmbientModelOrWrapperParameter()
        {
            string key = "comment-" + Guid.NewGuid().ToString("N") + ".heddle";
            string template = WriteTemplate(key, "@* @model(){{System.String}} *@OK");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.True(result.Exit == 0, result.Stdout + result.Stderr);
            Assert.Contains("Generate(object model", File.ReadAllText(Out("gen.g.cs")));
            var assembly = RegisterHostImage(File.ReadAllBytes(Out("form.bin")));
            Assert.True(PrecompiledTemplates.TryGet(key, out var entry));
            Assert.True(entry.ModelTypeIsAmbient);
            Assert.True(entry.IsDynamic);
            using var bound = PrecompiledTemplates.BindTyped(assembly, key, typeof(object));
            Assert.Equal("OK", bound.Generate(42));
        }

        [Theory]
        [InlineData("@* @model(){{Gone.Type}} *@")]
        [InlineData("@@model(){{Gone.Type}}")]
        [InlineData("@{ @model(){{Gone.Type}} }@")]
        [InlineData("@: @model(){{Gone.Type}}")]
        [InlineData("@(\"@model(){{Gone.Type}}\")")]
        [InlineData("@if(true){{@model(){{Gone.Type}}}}")]
        [InlineData("@%<card>{{@model(){{Gone.Type}}}} :: object%@")]
        public void ProbeReadsOnlyDocumentLevelModelDirectives(string prefix)
        {
            Assert.Null(Probe.ReadDirectives(prefix).Model);
            var parsed = Probe.ReadDirectives(prefix +
                "\n@* @using(){{Unrelated}} *@\n@using(){{System.Collections.Generic}}\n@model(){{List<System.String>}}");
            Assert.Equal("List<System.String>", parsed.Model);
            Assert.Equal("System.Collections.Generic", Assert.Single(parsed.Usings));
        }

        [Theory]
        [InlineData("@ model(){{@{System.String}@}}")]
        [InlineData("@model(){{Sys@{tem.Str}@ing}}")]
        [InlineData("@model(){{System.@* hidden *@String}}")]
        public void ProbeAndCompileUseTheLiteralContentsOfModelBodies(string directive)
        {
            string key = "raw-" + Guid.NewGuid().ToString("N") + ".heddle";
            string text = directive + "OK";
            Assert.Equal("System.String", Probe.ReadDirectives(text).Model);
            var parsed = Probe.ReadDirectives("@using(){{System.@{Collections}@.Generic}}");
            Assert.Equal("System.Collections.Generic", Assert.Single(parsed.Usings));
            using var runtime = new HeddleTemplate(text);
            Assert.True(runtime.Compiled, runtime.CompileResult.ToString());
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", WriteTemplate(key, text) + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.True(result.Exit == 0, result.Stdout + result.Stderr);
            var assembly = RegisterHostImage(File.ReadAllBytes(Out("form.bin")));
            using var bound = PrecompiledTemplates.BindTyped(assembly, key, typeof(string));
            Assert.Equal(runtime.Generate("test"), bound.Generate("test"));
        }

        [Fact]
        public void ProbeUsesTheDefinitionsVisibleToTheCallThatOwnsTheBody()
        {
            const string definitions = "@%<model>{{@out()}}<using>{{@out()}}%@";
            var settings = new Heddle.Language.ParserSettings
            {
                ImportReader = _ => definitions
            };
            const string calls = "@model(){{Gone.Type}}@using(){{Gone.Space}}";
            foreach (string declaration in new[] { definitions, "@<<{{Library}}" })
            {
                var after = Probe.ReadDirectives(declaration + calls, settings);
                Assert.Null(after.Model);
                Assert.Empty(after.Usings);
                var before = Probe.ReadDirectives("@using(){{System}}@model(){{String}}" +
                    declaration + calls, settings);
                Assert.Equal("String", before.Model);
                Assert.Equal("System", Assert.Single(before.Usings));
            }

            var chained = Probe.ReadDirectives("@other():model(){{Gone.Type}}@other():using(){{Gone.Space}}");
            Assert.Null(chained.Model);
            Assert.Empty(chained.Usings);
            Assert.Equal("System.String", Probe.ReadDirectives("@model():other(){{System.String}}").Model);
        }

        [Theory]
        [InlineData("@%<model>{{@out()}}%@ @model(){{Gone.Type}}", "")]
        [InlineData("@<<{{Library}} @model(){{Gone.Type}}", "@%<model>{{@out()}}%@")]
        [InlineData("@%<model>{{@out()}}%@ @<<{{Library}}", "@model(){{Gone.Type}}")]
        [InlineData("@<<{{Library}}", "@<<{{defs.heddle}} @model(){{Gone.Type}}")]
        public void DefinitionCallerContentIsNotAnAmbientModel(string source, string imported)
        {
            string key = "shadow-" + Guid.NewGuid().ToString("N") + ".heddle";
            string page = WriteTemplate(key, source);
            string library = WriteTemplate("library.heddle", imported);
            string definitions = WriteTemplate("defs.heddle", "@%<model>{{@out()}}%@");
            string project = Project();
            string probe = WriteRsp("--project", project, "--root", _dir,
                "--template", page + "||||", "--import-only", library + "||Library",
                "--import-only", definitions + "||",
                "--probe", Out("probe.json"));
            var probed = Run("compile", "@" + probe);
            Assert.True(probed.Exit == 0, probed.Stdout + probed.Stderr);
            string json = File.ReadAllText(Out("probe.json"));
            Assert.Contains("\"model\":\"\"", json);
            Assert.Contains("\"unresolved\":[]", json);

            string compile = WriteRsp("--project", project, "--root", _dir,
                "--template", page + "||||", "--import-only", library + "||Library",
                "--import-only", definitions + "||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + compile);
            Assert.True(result.Exit == 0, result.Stdout + result.Stderr);
            Assert.Contains("Generate(object model", File.ReadAllText(Out("gen.g.cs")));
            var assembly = RegisterHostImage(File.ReadAllBytes(Out("form.bin")));
            Assert.True(PrecompiledTemplates.TryGet(key, out var entry));
            Assert.True(entry.ModelTypeIsAmbient);
            Assert.True(entry.IsDynamic);
            using var bound = PrecompiledTemplates.BindTyped(assembly, key, typeof(object));
            Assert.Contains("Gone.Type", bound.Generate(42));
        }

        [Fact]
        public void LaterImportDoesNotHideAnEarlierModelDirective()
        {
            string page = WriteTemplate("page.heddle",
                "@model(){{Required.Type}}@<<{{defs.heddle}}@model(){{Gone.Type}}");
            WriteTemplate("defs.heddle", "@%<model>{{@out()}}%@");
            string probe = WriteRsp("--project", Project(), "--root", _dir,
                "--template", page + "||||", "--probe", Out("probe.json"));
            Assert.Equal(0, Run("compile", "@" + probe).Exit);
            Assert.Contains("\"unresolved\":[\"Required.Type\"]", File.ReadAllText(Out("probe.json")));
            string compile = WriteRsp("--project", Project(), "--root", _dir,
                "--template", page + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + compile);
            Assert.Equal(1, result.Exit);
            Assert.Contains("HED7007", result.Stdout);
            Assert.Contains("Required.Type", result.Stdout);
            Assert.DoesNotContain("Gone.Type", result.Stdout);
        }

        [Fact]
        public void ProbeStopsAtAnImportCycleAndCompileReportsIt()
        {
            string page = WriteTemplate("page.heddle", "@%<model>{{@out()}}%@ @<<{{Library}}");
            string library = WriteTemplate("library.heddle", "@model(){{Gone.Type}}@<<{{Library.heddle}}");
            string probe = WriteRsp("--project", Project(), "--root", _dir,
                "--template", page + "||||", "--import-only", library + "||Library",
                "--probe", Out("probe.json"));
            Assert.Equal(0, Run("compile", "@" + probe).Exit);
            Assert.Contains("\"unresolved\":[]", File.ReadAllText(Out("probe.json")));
            string compile = WriteRsp("--project", Project(), "--root", _dir,
                "--template", page + "||||", "--import-only", library + "||Library",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + compile);
            Assert.Equal(1, result.Exit);
            Assert.Contains("HED4006", result.Stdout);
            Assert.DoesNotContain("HED7007", result.Stdout);
        }

        [Fact]
        public void ProbeFollowsOnlyParsedImportsIncludingTransitiveLibraries()
        {
            string page = WriteTemplate("page.heddle",
                "@* @<<{{unused.heddle}} @model(){{Gone.Type}} *@\n@<<{{Library}}");
            string library = WriteTemplate("library.heddle", "@<<{{types.heddle}}");
            WriteTemplate("types.heddle", "@model(){{Required.Type}}");
            WriteTemplate("unused.heddle", "@model(){{Unrelated.Type}}");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", page + "||||", "--import-only", library + "||Library",
                "--probe", Out("probe.json"));
            var result = Run("compile", "@" + rsp);
            Assert.True(result.Exit == 0, result.Stdout + result.Stderr);
            string json = File.ReadAllText(Out("probe.json"));
            Assert.Contains("\"model\":\"\"", json);
            Assert.Contains("\"unresolved\":[\"Required.Type\"]", json);
        }

        [Fact]
        public void ProbeWritesStubsAndUnresolved()
        {
            string template = WriteTemplate("p.heddle", "@model(){{No.Such.Type}}\nHello\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--generated-namespace", "Acme.Generated",
                "--template", template + "||||",
                "--probe", Out("probe.json"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            string json = File.ReadAllText(Out("probe.json"));
            Assert.Contains("\"unresolved\":[\"No.Such.Type\"]", json);
            Assert.Contains("\"name\":\"P\"", json);
            Assert.False(File.Exists(Out("form.bin")));
        }

        [Fact]
        public void StubsOnlyWritesThrowingWrappers()
        {
            string template = WriteTemplate("s.heddle", "Hello, @(Name)!\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", template + "||||",
                "--stubs-only", Out("stubs.g.cs"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            string stubs = File.ReadAllText(Out("stubs.g.cs"));
            Assert.Contains("public static class S", stubs);
            Assert.Contains("throw new global::System.InvalidOperationException", stubs);
            Assert.False(File.Exists(Out("stamp.txt")));
        }

        [Fact]
        public void ImportedRootModelIsTheModelGuardForTheEmittedRow()
        {
            string key = "page-" + Guid.NewGuid().ToString("N") + ".heddle";
            string template = WriteTemplate(key, "@<<{{types.heddle}}OK");
            string library = WriteTemplate("types.heddle", "@model(){{System.String}}");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", template + "||||", "--import-only", library + "||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.True(result.Exit == 0, result.Stdout + result.Stderr);
            var assembly = RegisterHostImage(File.ReadAllBytes(Out("form.bin")));
            Assert.True(PrecompiledTemplates.TryGet(key, out var entry));
            Assert.False(entry.ModelTypeIsAmbient);
            Assert.Equal(typeof(string), entry.ModelType);
            using var bound = PrecompiledTemplates.BindTyped(assembly, key, typeof(string));
            Assert.Equal("OK", bound.Generate("value"));
            Assert.Throws<Heddle.Exceptions.TemplateProcessingException>(() => bound.Generate(42));
        }

        [Theory]
        [InlineData("", "", true, true)]
        [InlineData("@* @model(){{Gone.Type}} *@", "", true, true)]
        [InlineData("@* @model(){{System.String}} *@", "Heddle.Data.TemplateOptions", true, false)]
        [InlineData("", "dynamic", true, true)]
        [InlineData("", "Heddle.Data.TemplateOptions", true, false)]
        [InlineData("@model(){{dynamic}}", "", false, true)]
        [InlineData("@model(){{Heddle.Data.TemplateOptions}}", "", false, false)]
        [InlineData("@model(){{Heddle.Data.TemplateOptions}}", "Heddle.Data.TemplateOptions", false, false)]
        public void RealHostRowsEnforceTheRequestModelOnlyForAmbientTypes(
            string directive, string metadata, bool ambient, bool dynamicModel)
        {
            string key = "ambient-" + Guid.NewGuid().ToString("N") + ".heddle";
            string template = WriteTemplate(key, directive + (dynamicModel ? "@(Name)" : "@(MaxRecursionCount)"));
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--template", template + "|||" + metadata + "|",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.True(result.Exit == 0, result.Stdout + result.Stderr);
            var assembly = RegisterHostImage(File.ReadAllBytes(Out("form.bin")));
            var options = new TemplateOptions
            {
                EnableFileChangeCheck = false,
                PrecompiledMismatchPolicy = PrecompiledMismatchPolicy.Strict
            };
            Type expected = dynamicModel ? typeof(object) : typeof(TemplateOptions);
            Assert.True(PrecompiledTemplates.TryResolve(key, options, expected, out var entry));
            Assert.Equal(ambient, entry.ModelTypeIsAmbient);
            Assert.Equal(dynamicModel, entry.IsDynamic);
            if (ambient && dynamicModel)
            {
                var resolver = new Heddle.Runtime.TemplateResolver(Project());
                var staticContext = new Heddle.Runtime.CompileContext(options, typeof(object));
                var error = Assert.Throws<PrecompiledMismatchException>(() =>
                    resolver.GetTemplate(key, "", out _, staticContext));
                Assert.Equal(PrecompiledFallbackReason.ModelTypeMismatch, error.Reason);
                using var implicitObject = resolver.GetTemplate(key, "", out _);
                Assert.NotNull(implicitObject);
                Assert.False(implicitObject.CompileResult.Success);
                Assert.Contains(implicitObject.CompileResult.Errors, e => e.DiagnosticId == "HED0001");
                var dynamicContext = new Heddle.Runtime.CompileContext(options, ExType.Dynamic);
                using var resolved = resolver.GetTemplate(key, "", out _, dynamicContext);
                Assert.Equal("Ada", resolved.Generate(new VerbModel { Name = "Ada" }));
            }
            if (ambient)
            {
                var error = Assert.Throws<PrecompiledMismatchException>(() =>
                    PrecompiledTemplates.TryResolve(key, options, typeof(string), out _));
                Assert.Equal(PrecompiledFallbackReason.ModelTypeMismatch, error.Reason);
                var typed = Assert.Throws<PrecompiledMismatchException>(() =>
                    PrecompiledTemplates.BindTyped(assembly, key, typeof(string)));
                Assert.Equal(PrecompiledFallbackReason.ModelTypeMismatch, typed.Reason);
                options.PrecompiledMismatchPolicy = PrecompiledMismatchPolicy.Fallback;
                Assert.False(PrecompiledTemplates.TryResolve(key, options, typeof(string), out _));
            }
            else
                Assert.True(PrecompiledTemplates.TryResolve(key, options, typeof(string), out _));

            var bound = PrecompiledTemplates.BindTyped(assembly, key, expected);
            if (dynamicModel)
                Assert.Equal("Ada", bound.Generate(new VerbModel { Name = "Ada" }));
            else
                Assert.Equal("17", bound.Generate(new TemplateOptions { MaxRecursionCount = 17 }));
        }

        [Theory]
        [InlineData("Banner")]
        [InlineData("_banner.heddle")]
        public void EmptyImportOnlyItemsReplayWithoutDeploymentFiles(string spelling)
        {
            string banner = WriteTemplate("_banner.heddle", "");
            string key = "empty-import-" + Guid.NewGuid().ToString("N") + ".heddle";
            string main = WriteTemplate(key, "@<<{{" + spelling + "}}OK");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--output-profile", "Text", "--template", main + "||||",
                "--import-only", banner + "||Banner",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            File.Delete(banner);
            var assembly = RegisterHostImage(File.ReadAllBytes(Out("form.bin")));
            var saved = PrecompiledTemplates.DefaultOptions;
            try
            {
                PrecompiledTemplates.DefaultOptions = new TemplateOptions("host")
                {
                    RootPath = _dir, OutputProfile = OutputProfile.Text, ExpressionMode = ExpressionMode.Native
                };
                using var bound = PrecompiledTemplates.BindTyped(assembly, key, typeof(object));
                Assert.Equal("OK", bound.Generate(null));
            }
            finally
            {
                PrecompiledTemplates.DefaultOptions = saved;
            }
        }

        [Fact]
        public void NamedImportOnlyItemCompilesAndRendersFromHostBytes()
        {
            // The import-only file is literally named Banner, so the dynamic reference resolves
            // the same spelling off disk that the host serves from its item map.
            File.WriteAllText(Path.Combine(_dir, "Banner"), "@%<n_badge>{{NICK}}%@");
            string main = WriteTemplate("main.heddle", "BEFORE\n@<<{{Banner}}\nAFTER\n@n_badge()\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir,
                "--output-profile", "Text",
                "--template", main + "||||",
                "--import-only", Path.Combine(_dir, "Banner") + "||Banner",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            byte[] image = File.ReadAllBytes(Out("form.bin"));
            var artifact = CompiledFormReader.Read(image);
            // The import-only file loads as a row (answering to Banner) but emits no wrapper. Rows
            // sit in ordinal key order (AC-9), whatever order the items arrived in.
            Assert.Equal(2, artifact.Templates.Count);
            Assert.Equal("Banner.heddle", artifact.Templates[0].Key);
            Assert.Equal("main.heddle", artifact.Templates[1].Key);
            string source = File.ReadAllText(Out("gen.g.cs"));
            Assert.Contains("public static class Main", source);
            Assert.DoesNotContain("Banner", source);

            var assembly = RegisterHostImage(image);
            var saved = Heddle.Precompiled.PrecompiledTemplates.DefaultOptions;
            Heddle.Precompiled.PrecompiledTemplates.DefaultOptions =
                new Heddle.Data.TemplateOptions("host")
                {
                    RootPath = _dir,
                    OutputProfile = Heddle.Data.OutputProfile.Text,
                    EnableFileChangeCheck = false,
                    ExpressionMode = Heddle.Data.ExpressionMode.Native
                };
            try
            {
                var bound = Heddle.Precompiled.PrecompiledTemplates.BindTyped(assembly,
                    "main.heddle", typeof(object));
                var options = new Heddle.Data.TemplateOptions("main")
                {
                    RootPath = _dir,
                    OutputProfile = Heddle.Data.OutputProfile.Text,
                    EnableFileChangeCheck = false,
                    ExpressionMode = Heddle.Data.ExpressionMode.Native
                };
                string expected = new Heddle.HeddleTemplate(File.ReadAllText(main),
                    new Heddle.Runtime.CompileContext(options, Heddle.Data.ExType.Dynamic))
                    .Generate(null);
                Assert.Equal(expected, bound.Generate(null));
                Assert.Equal("BEFORE\nAFTER\nNICK\n", expected);
            }
            finally
            {
                Heddle.Precompiled.PrecompiledTemplates.DefaultOptions = saved;
            }
        }

        [Fact]
        public void SanitizeNameFollowsTheBuildRule()
        {
            Assert.Equal("Views_Home_Index", SanitizeName.ForKey("views/home/index.heddle"));
            Assert.Equal("_9lives", SanitizeName.ForKey("9lives.heddle"));
            Assert.Equal("A_B", SanitizeName.ForKey("a/b.heddle"));
            Assert.Equal("_", SanitizeName.ForKey(string.Empty));
        }

        private string Project() => Path.Combine(_dir, "proj.csproj");

        private string Out(string name) => Path.Combine(_dir, "out", name);

        private string WriteTemplate(string name, string text)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllText(path, text);
            return path;
        }

        private string WriteRsp(params string[] lines)
        {
            string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".rsp");
            File.WriteAllLines(path, lines);
            return path;
        }

        public sealed class HostMarker : Heddle.Precompiled.IHeddleCompiledArtifact
        {
            internal static byte[] Image;

            public Stream OpenArtifact() => new MemoryStream(Image, writable: false);
        }

        private static Assembly RegisterHostImage(byte[] image)
        {
            HostMarker.Image = image;
            var name = new AssemblyName("HeddleHostAsm_" + Guid.NewGuid().ToString("N"));
            var assembly = AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run);
            var version = typeof(Heddle.HeddleTemplate).Assembly.GetName().Version;
            var ctor = typeof(Heddle.Precompiled.HeddleCompiledTemplatesAttribute).GetConstructor(
                new[] { typeof(Type), typeof(int), typeof(string) });
            assembly.SetCustomAttribute(new CustomAttributeBuilder(ctor, new object[]
            {
                typeof(HostMarker),
                Heddle.Precompiled.PrecompiledSchema.CompiledFormSchemaVersion,
                Heddle.Precompiled.PrecompiledSchema.FormatEngineVersion(version)
            }));
            Heddle.Precompiled.PrecompiledTemplates.Register(assembly);
            return assembly;
        }

        private sealed class RunResult
        {
            internal int Exit;
            internal string Stdout;
            internal string Stderr;
        }

        private static RunResult Run(params string[] args)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = Program.Run(args, stdout, stderr);
            return new RunResult { Exit = exit, Stdout = stdout.ToString(), Stderr = stderr.ToString() };
        }
        /// <summary>AC-9: the same template set compiled in two item orders yields identical artifact bytes
        /// (and so the same digest) and the same generated source.</summary>
        [Fact]
        public void ItemOrderDoesNotChangeArtifactBytes()
        {
            string a = WriteTemplate("alpha.heddle", "A @(1 + 1)\n");
            string b = WriteTemplate("beta.heddle", "B static\n");
            string c = WriteTemplate("gamma.heddle", "G @(2 * 3)\n");
            string first = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", a + "||||", "--template", b + "||||", "--template", c + "||||",
                "--artifact-out", Out("one.bin"), "--source-out", Out("one.g.cs"), "--stamp", Out("one.txt"));
            string second = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", c + "||||", "--template", a + "||||", "--template", b + "||||",
                "--artifact-out", Out("two.bin"), "--source-out", Out("two.g.cs"), "--stamp", Out("two.txt"));
            Assert.Equal(0, Run("compile", "@" + first).Exit);
            Assert.Equal(0, Run("compile", "@" + second).Exit);
            Assert.Equal(File.ReadAllBytes(Out("one.bin")), File.ReadAllBytes(Out("two.bin")));
            Assert.Equal(File.ReadAllText(Out("one.g.cs")), File.ReadAllText(Out("two.g.cs")));
            var artifact = CompiledFormReader.Read(File.ReadAllBytes(Out("one.bin")));
            Assert.Equal(new[] { "alpha.heddle", "beta.heddle", "gamma.heddle" },
                artifact.Templates.Select(t => t.Key).ToArray());
        }

        /// <summary>The stamp follows the artifact's rule: an item's place in the response file changes
        /// neither. Pins the regression where opted-out items were read and hashed a second time in
        /// response-file order, so reordering two of them recompiled a byte-identical artifact.</summary>
        [Fact]
        public void ItemOrderDoesNotChangeTheStamp()
        {
            string page = WriteTemplate("page.heddle", "P static\n");
            string one = WriteTemplate("one.heddle", "@% <one>{{1}} %@\n");
            string two = WriteTemplate("two.heddle", "@% <two>{{2}} %@\n");
            string first = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", page + "||||", "--import-only", one + "||", "--import-only", two + "||",
                "--artifact-out", Out("one.bin"), "--source-out", Out("one.g.cs"), "--stamp", Out("one.txt"));
            string second = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--import-only", two + "||", "--import-only", one + "||", "--template", page + "||||",
                "--artifact-out", Out("two.bin"), "--source-out", Out("two.g.cs"), "--stamp", Out("two.txt"));
            Assert.Equal(0, Run("compile", "@" + first).Exit);
            Assert.Equal(0, Run("compile", "@" + second).Exit);
            Assert.Equal(File.ReadAllBytes(Out("one.bin")), File.ReadAllBytes(Out("two.bin")));
            Assert.Equal(File.ReadAllText(Out("one.txt")), File.ReadAllText(Out("two.txt")));
        }

        /// <summary>An <c>@&lt;&lt;</c> import no item declares is served off disk, and the compile
        /// records what it read beside the stamp — the list the next run's stamp covers and the targets
        /// declare as inputs. Pins the regression where editing such a library left the host reporting
        /// "up to date" and the artifact carrying the old text.</summary>
        [Fact]
        public void DiskServedImportIsRecordedAndCoveredByTheStamp()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "shared"));
            string library = WriteTemplate(Path.Combine("shared", "lib.heddle"), "@% <libline>{{one}} %@\n");
            string page = WriteTemplate("page.heddle", "@<<{{shared/lib.heddle}}\nPage: @libline()\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", page + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"), "--disk-imports", Out("disk-imports.txt"));
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            string[] recorded = File.ReadAllLines(Out("disk-imports.txt"));
            Assert.Single(recorded);
            Assert.Equal(Path.GetFullPath(library), recorded[0]);
            byte[] before = File.ReadAllBytes(Out("form.bin"));
            Assert.Contains("up to date", Run("compile", "@" + rsp).Stdout);

            File.WriteAllText(library, "@% <libline>{{two}} %@\n");
            var changed = Run("compile", "@" + rsp);
            Assert.Equal(0, changed.Exit);
            Assert.DoesNotContain("up to date", changed.Stdout);
            Assert.NotEqual(before, File.ReadAllBytes(Out("form.bin")));
            Assert.Contains("up to date", Run("compile", "@" + rsp).Stdout);
        }

        /// <summary>A caller that asks for no record gets no disk-import tracking — not a stamp no later
        /// check can reconstruct. The shipped targets always name the record, so this is the contract for
        /// a fork or a custom targets file driving the task without it.</summary>
        [Fact]
        public void WithoutARecordFileADiskServedImportStillGoesUpToDate()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "shared"));
            WriteTemplate(Path.Combine("shared", "lib.heddle"), "@% <libline>{{one}} %@\n");
            string page = WriteTemplate("page.heddle", "@<<{{shared/lib.heddle}}\nPage: @libline()\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", page + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            Assert.Contains("up to date", Run("compile", "@" + rsp).Stdout);
        }

        [Fact]
        public void MissingEmptyImportListIsRecreated()
        {
            string template = WriteTemplate("page.heddle", "static\n");
            string imports = Out("disk-imports.txt");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"), "--disk-imports", imports);
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            File.Delete(imports);
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            Assert.Empty(File.ReadAllLines(imports));
            Assert.Contains("up to date", Run("compile", "@" + rsp).Stdout);
        }

        [Theory]
        [InlineData("form.bin")]
        [InlineData("gen.g.cs")]
        [InlineData("disk-imports.txt")]
        [InlineData("stamp.txt")]
        public void InterruptedPublicationCannotCertifyMixedOutputsAfterRevert(string blocked)
        {
            string template = WriteTemplate("page.heddle", "A\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"), "--disk-imports", Out("disk-imports.txt"));
            Assert.Equal(0, Run("compile", "@" + rsp).Exit);
            byte[] binary = File.ReadAllBytes(Out("form.bin"));
            string source = File.ReadAllText(Out("gen.g.cs"));
            byte[] original = File.ReadAllBytes(Out(blocked));

            File.WriteAllText(template, "B\n");
            File.Delete(Out(blocked));
            Directory.CreateDirectory(Out(blocked));
            var failure = Run("compile", "@" + rsp);
            Assert.Equal(1, failure.Exit);
            Assert.Contains("error HED7020", failure.Stdout);
            Assert.False(File.Exists(Out("stamp.txt")));
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories));

            Directory.Delete(Out(blocked));
            if (blocked != "stamp.txt")
                File.WriteAllBytes(Out(blocked), original);
            File.WriteAllText(template, "A\n");
            var retry = Run("compile", "@" + rsp);
            Assert.Equal(0, retry.Exit);
            Assert.DoesNotContain("up to date", retry.Stdout);
            Assert.Equal(binary, File.ReadAllBytes(Out("form.bin")));
            Assert.Equal(source, File.ReadAllText(Out("gen.g.cs")));
            Assert.Contains("up to date", Run("compile", "@" + rsp).Stdout);
        }

        /// <summary>P2-R4: an output that cannot be written after every template compiled is a reported
        /// error and exit 1; exit 3 stays for a host fault before any template compiled.</summary>
        [Fact]
        public void UnwritableOutputAfterCompileIsAReportedErrorNotExitThree()
        {
            string template = WriteTemplate("t.heddle", "static text\n");
            // The artifact path names a file inside a path that is itself a file, so the write fails.
            string blocker = Path.Combine(_dir, "blocker");
            File.WriteAllText(blocker, "not a directory");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", template + "||||",
                "--artifact-out", Path.Combine(blocker, "form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(1, result.Exit);
            Assert.Contains("error HED7020", result.Stdout);
            Assert.Contains("outputs could not be written", result.Stdout);
        }

        /// <summary>P2-R8: HED7032 when the item's ModelType and the @model directive resolve to
        /// different types; equal spellings raise nothing.</summary>
        [Fact]
        public void ConflictingModelTypeDeclarationsReportHED7032()
        {
            string template = WriteTemplate("m.heddle",
                "@using(){{Heddle.Data}}\n@model(){{TemplateOptions}}\nstatic body\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", template + "|||Heddle.Runtime.CompileContext, Heddle|",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(1, result.Exit);
            Assert.Contains("error HED7032", result.Stdout);
            string agreeing = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", template + "|||Heddle.Data.TemplateOptions, Heddle|",
                "--artifact-out", Out("form2.bin"), "--source-out", Out("gen2.g.cs"),
                "--stamp", Out("stamp2.txt"));
            var ok = Run("compile", "@" + agreeing);
            Assert.Equal(0, ok.Exit);
            Assert.DoesNotContain("HED7032", ok.Stdout);
        }

        /// <summary>P2-R8: HED7028 when an import names a template by its key while the template also
        /// carries a registered Name; importing by the name is silent.</summary>
        [Fact]
        public void ImportByKeyOfANamedTemplateReportsHED7028()
        {
            string library = WriteTemplate("library.heddle", "LIB\n");
            string byKey = WriteTemplate("bykey.heddle", "@<<{{library}}\n");
            string byName = WriteTemplate("byname.heddle", "@<<{{Lib}}\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", library + "||Lib||",
                "--template", byKey + "||||", "--template", byName + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            Assert.Contains("warning HED7028", result.Stdout);
            Assert.Contains("bykey.heddle", result.Stdout);
            Assert.Equal(1, result.Stdout.Split(new[] { "HED7028" }, StringSplitOptions.None).Length - 1);
        }

        /// <summary>P2-R8: a class (c) refusal — a bodied consumer over a call no build-time registration
        /// binds, whose argument has no static type — is HED7014 (warning) at the call, beside HED7031.</summary>
        [Fact]
        public void UnbindableCallTypingRefusalReportsHED7014AtTheCall()
        {
            string template = WriteTemplate("r.heddle", "@if(nosuchfn(Name)){{yes}}\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            Assert.Contains("warning HED7014", result.Stdout);
            Assert.Contains("nosuchfn", result.Stdout);
            Assert.Contains("HED7031", result.Stdout);
        }

        /// <summary>P2-R8: a class (a) refusal — a bound extension declaring [PrecompileUnsupported] — is HED7033
        /// (warning) at the call, carrying the extension's declared reason verbatim, beside HED7031.</summary>
        [Fact]
        public void PrecompileUnsupportedExtensionReportsHED7033AtTheCallWithItsReason()
        {
            Heddle.HeddleTemplate.Register(typeof(UnfreezableFixtureExtension).Assembly);
            string template = WriteTemplate("u.heddle", "<p>@unfreezable()</p>\n");
            string rsp = WriteRsp("--project", Project(), "--root", _dir, "--output-profile", "Text",
                "--template", template + "||||",
                "--artifact-out", Out("form.bin"), "--source-out", Out("gen.g.cs"),
                "--stamp", Out("stamp.txt"));
            var result = Run("compile", "@" + rsp);
            Assert.Equal(0, result.Exit);
            Assert.Contains("warning HED7033", result.Stdout);
            Assert.True(result.Stdout.Contains("u.heddle(1,5"), "HED7033 should be positioned at the call:\n" + result.Stdout);
            Assert.Contains("its hook counts the enclosing chains", result.Stdout);
            Assert.Contains("HED7031", result.Stdout);
        }

        [Heddle.Attributes.ExtensionName("unfreezable")]
        [Heddle.Attributes.PrecompileUnsupported("its hook counts the enclosing chains")]
        public sealed class UnfreezableFixtureExtension : Heddle.Core.AbstractExtension
        {
            public override object ProcessData(in Heddle.Data.Scope scope) => "frozen";

            public override void RenderData(in Heddle.Data.Scope scope)
            {
                scope.Renderer.Render((string)ProcessData(scope));
            }
        }

    }
}
