using System;
using System.Collections.Generic;
using System.Linq;
using Antlr4.Runtime;
using Heddle.Data;
using Heddle.Language;
using Heddle.Runtime;
using Heddle.Runtime.Expressions;

namespace Heddle.LanguageServices.Completion
{
    /// <summary>Hover content: a fenced <c>csharp</c> signature line plus plain paragraphs.</summary>
    internal static class HoverProvider
    {
        // Use the same parsed identifier spans as go-to-definition. The final root
        // table can refer to a different layer, even in a file without imports.
        internal static bool NeedsBinding(DocumentAnalysis analysis, int offset) =>
            analysis.References.Any(pair => offset >= pair.Key && offset - pair.Key <= pair.Value.ReferenceLength);

        internal static HoverResult GetHover(DocumentAnalysis analysis, int offset, FunctionRegistry functions,
            Action<string> log, HeddleLanguageServiceOptions options, Func<string, string> readOpenText)
        {
            bool native = options.ExpressionMode != ExpressionMode.MemberPathsOnly;
            // Declarations and calls inside the component refer to the region on that
            // particular layer, even when a later override changes the same name.
            if (analysis.RegionDeclarations.Count != 0)
            {
                foreach (var (position, site) in analysis.References)
                {
                    if (offset < position || offset - position > site.ReferenceLength ||
                        site.ImportedFrom != null || site.Span.Length == 0 ||
                        !analysis.RegionDeclarations.TryGetValue(site.Span.StartIndex, out var owner))
                        continue;
                    var region = owner.Region;
                    return RegionHover(owner.Component, region.Name, region.TypeName, region.IsPublic,
                        position, region.Name.Length);
                }
            }

            // Imported defaults and unmatched fills have no local declaration.
            // Use the owning component's slot for their type and visibility.
            foreach (var header in analysis.RegionReferences)
            {
                if (offset < header.Offset || offset - header.Offset > header.Length)
                    continue;
                if (!analysis.References.TryGetValue(header.Call, out var call))
                    return null;
                string name = analysis.Text.Substring(header.Offset, header.Length);
                var region = call.Regions?.FirstOrDefault(r => r.Name == name);
                return region == null ? null : RegionHover(analysis.Text.Substring(header.Call, call.ReferenceLength),
                    name, region.TypeName, region.IsPublic, header.Offset, header.Length);
            }

            // A native call is always a registry lookup. A template call first
            // resolves definitions and extensions, even for an identical spelling.
            foreach (var site in analysis.Functions)
                if (offset >= site.StartIndex && offset - site.StartIndex <= site.Length)
                    return native ? FunctionHover(analysis.Text.Substring(site.StartIndex, site.Length),
                        site.StartIndex, functions) : null;

            foreach (var (position, site) in analysis.References)
            {
                if (offset < position || offset - position > site.ReferenceLength)
                    continue;
                if (!site.IsCall)
                    return null;
                string name = analysis.Text.Substring(position, site.ReferenceLength);
                if (TemplateFactory.Exists(name))
                    return new HoverResult($"extension `{name}`", position, site.ReferenceLength);
                return native ? FunctionHover(name, position, functions) : null;
            }

            var (word, start, length) = WordAt(analysis.Text, offset);
            if (string.IsNullOrEmpty(word))
                return null;
            IReadOnlyList<ExType> types;
            var context = ContextDetector.AtIdentifier(analysis.Text, start);
            if (context.Kind == CompletionContextKind.MemberOfPrefix)
                types = CompletionProvider.ResolvePath(analysis, start, context.Prefix, context.RootReference,
                    context.CallOffset, options, readOpenText, functions);
            else if (context.Kind == CompletionContextKind.RootMembers)
                types = new[] { analysis.Scopes.RootType };
            else
                types = analysis.Scopes.GetModelTypesAt(offset);
            var member = MemberHover(word, types, log);
            return member == null ? null : new HoverResult(member, start, length);
        }

        private static HoverResult FunctionHover(string name, int start, FunctionRegistry functions)
        {
            var registry = functions ?? FunctionRegistry.Default;
            var overloads = registry.EnumerateOverloads().Where(o => o.Name == name).ToList();
            if (overloads.Count == 0)
                return null;
            var body = string.Join("\n", overloads.Select(o => "```csharp\n" + CompletionProvider.FormatSignature(o) + "\n```"));
            return new HoverResult(body, start, name.Length);
        }

        internal static HoverResult PropHover(string owner, string name, string type, bool required, int start)
        {
            var declaration = $"{name}: {type}" + (required ? " (required)" : string.Empty);
            return new HoverResult(Fence(declaration) + $"\n\ndeclared on `<{owner}>`", start, name.Length);
        }

        private static HoverResult RegionHover(string component, string name, string type, bool isPublic, int start, int length)
        {
            var visibility = isPublic ? "public region" : "private region";
            var typed = string.IsNullOrEmpty(type) || type == "object" ? string.Empty : $" :: {type}";
            var declared = isPublic ? $"<:{name}>{typed}" : $"<{name}>{typed}";
            return new HoverResult(Fence(declared) + $"\n\n{visibility} of `<{component}>`", start, length);
        }

        private static string MemberHover(string word, IReadOnlyList<ExType> types, Action<string> log)
        {
            if (types == null || types.Count == 0)
                return null;
            var lines = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in types)
            {
                if (type == null || type.IsDynamic)
                    return null;
                var property = CompletionProvider.LoadableProperties(type.Type, log)
                    .FirstOrDefault(p => p.Name == word);
                if (property == null)
                    return null;
                string line = $"{type}.{word} : {CompletionProvider.Friendly(property.PropertyType)}";
                if (seen.Add(line))
                    lines.Add(line);
            }

            if (lines.Count == 0)
                return null;
            if (lines.Count == 1)
                return Fence(lines[0]);
            // Abstract body with differing per-site types.
            return Fence("varies by call site") + "\n\n" + string.Join("\n", lines.Select(l => "- " + l));
        }

        // The request-local parse resolves the exact declaration without loading CLR types.
        internal static HoverResult DefinitionHover(DefinitionItem definition, int start) =>
            new HoverResult(Fence(DefinitionSignature(definition)), start, definition.Name.Length);

        internal static IEnumerable<PropDeclaration> VisibleProps(DefinitionItem definition)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (var layer = definition; layer != null; layer = layer.BaseDefinition)
                foreach (var prop in layer.PropDeclarations)
                    if (names.Add(prop.Name))
                        yield return prop;
        }

        internal static string DefinitionSignature(DefinitionItem definition)
        {
            var props = VisibleProps(definition).Select(p => FormatProp(p.Name, p.TypeName, !p.HasDefault, p.DefaultValue));
            var model = definition.ModelType is "object" or "System.Object" ? null : definition.ModelType;
            return Signature(definition.Name, model, props);
        }

        private static string FormatProp(string name, string type, bool required, object value) =>
            required ? $"{name}: {type}" : $"{name}: {type} = {FormatDefault(value)}";

        private static string Signature(string name, string model, IEnumerable<string> props)
        {
            var list = string.Join(", ", props);
            var header = list.Length == 0 ? $"<{name}>" : $"<{name}({list})>";
            return string.IsNullOrEmpty(model) ? header + " — abstract" : $"{header} :: {model}";
        }

        private static string Fence(string signature)
        {
            return "```csharp\n" + signature + "\n```";
        }

        private static string FormatDefault(object value)
        {
            if (value == null) return "null";
            if (value is string s) return "\"" + s + "\"";
            if (value is bool b) return b ? "true" : "false";
            return value.ToString();
        }

        internal static (string word, int start, int length) WordAt(string text, int offset)
        {
            if (string.IsNullOrEmpty(text) || offset < 0 || offset > text.Length)
                return (null, 0, 0);
            var lexer = new HeddleLexer(new AntlrInputStream(text));
            lexer.RemoveErrorListeners();
            try
            {
                for (var token = lexer.NextToken(); token.Type != TokenConstants.EOF; token = lexer.NextToken())
                {
                    if (token.StartIndex > offset)
                        break;
                    if (token.Type != HeddleLexer.ID || lexer.CurrentMode != HeddleLexer.CALL || token.StopIndex + 1 < offset)
                        continue;
                    var name = token.Text.TrimEnd();
                    if (offset - token.StartIndex <= name.Length)
                        return (name, token.StartIndex, name.Length);
                }
            }
            catch (InvalidOperationException)
            {
                // Incomplete lexer modes cannot establish a member identifier.
            }
            return (null, 0, 0);
        }
    }
}
