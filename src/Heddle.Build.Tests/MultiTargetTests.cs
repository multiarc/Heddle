using System.IO;
using Xunit;

namespace Heddle.Build.Tests
{
    /// <summary>Require a successful build and an artifact for each supported target framework.</summary>
    public class MultiTargetTests
    {
        [Fact]
        public void Net8AndNet10BuildWithOnePackage()
        {
            using (var fixture = new MsBuildFixture())
            {
                string project = WritePackageFixture(fixture, "net8.0;net10.0");
                fixture.Build(project).AssertSuccess("net8.0;net10.0 build");
                Assert.True(File.Exists(ArtifactFor(fixture.Root, "net8.0")), "net8.0 artifact missing.");
                Assert.True(File.Exists(ArtifactFor(fixture.Root, "net10.0")), "net10.0 artifact missing.");
            }
        }

        [Fact]
        public void Net48RestoresAndBuildsWithOnePackage()
        {
            using (var fixture = new MsBuildFixture())
            {
                string project = WritePackageFixture(fixture, "net48");
                var restore = fixture.Dotnet("restore \"" + project + "\" -v:m");
                restore.AssertSuccess("net48 restore");
                fixture.Build(project, "--no-restore").AssertSuccess("net48 build");
                Assert.True(File.Exists(ArtifactFor(fixture.Root, "net48")), "net48 artifact missing.");
            }
        }

        private static string WritePackageFixture(MsBuildFixture fixture, string tfms)
        {
            fixture.Write("templates/hello.heddle", "Hello, @(Name)!\n");
            return fixture.Write("app.csproj",
                MsBuildFixture.ProjectXml(tfms, string.Empty,
                    "<PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />\n"
                    + "    <HeddleTemplate Include=\"templates/hello.heddle\" />\n"));
        }

        private static string ArtifactFor(string root, string tfm)
        {
            return Path.Combine(root, "obj", MsBuildFixture.Configuration, tfm, "heddle", "Heddle.CompiledForm.bin");
        }
    }
}
