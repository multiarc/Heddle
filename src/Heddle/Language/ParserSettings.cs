using System;
using System.IO;

namespace Heddle.Language
{
    /// <summary>
    /// <para>The parse-time configuration seam. Abstracts the two couplings the shared front end
    /// had on the runtime <c>CompileContext</c>: the import root path and the <c>@&lt;&lt;</c> file IO. The runtime
    /// path builds one of these from <see cref="Heddle.Data.TemplateOptions"/> (via the
    /// <see cref="DocumentParser.Parse(string, CompileContext, out string)"/> adapter); the build host
    /// builds one whose <see cref="ImportReader"/> serves import content from the collected import map rather than
    /// disk, keeping the build deterministic and incremental.</para>
    /// <para>Behavior-preserving by construction: a <see cref="ImportReader"/> of <c>null</c> falls back to the
    /// exact <c>File.OpenText(Path.Combine(RootPath, path))</c> read the listener performed inline before the seam
    /// existed.</para>
    /// </summary>
    public sealed class ParserSettings
    {
        /// <summary>The resolver root against which <c>@&lt;&lt;</c> import paths are resolved for file IO.</summary>
        public string RootPath { get; set; } = string.Empty;

        /// <summary>Mirrors <see cref="Heddle.Data.TemplateOptions.ProvideLanguageFeatures"/>: enables editor
        /// token capture, prediction-mode diagnostics, and import provenance stamping.</summary>
        public bool ProvideLanguageFeatures { get; set; }

        // Request-local hover observes the declaration and base before the override
        // replaces the base in place. No definition objects enter the editor snapshot.
        internal Action<int, DefinitionItem, PropDeclaration> ObserveDefinition { get; set; }
        internal Action<int, DefinitionItem> ObservePropScope { get; set; }

        internal void ObserveRead(int offset, string name, DefinitionItem owner)
        {
            ObservePropScope?.Invoke(offset, owner);
            if (ObserveDefinition == null)
                return;
            for (var layer = owner; layer != null; layer = layer.BaseDefinition)
                foreach (var prop in layer.PropDeclarations)
                    if (prop.Name == name)
                    {
                        ObserveDefinition(offset, layer, prop);
                        return;
                    }
        }

        /// <summary>
        /// Serves the content of an <c>@&lt;&lt;</c> import. The argument is the import path exactly as written in the
        /// template (resolver-relative). When <c>null</c>, imports are read from disk via
        /// <see cref="ReadImport(string)"/>'s default. A build host supplies a reader that resolves against the
        /// collected import map, records the transitive closure, and never touches the file system.
        /// </summary>
        public Func<string, string> ImportReader { get; set; }

        /// <summary>
        /// The identity <see cref="ImportReader"/> resolves an import path to — what makes two spellings the same
        /// document. Set it whenever <see cref="ImportReader"/> is set, from the same normaliser the reader itself
        /// uses: a reader that resolves by something other than the file system gives one document several
        /// file-system identities, and the cycle guard then sees several documents where there is one, exploring
        /// their permutations before it notices. When <c>null</c>, identity is the canonicalised file path, which is
        /// what the default disk reader resolves by.
        /// </summary>
        public Func<string, string> ImportIdentifier { get; set; }

        /// <summary>
        /// Whether each expanded <c>@&lt;&lt;</c> import's <see cref="ImportSource"/> also keeps the text the
        /// parse consumed. The marker itself is built on every tier — two imports expanding into one
        /// document give their chains positions in two different files, so which import a chain came from
        /// is what tells their sites apart — but only the recording build needs the file's <b>text</b>, to
        /// slice a refused call's own source out of it. Off everywhere else, where the text is dead the
        /// moment the parse has consumed it.
        /// <para>Internal rather than public: only the recording compile sets it, through the
        /// <c>CompileContext</c> adapter in the same assembly, and one consumer does not earn a seam.</para>
        /// </summary>
        internal bool CaptureImportSource { get; set; }

        // A parse-only model probe needs the static value, not the source
        // spelling of raw delimiters. Runtime compilation shapes its own bodies.
        internal bool ProbeDirectiveLiterals { get; set; }

        // Capture visible names only at the one header currently being edited.
        internal int? RegionCompletionOffset { get; set; }

        /// <summary>Reads the content of an <c>@&lt;&lt;</c> import, through <see cref="ImportReader"/> when set and
        /// through the default file read otherwise (the pre-seam behavior).</summary>
        internal string ReadImport(string importPath)
        {
            if (ImportReader != null)
                return ImportReader(importPath);

            // The disk fallback below runs only where no ImportReader is supplied: the build host always
            // supplies one serving the collected import map — that is what this class exists to make
            // possible — so the file-system read is the runtime path, not an exemption.
#pragma warning disable RS1035
            var resolvedPath = Path.Combine(RootPath ?? string.Empty, importPath);
            using (var file = File.OpenText(resolvedPath))
                return file.ReadToEnd();
#pragma warning restore RS1035
        }

        /// <summary>The display/provenance path for an import — <c>Path.Combine(RootPath, importPath)</c>, matching
        /// the pre-seam <c>ImportOrigin.Path</c> value. Only consulted on the language-feature (LSP) path.
        /// <para>A path the combine refuses — <c>&lt;</c>, <c>&gt;</c> and <c>|</c> are refused on .NET Framework —
        /// falls back to the spelling as written. This is a label shown to a reader, and the editor asking for it is
        /// looking at a document mid-edit; a label that reads a little worse beats an analysis that produces
        /// nothing.</para></summary>
        internal string ResolveImportPath(string importPath)
        {
            try
            {
                return Path.Combine(RootPath ?? string.Empty, importPath);
            }
            catch (Exception)
            {
                return importPath;
            }
        }

        /// <summary>
        /// How deep <c>@&lt;&lt;</c> imports may nest. Each one parses the imported document in place, so depth is stack
        /// depth; a chain of five thousand distinct files — no cycle anywhere — exhausted it. The cycle guard catches
        /// repeats, which is a different question from depth.
        /// </summary>
        internal const int MaxImportDepth = 64;

        /// <summary>
        /// How many import cycles one parse will report before it stops describing them. A cycle is reported per
        /// offending edge, and a document reaching the same file under many spellings produced them combinatorially —
        /// eight spellings yielded 863,109 diagnostics at build time. The import is still skipped once the budget is
        /// spent; only the description stops.
        /// </summary>
        internal const int DefaultCycleReportBudget = 32;

        /// <summary>
        /// How many <c>@&lt;&lt;</c> imports one top-level parse will expand in total. Depth is not the only way an
        /// import graph grows: a document that imports the same file twice, and whose imports do the same, is
        /// acyclic and shallow and still expands two to the power of its levels — every expansion re-reads and
        /// re-parses a document that was already parsed and popped, because the cycle guard only knows what is
        /// currently on the stack. At the depth ceiling that is upwards of 10^19 parses with nothing reported.
        /// <para>Each expansion contributes the imported document's output, so collapsing repeats would change what
        /// a template renders; the total is bounded instead, and the overflow is reported.</para>
        /// </summary>
        internal const int MaxImportExpansions = 16384;

        /// <summary>
        /// The identity an <c>@&lt;&lt;</c> import is recognised by when detecting a cycle — <see cref="ImportIdentifier"/>
        /// when the host resolves imports itself, and the canonicalised path otherwise. Distinct from
        /// <see cref="ResolveImportPath"/>, which is the provenance string shown to a reader and must keep its exact
        /// spelling: <c>a.heddle</c>, <c>./a.heddle</c> and <c>d/../a.heddle</c> are one file, and treating them as
        /// three let a cycle walk straight past the guard.
        /// </summary>
        internal string ImportIdentity(string importPath)
        {
            if (ImportIdentifier != null)
                return ImportIdentifier(importPath);

            try
            {
                return Path.GetFullPath(ResolveImportPath(importPath));
            }
            catch (Exception)
            {
                // A root that is not a real path — tests and in-memory readers use one — cannot be canonicalised.
                // The raw spelling is still a usable key; it just cannot see through '..'.
                // The combine is inside the guard as well as the canonicalisation: on .NET Framework it is the
                // combine that rejects a path containing '<', '>' or '|', and a template is free to contain one.
                // Nothing here is worth taking a parse down for — a key that cannot see through '..' is a worse key,
                // not a broken one.
                return importPath;
            }
        }
    }
}
