using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Heddle.Data;
using Heddle.Helpers;
using Heddle.Language;
using Heddle.Runtime;
using Heddle.Runtime.Expressions;

namespace Heddle.LanguageServices.Completion
{
    /// <summary>
    /// Builds completion items from the analysis. Never guesses when types are unknown.
    /// </summary>
    internal static class CompletionProvider
    {
        private static readonly string[] Keywords = { "this", "true", "false", "null" };

        internal static CompletionResult GetCompletions(DocumentAnalysis analysis, int offset,
            FunctionRegistry functions, HeddleLanguageServiceOptions options, Func<string, string> readOpenText,
            Action<string> log = null, RegionEdit? regionEdit = null)
        {
            var context = ContextDetector.Detect(analysis, offset);
            var registry = options.ExpressionMode == ExpressionMode.MemberPathsOnly ? null : functions ?? FunctionRegistry.Default;

            switch (context.Kind)
            {
                case CompletionContextKind.CallableNames:
                    return new CompletionResult(CallableNames(Array.Empty<DefinitionItem>(), registry));

                case CompletionContextKind.ExpressionPosition:
                {
                    var items = new List<CompletionItem>();
                    var props = PropsAt(analysis, offset, options, readOpenText);
                    foreach (var prop in props)
                        items.Add(new CompletionItem(prop.Name, CompletionItemKind.Property, prop.TypeName, prop.Name));
                    items.AddRange(Members(analysis.Scopes.GetModelTypesAt(offset), log)
                        .Where(item => !props.Any(p => p.Name == item.Label)));
                    if (registry == null)
                        return new CompletionResult(items);
                    items.AddRange(FunctionItems(registry));
                    foreach (var keyword in Keywords)
                        items.Add(new CompletionItem(keyword, CompletionItemKind.Keyword, null, keyword));
                    return new CompletionResult(items);
                }

                case CompletionContextKind.RootMembers:
                {
                    var root = analysis.Scopes.RootType;
                    var types = root != null ? new List<ExType> { root } : new List<ExType>();
                    return new CompletionResult(Members(types, log));
                }

                case CompletionContextKind.MemberOfPrefix:
                {
                    var resolved = ResolvePath(analysis, offset, context.Prefix, context.RootReference,
                        context.CallOffset, options, readOpenText, functions);
                    return new CompletionResult(Members(resolved, log));
                }

                case CompletionContextKind.RegionOverride:
                {
                    // A later full override can change visibility without changing the callee's name.
                    if (!analysis.References.TryGetValue(context.CallOffset, out var callee) || callee.Regions == null)
                        return CompletionResult.Empty;
                    if (regionEdit is not { } edit) return CompletionResult.Empty;
                    var regionItems = new List<CompletionItem>();
                    foreach (var region in callee.Regions)
                    {
                        // A visible lexical base would turn <name:name> into an
                        // ordinary override, so it cannot be offered as a fill.
                        if (!region.IsPublic || analysis.VisibleRegionBases?.Contains(region.Name) == true)
                            continue;
                        var detail = string.IsNullOrEmpty(region.TypeName) || region.TypeName == "object"
                            ? "region"
                            : $"region :: {region.TypeName}";
                        regionItems.Add(new CompletionItem(region.Name, CompletionItemKind.Definition, detail,
                            edit.BaseStart.HasValue ? region.Name : region.Name + ":" + region.Name)
                            { RegionEdit = edit, Replacement = new CompletionRange(edit.Start, edit.Length) });
                    }

                    return new CompletionResult(regionItems);
                }

                default:
                    return CompletionResult.Empty;
            }
        }

        // Bind a temporary call or argument in the current import composition. The
        // parser identifies its owner, including a local definition or a nested chain.
        // Fall through to normal model completion if the marker is not a definition prop.
        internal static CompletionResult CompleteCall(DocumentAnalysis analysis, int offset,
            HeddleLanguageServiceOptions options, Func<string, string> readOpenText, FunctionRegistry functions,
            out Cursor cursor)
        {
            var text = CompletionText.Repair(analysis.Text, offset, true, out cursor);
            var (start, _, callable, hasColon, _) = cursor;
            if (text == null || (!callable && options.ExpressionMode == ExpressionMode.MemberPathsOnly))
                return null;
            CompletionResult result = null;
            DocumentAnalyzer.Rebind(analysis, text, options, readOpenText, out _, observeCall: (item, definition, visible) =>
            {
                if (callable)
                {
                    if (item.Position.StartIndex == start && item.ExtensionName == CompletionText.Placeholder)
                        result = new CompletionResult(CallableNames(visible,
                            options.ExpressionMode == ExpressionMode.MemberPathsOnly ? null : functions ?? FunctionRegistry.Default));
                    return;
                }
                var arguments = item.CallParameter.PropArguments;
                if (definition == null || arguments == null ||
                    !arguments.Any(a => a.Position.StartIndex == start && a.Name == CompletionText.Placeholder))
                    return;

                var props = HoverProvider.VisibleProps(definition).ToList();
                if (props.Count == 0)
                    return;
                var passed = new HashSet<string>(arguments.Where(a => a.Position.StartIndex != start).Select(a => a.Name));
                var items = new List<CompletionItem>();
                foreach (var prop in props)
                {
                    if (passed.Contains(prop.Name))
                        continue;
                    var detail = prop.HasDefault
                        ? $"{prop.TypeName} = {FormatDefault(prop.DefaultValue)}"
                        : $"{prop.TypeName} (required)";
                    items.Add(new CompletionItem(prop.Name, CompletionItemKind.Prop, detail, hasColon ? prop.Name : prop.Name + ": "));
                }
                result = new CompletionResult(items);
            });
            return result;
        }

        private static IReadOnlyList<CompletionItem> CallableNames(IEnumerable<DefinitionItem> definitions, FunctionRegistry registry)
        {
            var items = new List<CompletionItem>();
            // The compiler tries definitions, then extensions, then functions.
            // Keep only the reachable target for each case-sensitive call name.
            var bound = new HashSet<string>(StringComparer.Ordinal);
            foreach (var definition in definitions)
            {
                if (!bound.Add(definition.Name))
                    continue;
                var detail = HoverProvider.DefinitionSignature(definition);
                items.Add(new CompletionItem(definition.Name, CompletionItemKind.Definition, detail, definition.Name));
            }

            foreach (var name in TemplateFactory.RegisteredNames().OrderBy(n => n, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(name) || !bound.Add(name))
                    continue;
                items.Add(new CompletionItem(name, CompletionItemKind.Extension, "extension", name));
            }

            if (registry != null)
                items.AddRange(FunctionItems(registry).Where(item => !bound.Contains(item.Label)));
            return items;
        }

        private static IEnumerable<CompletionItem> FunctionItems(FunctionRegistry registry)
        {
            foreach (var group in registry.EnumerateOverloads().GroupBy(o => o.Name).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var overloads = group.ToList();
                var signature = FormatSignature(overloads[0]);
                var detail = overloads.Count > 1 ? $"{signature} + {overloads.Count - 1} overloads" : signature;
                yield return new CompletionItem(group.Key, CompletionItemKind.Function, detail, group.Key);
            }
        }

        /// <summary>The members of <paramref name="type"/> a template can read and this process can type. A
        /// member whose type cannot load here — the workspace was built against something the server does not
        /// have — is left out and said so, rather than failing the request.</summary>
        internal static List<PropertyInfo> LoadableProperties(Type type, Action<string> log)
        {
            var properties = new List<PropertyInfo>();
            try
            {
                foreach (var property in MemberPathResolver.GetVisibleProperties(type))
                {
                    try
                    {
                        if (property.PropertyType != null)
                            properties.Add(property);
                    }
                    catch (Exception e) when (WorkspaceReflection.IsLoadFault(e))
                    {
                        log?.Invoke("Member '" + type.FullName + "." + property.Name + "' is not offered: " +
                            WorkspaceReflection.Describe(e));
                    }
                }
            }
            catch (Exception e) when (WorkspaceReflection.IsLoadFault(e))
            {
                log?.Invoke("Members of '" + type.FullName + "' could not be read: " + WorkspaceReflection.Describe(e));
            }

            return properties;
        }

        private static IReadOnlyList<CompletionItem> Members(IReadOnlyList<ExType> types, Action<string> log)
        {
            if (types == null || types.Count == 0)
                return Array.Empty<CompletionItem>();
            if (types.Any(t => t == null || t.IsDynamic))
                return Array.Empty<CompletionItem>();

            // Name-based intersection across the recorded call-site types.
            Dictionary<string, List<PropertyInfo>> byName = null;
            foreach (var type in types)
            {
                var here = LoadableProperties(type.Type, log)
                    .GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First());
                if (byName == null)
                {
                    byName = here.ToDictionary(kv => kv.Key, kv => new List<PropertyInfo> { kv.Value });
                }
                else
                {
                    foreach (var key in byName.Keys.ToList())
                    {
                        if (here.TryGetValue(key, out var prop))
                            byName[key].Add(prop);
                        else
                            byName.Remove(key); // missing at this site — excluded
                    }
                }
            }

            var items = new List<CompletionItem>();
            foreach (var pair in byName.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var distinctTypes = pair.Value.Select(p => new ExType(p.PropertyType).ToString()).Distinct().ToList();
                var detail = distinctTypes.Count == 1 ? distinctTypes[0] : "varies by call site";
                items.Add(new CompletionItem(pair.Key, CompletionItemKind.Property, detail, pair.Key));
            }

            return items;
        }

        private static IReadOnlyList<PropDeclaration> PropsAt(DocumentAnalysis analysis, int start,
            HeddleLanguageServiceOptions options, Func<string, string> readOpenText)
        {
            IReadOnlyList<PropDeclaration> props = Array.Empty<PropDeclaration>();
            if (analysis.PropReads.Any(p => p.StartIndex == start))
                DocumentAnalyzer.Rebind(analysis, analysis.Text, options, readOpenText, out _,
                    observePropScope: (position, owner) =>
                    {
                        if (position == start)
                            props = HoverProvider.VisibleProps(owner).ToList();
                    });
            return props;
        }

        internal static IReadOnlyList<ExType> ResolvePath(DocumentAnalysis analysis, int offset, string[] segments, bool root,
            int start, HeddleLanguageServiceOptions options, Func<string, string> readOpenText, FunctionRegistry functions)
        {
            if (analysis.Receivers.TryGetValue(offset, out var receiver))
            {
                segments = receiver.Path;
                if (receiver.Target is { } target)
                {
                    if (options.ExpressionMode == ExpressionMode.MemberPathsOnly)
                        return Array.Empty<ExType>();
                    // Rebind for every model, including failures, so an unrelated
                    // import cannot change the call-site intersection.
                    var types = DocumentAnalyzer.LiveReceiverTypes(analysis, offset, target, options, readOpenText, functions);
                    return types.Select(type => ResolvePrefix(type, segments)).ToArray();
                }
                start = receiver.Start;
                root = receiver.Root;
            }
            if (segments.Length == 0)
                return Array.Empty<ExType>();
            if (root)
                return new[] { ResolvePrefix(analysis.Scopes.RootType, segments) };
            if (segments[0] != "this")
            {
                var prop = PropsAt(analysis, start, options, readOpenText).FirstOrDefault(p => p.Name == segments[0]);
                if (prop != null)
                {
                    var type = DocumentAnalyzer.ResolveType(prop.TypeName, analysis.Namespaces);
                    return new[] { ResolvePrefix(type, segments.Skip(1).ToArray()) };
                }
            }
            else
                segments = segments.Skip(1).ToArray();
            return analysis.Scopes.GetModelTypesAt(offset)
                .Select(type => ResolvePrefix(type, segments)).ToArray();
        }

        private static ExType ResolvePrefix(ExType baseType, string[] segments)
        {
            if (baseType == null || segments == null || segments.Length == 0)
                return baseType;
            try
            {
                var resolution = MemberPathResolver.TryResolve(baseType, segments);
                if (resolution.Kind == MemberPathResolutionKind.Resolved)
                    return resolution.ResultType;
            }
            catch (Exception e) when (WorkspaceReflection.IsLoadFault(e))
            {
                // A hop typed with something this process cannot load: unknown, so nothing is offered.
            }

            return null;
        }

        internal static string FormatSignature((string Name, MethodInfo Method, Type[] ParameterTypes, Type ReturnType) o)
        {
            var ret = Friendly(o.ReturnType);
            var pars = string.Join(", ", o.ParameterTypes.Select(Friendly));
            return $"{ret} {o.Name}({pars})";
        }

        /// <summary>Display name for a type: shared alias table with <see cref="ExType"/> fallback.</summary>
        internal static string Friendly(Type type)
        {
            if (type == null || type == typeof(void)) return "void";
            return CSharpTypeNames.TryGetDisplayName(type, out var name) ? name : new ExType(type).ToString();
        }

        private static string FormatDefault(object value)
        {
            if (value == null) return "null";
            if (value is string s) return "\"" + s + "\"";
            if (value is bool b) return b ? "true" : "false";
            return value.ToString();
        }
    }
}
