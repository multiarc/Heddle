using System;
using System.IO;
using System.Linq;

namespace Heddle.LanguageServices.Completion
{
    /// <summary>
    /// Go-to-definition: a call targets the definition visible at that site, using its header
    /// span in its owning file; an <c>@&lt;&lt;</c>/<c>@partial</c> site targets the resolved file at 0..0; a
    /// prop named-argument targets the <c>PropDeclaration</c> span. Unresolvable → null (never a guess).
    /// </summary>
    internal static class DefinitionProvider
    {
        private static readonly LineMap FileStart = new LineMap(string.Empty);

        internal static DefinitionTarget GetDefinition(DocumentAnalysis analysis, int offset,
            HeddleLanguageServiceOptions options, Func<string, string> readOpenText)
        {
            string root = string.IsNullOrEmpty(options.RootPath) ? AppContext.BaseDirectory : options.RootPath;
            DefinitionTarget FileTarget(string name)
            {
                string path = Path.GetFullPath(Path.Combine(root, name));
                return File.Exists(path) || readOpenText(path) != null
                    ? new DefinitionTarget(path, 0, 0, FileStart) : null;
            }

            // Hidden tokens can lie inside an otherwise valid file link.
            if (analysis.SkippedTokens.Any(t => offset >= t.StartIndex && offset < t.StartIndex + t.Length))
                return null;

            foreach (var link in analysis.Imports)
                if (link.Kind == ImportLinkKind.Import && offset >= link.Offset && offset < link.Offset + link.Length)
                    return FileTarget(link.RawPath);

            // Use parser-provided identifier bounds for calls, declarations and
            // labels. Combining marks and connector punctuation are valid within them.
            if (offset < 0 || offset > analysis.Text.Length)
                return null;
            int start = -1;
            foreach (var reference in analysis.References)
                if (offset >= reference.Key && offset - reference.Key <= reference.Value.ReferenceLength)
                {
                    start = reference.Key;
                    break;
                }
            // A literal partial filename follows the binding of its owner. An import edit can
            // turn that owner into a definition, or restore the built-in without a caller edit.
            string partialPath = null;
            bool inFilename = false;
            foreach (var partial in analysis.Partials)
            {
                if (offset >= partial.Body.StartIndex && offset < partial.Body.StartIndex + partial.Body.Length)
                {
                    inFilename = true;
                    start = partial.Owner;
                }
                else if (start != partial.Owner)
                    continue;
                partialPath = partial.Path;
                break;
            }
            if (start < 0 || !analysis.References.TryGetValue(start, out var site))
                return null;

            var pathOfTarget = analysis.Path;
            var lines = analysis.Lines;
            // Reparse the composition, without compiling, so changes to any imported
            // layer can add, remove or move the effective prop. A standalone parse of
            // the callee would also lose bases supplied by the caller.
            // A default output chain runs at document end, after even the imports below it.
            if (site.ImportedFrom != null || (!site.IsDeclaration &&
                analysis.Imports.Any(link => link.Kind == ImportLinkKind.Import && (site.IsDefaultChain || link.Offset < start))))
            {
                var live = DocumentAnalyzer.Rebind(analysis, analysis.Text, options, readOpenText, out var sources);
                if (!live.References.TryGetValue(start, out site))
                    return null;
                if (site.ImportedFrom != null)
                {
                    pathOfTarget = Path.GetFullPath(site.ImportedFrom);
                    if (!sources.TryGetValue(pathOfTarget, out var text) || text == null)
                        return null;
                    lines = new LineMap(text);
                }
            }
            if (site.Span.Length == 0)
                return partialPath == null ? null : FileTarget(partialPath + options.FileNamePostfix);
            return inFilename ? null : new DefinitionTarget(pathOfTarget, site.Span.StartIndex, site.Span.Length, lines);
        }
    }
}
