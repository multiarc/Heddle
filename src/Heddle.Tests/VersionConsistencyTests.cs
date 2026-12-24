using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Heddle.Precompiled;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>
    /// Version consistency gate: all release-line statements are asserted against the canonical
    /// <c>&lt;VersionPrefix&gt;</c> in Directory.Build.props. Deliberately not asserted: historical version pins,
    /// sample data, and third-party references.
    /// </summary>
    public class VersionConsistencyTests
    {
        /// <summary>The one place the release line is stated. Everything else is checked against this.</summary>
        private static string Canonical
        {
            get
            {
                var props = Read("Directory.Build.props");
                var matches = Regex.Matches(props, @"<VersionPrefix>(?<v>[^<]+)</VersionPrefix>");
                Assert.True(matches.Count == 1,
                    "Directory.Build.props must state exactly one <VersionPrefix>; found " + matches.Count);
                var value = matches[0].Groups["v"].Value.Trim();
                Assert.Matches(@"^\d+\.\d+\.\d+$", value);
                return value;
            }
        }

        private static string Read(string relative) =>
            File.ReadAllText(BuildSurfaceContractTests.FindRepoFile(relative.Replace('/', Path.DirectorySeparatorChar)))
                .Replace("\r\n", "\n");

        private static string RepoRoot =>
            Path.GetDirectoryName(BuildSurfaceContractTests.FindRepoFile("Directory.Build.props"));

        private static IEnumerable<string> SourceProjects(string root, bool repositoryRoot = false,
            Func<DirectoryInfo, IEnumerable<FileSystemInfo>> enumerate = null)
        {
            enumerate ??= directory => directory.EnumerateFileSystemInfos();
            var pending = new Stack<DirectoryInfo>();
            var start = new DirectoryInfo(root);
            pending.Push(start);
            while (pending.Count != 0)
            {
                var directory = pending.Pop();
                foreach (var entry in enumerate(directory))
                {
                    if (entry.Name.StartsWith(".", StringComparison.Ordinal))
                        continue;
                    if (entry is not DirectoryInfo child)
                    {
                        if (entry.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                            yield return entry.FullName;
                        continue;
                    }

                    // Staged packages and build outputs can disappear during a test run.
                    // Exclude them before traversal, even when they contain no projects.
                    if (child.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        child.Name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        child.Name == "node_modules" ||
                        (repositoryRoot && directory == start && child.Name == "tmp") ||
                        (child.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    pending.Push(child);
                }
            }
        }

        /// <summary>Staged projects cannot change the gate. A nested source folder named tmp still counts.</summary>
        [Fact]
        public void VersionScanDistinguishesWorkspaceStagingFromSource()
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            try
            {
                var excluded = new HashSet<string>();
                foreach (string folder in new[] { "tmp", ".cache", "src/bin", "src/obj", "editors/node_modules" })
                {
                    var directory = Directory.CreateDirectory(Path.Combine(root, folder));
                    excluded.Add(directory.FullName);
                    File.WriteAllText(Path.Combine(directory.FullName, "Example.csproj"), "<Project />");
                }

                var source = Directory.CreateDirectory(Path.Combine(root, "src", "tmp"));
                string project = Path.Combine(source.FullName, "Example.csproj");
                File.WriteAllText(project, "<Project />");
                File.WriteAllText(Path.Combine(root, "src", ".scratch.csproj"), "<Project />");

                Assert.Equal(project, Assert.Single(SourceProjects(root, repositoryRoot: true, enumerate: directory =>
                {
                    Assert.DoesNotContain(directory.FullName, excluded);
                    return directory.EnumerateFileSystemInfos();
                })));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void NoProjectStatesItsOwnVersion()
        {
            var offenders = new List<string>();
            foreach (var project in SourceProjects(RepoRoot, repositoryRoot: true))
            {
                var relative = project.Substring(RepoRoot.Length + 1);
                foreach (Match m in Regex.Matches(File.ReadAllText(project),
                    @"<(Version|VersionPrefix|VersionSuffix|AssemblyVersion|FileVersion|PackageVersion)>"))
                    offenders.Add(relative + ": " + m.Value);
            }

            Assert.True(offenders.Count == 0,
                "Version elements outside Directory.Build.props (the version is centralised there): " +
                string.Join(", ", offenders));
        }

        /// <summary>The built assembly version matches Directory.Build.props, making the props file the release line.</summary>
        [Fact]
        public void TheBuiltEngineAssemblyCarriesTheCanonicalVersion()
        {
            var version = typeof(TemplateKey).Assembly.GetName().Version;
            Assert.NotNull(version);
            Assert.Equal(Canonical, $"{version.Major}.{version.Minor}.{version.Build}");
        }

        /// <summary>npm manifests and their lockfiles state the version (lockfiles state it twice).</summary>
        [Theory]
        [InlineData("editors/vscode/package.json", 1)]
        [InlineData("editors/vscode/package-lock.json", 2)]
        [InlineData("src/Heddle.Language/package.json", 1)]
        [InlineData("src/Heddle.Language/package-lock.json", 2)]
        public void NpmManifestsCarryTheCanonicalVersion(string relative, int expectedStatements)
        {
            var text = Read(relative);
            var cut = new[] { "\"dependencies\"", "\"devDependencies\"", "\"engines\"" }
                .Select(k => text.IndexOf(k, StringComparison.Ordinal))
                .Where(i => i >= 0)
                .DefaultIfEmpty(text.Length)
                .Min();
            var head = text.Substring(0, cut);

            var found = Regex.Matches(head, @"""version"":\s*""(?<v>[^""]+)""")
                .Cast<Match>()
                .Select(m => m.Groups["v"].Value)
                .ToList();
            Assert.Equal(expectedStatements, found.Count);
            Assert.All(found, v => Assert.Equal(Canonical, v));
        }

        /// <summary>The VS Code extension pins the tool version; a stale pin sends users to the wrong version.</summary>
        [Fact]
        public void TheVsCodeExtensionPinsTheCanonicalToolVersion()
        {
            var m = Regex.Match(Read("editors/vscode/src/extension.ts"),
                @"const PINNED_VERSION = '(?<v>[^']+)';");
            Assert.True(m.Success, "PINNED_VERSION not found in editors/vscode/src/extension.ts");
            Assert.Equal(Canonical, m.Groups["v"].Value);
        }

        /// <summary>The release job verifies the exact tagged tool before uploading the staged packages.</summary>
        [Fact]
        public void TheReleasePackVerifiesTheTaggedLanguageServer()
        {
            Assert.Contains("  vsix:\n    needs: [ release-tag, pack-tool ]", Read(".github/workflows/lsp.yml"));
            var workflow = Read(".github/workflows/dotnet.yml");
            var pack = workflow.IndexOf("dotnet pack -c Release -p:Version=${{ needs.release-tag.outputs.version }}", StringComparison.Ordinal);
            var verify = workflow.IndexOf("run: bash .github/scripts/verify-staged-lsp.sh \"$RUNNER_TEMP/pkg\" \"${{ needs.release-tag.outputs.version }}\"\n", StringComparison.Ordinal);
            var upload = workflow.IndexOf("name: nupkg-release", StringComparison.Ordinal);
            Assert.True(pack >= 0 && verify > pack && upload > verify,
                "The version from the tag must be checked against the staged package before upload.");
        }

        /// <summary>
        /// A version suffix must not lead with '-': the SDK joins VersionPrefix and VersionSuffix with one
        /// dash, so "-beta.1" composes "3.0.0--beta.1". Every workflow is scanned, in both spellings. No
        /// workflow composes a version this way today — the release path passes a whole <c>-p:Version</c>
        /// from the tag — so the suffix half is a guard against reintroducing the form. Its premise, that
        /// Directory.Build.props still states exactly one VersionPrefix for a suffix to be joined to, is
        /// asserted by reading <c>Canonical</c>, whose accessor checks it. Do not add a pattern assertion on
        /// the returned value: the accessor already made that one, so a second could never fail.
        /// </summary>
        [Fact]
        public void AVersionSuffixInAnyWorkflowCarriesNoLeadingDash()
        {
            _ = Canonical;

            foreach (var file in Directory.EnumerateFiles(
                Path.Combine(RepoRoot, ".github", "workflows"), "*.yml"))
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(file),
                    @"(?:--version-suffix\s+|-p:VersionSuffix=)""?(?<s>[^""\s]+)"))
                    Assert.False(m.Groups["s"].Value.StartsWith("-", StringComparison.Ordinal),
                        Path.GetFileName(file) + ": a version suffix must not start with '-'. VersionPrefix " +
                        "and VersionSuffix are joined with one dash, so '" + m.Groups["s"].Value +
                        "' would compose a double dash.");
            }
        }

        /// <summary>Prose statements of the current release line in documentation files.</summary>
        [Theory]
        [InlineData("docs/building.md", @"current release line is \*\*(?<v>\d+\.\d+\.\d+)\*\*")]
        [InlineData("docs/README.md", @"Current release line: \*\*(?<v>\d+\.\d+\.\d+)\*\*")]
        [InlineData("docs/coming-from-liquid.md", @"verified to compile against \*\*Heddle (?<v>\d+\.\d+\.\d+)\*\*")]
        [InlineData("docs/coming-from-razor.md", @"verified to compile against \*\*Heddle (?<v>\d+\.\d+\.\d+)\*\*")]
        public void DocsStateTheCanonicalReleaseLine(string relative, string pattern)
        {
            var found = Regex.Matches(Read(relative), pattern)
                .Cast<Match>()
                .Select(m => m.Groups["v"].Value)
                .ToList();
            Assert.NotEmpty(found);
            Assert.All(found, v => Assert.Equal(Canonical, v));
        }

        /// <summary>The language server derives its version from the assembly; any literal is a regression.</summary>
        [Fact]
        public void TheLanguageServerDerivesItsReportedVersionRatherThanStatingOne()
        {
            var source = Read("src/Heddle.LanguageServer/LspServer.cs");
            var body = Regex.Replace(source, @"///.*", string.Empty);
            var literals = Regex.Matches(body, @"""\d+\.\d+\.\d+""")
                .Cast<Match>()
                .Select(m => m.Value)
                .ToList();
            Assert.True(literals.Count == 0,
                "LspServer.cs states a version literal instead of reading it off the assembly: " +
                string.Join(", ", literals));
            Assert.Contains("AssemblyInformationalVersionAttribute", body);
        }

        /// <summary>Every assembly-producing project under src/ is strong-named to prevent CS8002 warnings.</summary>
        [Fact]
        public void EveryFirstPartyProjectUnderSrcIsStrongNamed()
        {
            // No exceptions. The one project that used to be here — a vendored third-party benchmark
            // harness, deliberately unsigned to match the upstream methodology it reproduces — now
            // lives under benchmarks/, which this walk does not reach.
            var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var src = Path.Combine(RepoRoot, "src");
            var unsigned = new List<string>();
            foreach (var project in SourceProjects(src))
            {
                var relative = project.Substring(RepoRoot.Length + 1);
                if (accepted.Contains(Path.GetFileName(project)))
                    continue;

                var text = File.ReadAllText(project);
                // A project may state its signing in a shared local props file — the deleted multi-Roslyn
                // build variants imported a shared Common props file — so literal same-directory imports are
                // inlined before a project is declared unsigned. Imports spelled through MSBuild properties
                // are skipped: nothing signing-related hides behind one.
                foreach (Match import in Regex.Matches(text, @"<Import\s+Project=""(?<p>[^""$]+)"""))
                {
                    var imported = Path.Combine(Path.GetDirectoryName(project), import.Groups["p"].Value);
                    if (File.Exists(imported))
                        text += File.ReadAllText(imported);
                }

                if (!Regex.IsMatch(text, @"<SignAssembly>\s*true\s*</SignAssembly>") ||
                    !text.Contains("heddle.snk"))
                    unsigned.Add(relative);
            }

            Assert.True(unsigned.Count == 0,
                "First-party projects under src/ that are not strong-named (each one is a CS8002 source for every " +
                "signed project that references it): " + string.Join(", ", unsigned));
        }

        /// <summary>
        /// CS8002 is never blanket-suppressed. The repository used to carry a per-reference acceptance
        /// mechanism in <c>Directory.Build.targets</c>, needed because one SIGNED project under
        /// <c>src/</c> referenced unsigned Scriban to benchmark against it. No project under
        /// <c>src/</c> references a competitor engine any more — the benchmark harnesses live under
        /// <c>benchmarks/</c> and are unsigned, where CS8002 cannot arise — so the mechanism is gone
        /// and what remains to pin is the property it protected: no project buys silence with a
        /// project-wide NoWarn.
        /// </summary>
        [Fact]
        public void CS8002IsNeverBlanketSuppressed()
        {
            foreach (var project in SourceProjects(Path.Combine(RepoRoot, "src"))
                .Concat(new[] { Path.Combine(RepoRoot, "Directory.Build.props") }))
            {
                var withoutComments = Regex.Replace(File.ReadAllText(project), @"<!--.*?-->", string.Empty,
                    RegexOptions.Singleline);
                Assert.DoesNotContain("CS8002", withoutComments);
            }
        }

        /// <summary>The CHANGELOG has a section and compare link for the canonical version.</summary>
        [Fact]
        public void TheChangelogHasASectionForTheCanonicalVersion()
        {
            var changelog = Read("CHANGELOG.md");
            Assert.Contains("## [" + Canonical + "]", changelog);
            Assert.Contains("[" + Canonical + "]: https://github.com/multiarc/Heddle/compare/", changelog);
        }
    }
}
