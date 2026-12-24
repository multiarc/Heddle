using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Heddle.Data;
using Heddle.Helpers;
using Heddle.Language;
using Heddle.Precompiled;
using Heddle.Runtime;
using Heddle.Runtime.Expressions;
using Heddle.Strings.Core;

namespace Heddle.LanguageServices
{
    /// <summary>
    /// Drives the engine pipeline (parse → <c>HeddleCompiler.Compile</c> → optional Roslyn) directly and
    /// projects the side channels into an immutable <see cref="DocumentAnalysis"/>. Never uses
    /// <c>HeddleTemplate</c> — the facade wants tokens/errors/warnings/scope map, not the render tree.
    /// </summary>
    internal sealed class DocumentAnalyzer
    {
        private readonly HeddleLanguageServiceOptions _options;

        internal DocumentAnalyzer(HeddleLanguageServiceOptions options)
        {
            _options = options;
        }

        internal DocumentAnalysis Analyze(string path, string text, int version,
            Heddle.Runtime.Expressions.FunctionRegistry functions, CancellationToken cancellationToken,
            Func<string, string> readImport = null, ScopeMapView publishedScopes = null)
        {
            var templateOptions = BuildTemplateOptions(functions);
            // A partial compiles in its own scope. Track the actual C# pass across all child scopes.
            var analysis = new CompileAnalysis { CancellationToken = cancellationToken };
            var compileContext = new CompileContext(templateOptions, (ExType)typeof(object))
            {
                Analysis = analysis
            };
            // Keep a small fingerprint per transitive dependency on published
            // analyses. Repaired requests can reuse custom extension scopes
            // when the texts that produced them are still current.
            var settings = new ParserSettings { RootPath = templateOptions.RootPath };
            var versions = new Dictionary<string, string>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            compileContext.ImportReader = raw =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = settings.ImportIdentity(raw);
                if (readImport != null)
                {
                    analysis.QueryScopesOnly = true;
                    return readImport(path);
                }
                versions[path] = null; // A missing file may have appeared since analysis.
                var source = settings.ReadImport(raw);
                versions[path] = SourceVersion(source);
                return source;
            };
            var parseContext = DocumentParser.Parse(text, compileContext, out var cleanText);
            cancellationToken.ThrowIfCancellationRequested();

            var compileScope = new CompileScope(compileContext);
            try
            {
                // As in HeddleTemplate, only a clean first pass finalizes. Delayed hooks need
                // live extensions in every mode. The engine selects the optional C# pass.
                using var runtimeDocument = HeddleCompiler.Compile(cleanText, compileScope, parseContext, null, text);
                cancellationToken.ThrowIfCancellationRequested();
                if (!analysis.QueryScopesOnly && compileScope.CompileErrors.Count == 0)
                    ContextCompilation.Compile(compileScope);
            }
            catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                compileContext.CompileErrors.Add(new HeddleCompileError
                {
                    Error = (analysis.CSharpTierUsed ? "C# tier compile error: " : "Internal analysis error: ") + e.Message,
                    Position = default
                });
            }

            cancellationToken.ThrowIfCancellationRequested();
            var namespaces = compileScope.CSharpContext.Namespaces;
            var lineMap = new LineMap(text);
            var diagnostics = ProjectDiagnostics(compileContext, parseContext);
            var definitions = ProjectDefinitions(parseContext, path, namespaces);
            var references = new Dictionary<int, DeclarationSite>();
            var scopes = new ScopeMapView(compileContext.ScopeMap, compileContext.RootScopeType,
                ProjectBodySpansAndCalls(parseContext, text.Length, references));
            var navigation = parseContext.Navigation;
            var imports = navigation.Imports.Select(link => BuildLink(ImportLinkKind.Import, link.Span, link.Path))
                .Concat(navigation.Partials
                    .Where(p => references.TryGetValue(p.Owner, out var owner) && owner.Span.Length == 0)
                    .Select(p => BuildLink(ImportLinkKind.Partial, p.Body, p.Path)))
                .OrderBy(link => link.Offset).ToList();

            return new DocumentAnalysis(path, version, text, lineMap,
                parseContext.Tokens.ToList(), parseContext.SkippedTokens.ToList(),
                diagnostics, definitions, imports, navigation, references, publishedScopes ?? scopes,
                analysis.CSharpTierUsed, namespaces?.ToArray(), versions);
        }

        internal static bool ImportsUnchanged(DocumentAnalysis analysis, Func<string, string> read)
        {
            if (analysis.ImportVersions is not { Count: > 0 } versions)
                return false;
            foreach (var import in versions)
                if (read(import.Key) is not { } text || SourceVersion(text) != import.Value)
                    return false;
            return true;
        }

        private static string SourceVersion(string text) => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan())));

        // Request-local syntax only. A changed import can move a declaration or alter region
        // visibility without changing the caller. Never run extensions or publish this snapshot.
        internal static DocumentAnalysis Rebind(DocumentAnalysis caller, string text, HeddleLanguageServiceOptions options,
            Func<string, string> readOpenText, out IReadOnlyDictionary<string, string> sources,
            Action<int, DefinitionItem, PropDeclaration> observeDefinition = null, int? regionCompletionOffset = null,
            Action<OutputItem, DefinitionItem, IEnumerable<DefinitionItem>> observeCall = null,
            Action<int, DefinitionItem> observePropScope = null, Action<ParseContext> observeParse = null)
        {
            var files = new Dictionary<string, string>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            sources = files;
            var settings = new ParserSettings
            {
                RootPath = string.IsNullOrEmpty(options.RootPath) ? AppContext.BaseDirectory : options.RootPath,
                ProvideLanguageFeatures = true,
                ObserveDefinition = observeDefinition,
                ObservePropScope = observePropScope,
                RegionCompletionOffset = regionCompletionOffset
            };
            settings.ImportReader = raw =>
            {
                var path = settings.ImportIdentity(raw);
                if (!files.TryGetValue(path, out var contents))
                {
                    contents = readOpenText(path) ?? (File.Exists(path) ? File.ReadAllText(path) : null);
                    files[path] = contents;
                }
                return contents;
            };
            var parsed = DocumentParser.Parse(text, settings, out _);
            var references = new Dictionary<int, DeclarationSite>();
            ProjectBodySpansAndCalls(parsed, text.Length, references, settings, observeCall);
            observeParse?.Invoke(parsed);
            return new DocumentAnalysis(caller.Path, caller.Version, text,
                ReferenceEquals(text, caller.Text) ? caller.Lines : new LineMap(text),
                Array.Empty<HeddleToken>(), parsed.SkippedTokens.ToList(), Array.Empty<HeddleDiagnostic>(),
                Array.Empty<DefinitionInfo>(), Array.Empty<ImportLink>(), parsed.Navigation, references,
                new ScopeMapView(null), false, caller.Namespaces);
        }

        /// <summary>Collect call locations and body spans in one traversal of the local parse contexts.
        /// An unclosed body extends to the end of the text.</summary>
        private static List<KeyValuePair<int, int>> ProjectBodySpansAndCalls(ParseContext root, int textLength,
            Dictionary<int, DeclarationSite> references, ParserSettings settings = null,
            Action<OutputItem, DefinitionItem, IEnumerable<DefinitionItem>> observeCall = null)
        {
            var spans = new List<KeyValuePair<int, int>>();
            var fills = new Dictionary<ParseContext, FillScope>();
            // The listener visits each source body once, parent before child. The final
            // registry can instead point to copies made by later composition imports.
            foreach (var context in root.Navigation.LocalBodies.Prepend(root))
            {
                int open = -1;
                foreach (var token in context.Tokens)
                {
                    if (token.HeddleTokenType == HeddleTokenType.SubStart)
                    {
                        if (open >= 0)
                            spans.Add(new KeyValuePair<int, int>(open, textLength));
                        open = token.Position.StartIndex;
                    }
                    else if (token.HeddleTokenType == HeddleTokenType.SubClose && open >= 0)
                    {
                        int close = token.Position.StartIndex;
                        spans.Add(new KeyValuePair<int, int>(open, close < open ? textLength : close));
                        open = -1;
                    }
                }

                if (open >= 0)
                    spans.Add(new KeyValuePair<int, int>(open, textLength));

                fills.TryGetValue(context.OriginIdentity, out var ambient);
                AddChains(context.OutputChains, ambient, isDefault: false);
                AddChains(context.DefaultChains, ambient, isDefault: true);
            }

            foreach (var header in root.Navigation.Headers)
                references.TryAdd(header.Offset, (header.Owner == null
                    ? new DeclarationSite(header.Target, null, IsDeclaration: header.Target.Length != 0)
                    : Site(header.Owner, header.Target)) with { ReferenceLength = header.Length });

            return spans;

            void AddChains(List<OutputChain> chains, FillScope ambient, bool isDefault)
            {
                foreach (var chain in chains)
                {
                    // Imports splice chains into the caller, but keep offsets in the imported text.
                    if (chain?.Chain != null && chain.ImportSource == null)
                        AddCalls(chain.Chain, chain.Context, ambient, isDefault);
                }
            }

            void AddCalls(List<OutputItem> items, ParseContext scope, FillScope ambient, bool isDefault)
            {
                foreach (var item in items)
                {
                    var parameter = item.CallParameter;
                    if (parameter.ChainParameter != null)
                        AddCalls(parameter.ChainParameter, scope, ambient, isDefault);
                    // Use the same chain snapshot as CompileItem. A later override or a
                    // same-named definition in another body must not change this binding.
                    var definition = RegionFillScope.Resolve(ambient?.Active, scope, item.ExtensionName);
                    observeCall?.Invoke(item, definition, RegionFillScope.VisibleDefinitions(ambient?.Active, scope));
                    if (item.Context != null)
                    {
                        // The caller's content inherits its ambient region bindings, including
                        // inside nested branches. Each matched fill body gets its own scope.
                        if (ambient != null)
                            fills[item.Context.OriginIdentity] = ambient;
                        if (definition is { IsRegion: false } && item.Context.RegionFillCandidates.Count != 0)
                            BindFills(definition, item, fills, references, root.Navigation, settings);
                    }
                    if (item.ExtensionName.Length != 0 && !item.IsDefaultChainSelfCall)
                    {
                        if (definition is { IsRegion: false })
                            settings?.ObserveDefinition?.Invoke(item.Position.StartIndex, definition, null);
                        var target = definition == null ? default
                            : ambient?.Active.IsFill(definition) == true
                                ? new DeclarationSite(definition.Position, null)
                                : Site(definition.BodyOrigin, definition.Position);
                        if (ambient != null && definition is { IsPublicRegion: true })
                            root.Navigation.RegionReferences.Add((item.Position.StartIndex, item.ExtensionName.Length, ambient.Owner));
                        references[item.Position.StartIndex] = target with
                        {
                            IsCall = true,
                            ReferenceLength = item.ExtensionName.Length,
                            IsDefaultChain = isDefault,
                            Regions = definition?.Regions
                        };
                    }
                    if (parameter.PropArguments != null)
                        foreach (var arg in parameter.PropArguments)
                            references[arg.Position.StartIndex] = PropSite(definition, arg.Name, arg.Position.StartIndex) with
                                { ReferenceLength = arg.Name.Length, IsDefaultChain = isDefault };
                }
            }

            DeclarationSite PropSite(DefinitionItem definition, string name, int start)
            {
                for (var d = definition; d != null; d = d.BaseDefinition)
                    foreach (var prop in d.PropDeclarations)
                        if (prop.Name == name)
                        {
                            settings?.ObserveDefinition?.Invoke(start, d, prop);
                            return Site(d.BodyOrigin, prop.Position);
                        }
                return default;
            }

            DeclarationSite Site(ParseContext body, BlockPosition position)
            {
                return root.Navigation.DeclarationOffsets.TryGetValue(body, out int owner)
                    ? new DeclarationSite(new BlockPosition(owner + position.StartIndex, position.Length), body.ImportOrigin?.Path)
                    : default;
            }
        }

        private sealed record FillScope(int Owner, DefinitionItem Self, RegionFillScope Initial)
        {
            // Uncalled fills remain editable with their own name rebound to the default.
            public RegionFillScope Entered { get; set; }
            public RegionFillScope Active => Entered ??= Initial.ForRegionBody(Self);
        }

        private static void BindFills(DefinitionItem component, OutputItem call,
            Dictionary<ParseContext, FillScope> scopes, Dictionary<int, DeclarationSite> references, NavigationSites navigation,
            ParserSettings settings)
        {
            var caller = call.Context;
            var siblings = new Dictionary<string, DefinitionItem>(StringComparer.Ordinal);
            var initial = new RegionFillScope(component, siblings);
            RegionFillResolver.Resolve(caller.RegionFillCandidates, caller.OriginIdentity,
                (string name, out bool isPublic) =>
                {
                    var region = component.Regions.LastOrDefault(r => r.Name == name);
                    isPublic = region?.IsPublic == true;
                    return region != null;
                }, component, (candidate, verdict, fill) =>
                {
                    if (verdict != RegionFillVerdict.Matched)
                        return;
                    siblings[fill.Name] = fill;
                    if (settings != null && navigation.FillReads.TryGetValue(candidate.Item, out var reads))
                        foreach (var read in reads)
                            settings.ObserveRead(read.Offset, read.Name, component);
                    // The local replacement and calls reaching it share a source span
                    // and a possibly narrower type. The default retains its own span.
                    navigation.RegionDeclarations[fill.Position.StartIndex] = (component.Name,
                        new RegionDeclaration(fill.Name, fill.ModelType, fill.IsPublicRegion, fill.Position));
                    var scope = new FillScope(call.Position.StartIndex, fill, initial);
                    scopes[fill.Context.OriginIdentity] = scope;
                    if (candidate.BaseNameOffset >= 0)
                    {
                        var region = fill.BaseDefinition.Position;
                        var span = new BlockPosition(component.Context.Offset + region.StartIndex, region.Length);
                        references[candidate.BaseNameOffset] = new DeclarationSite(span,
                            component.Context.ImportOrigin?.Path, ReferenceLength: fill.Name.Length);
                    }
                });
            if (siblings.Count > 1)
                BindSiblingCalls(component.Context, initial, scopes);
        }

        // A return call through another fill keeps the earlier self-rebindings. Follow
        // only region edges and inline bodies, once per source body, without rendering.
        // A stack preserves first-entry order and bounds cycles by parsed body identity.
        private static void BindSiblingCalls(ParseContext component, RegionFillScope initial,
            Dictionary<ParseContext, FillScope> scopes)
        {
            var pending = new Stack<(ParseContext Body, RegionFillScope Scope, DefinitionItem Region)>();
            var seen = new HashSet<ParseContext>();
            pending.Push((component, initial, null));
            while (pending.TryPop(out var step))
            {
                var origin = step.Body.OriginIdentity;
                if (!seen.Add(origin))
                    continue;
                var scope = step.Region == null ? step.Scope : step.Scope.ForRegionBody(step.Region);
                if (scopes.TryGetValue(origin, out var fill) && ReferenceEquals(fill.Initial, initial))
                    fill.Entered = scope;

                // Push in reverse compilation order. A chain consumes its rightmost producer first.
                PushChains(step.Body.DefaultChains, scope);
                PushChains(step.Body.OutputChains, scope);
            }

            void PushChains(List<OutputChain> chains, RegionFillScope scope)
            {
                for (int i = chains.Count - 1; i >= 0; i--)
                    PushItems(chains[i].Chain, chains[i].Context, scope);
            }

            void PushItems(List<OutputItem> items, ParseContext lexical, RegionFillScope scope)
            {
                foreach (var item in items)
                {
                    var target = RegionFillScope.Resolve(scope, lexical, item.ExtensionName);
                    if (target is { IsRegion: true } && !seen.Contains(target.BodyOrigin))
                        pending.Push((target.Context, scope, target));
                    if (item.Context != null)
                        pending.Push((item.Context, scope, null));
                    if (item.CallParameter.ChainParameter != null)
                        PushItems(item.CallParameter.ChainParameter, lexical, scope);
                }
            }
        }

        /// <summary>Projects workspace options to engine options. Every analysis-applicable option is carried; the
        /// editor compiles under the same options as the build. <c>ProvideLanguageFeatures</c> is hardwired as
        /// the analyzer's operating mode, not a workspace choice.</summary>
        private TemplateOptions BuildTemplateOptions(Heddle.Runtime.Expressions.FunctionRegistry functions)
        {
            return new TemplateOptions
            {
                ProvideLanguageFeatures = true,
                RootPath = string.IsNullOrEmpty(_options?.RootPath)
                    ? AppContext.BaseDirectory
                    : _options.RootPath,
                OutputProfile = _options?.OutputProfile ?? HeddleBuildOptions.DefaultOutputProfile,
                ExpressionMode = _options?.ExpressionMode ?? HeddleBuildOptions.DefaultExpressionMode,
                FileNamePostfix = _options?.FileNamePostfix ?? string.Empty,
                TrimDirectiveLines = _options?.TrimDirectiveLines ?? HeddleBuildOptions.DefaultTrimDirectiveLines,
                MaxRecursionCount = _options?.MaxRecursionCount ?? HeddleBuildOptions.DefaultMaxRecursionCount,
                Functions = functions
            };
        }

        /// <summary>Uses shared projection, then re-anchors import-origin entries to zero-width at the import site
        /// with path-prefixed messages. Channel selection and deduplication follow shared rules with build tier.</summary>
        private IReadOnlyList<HeddleDiagnostic> ProjectDiagnostics(CompileContext compileContext,
            ParseContext parseContext)
        {
            var result = new List<HeddleDiagnostic>();
            foreach (var entry in HeddleDiagnosticProjection.Drain(compileContext, parseContext))
            {
                var severity = entry.IsWarning
                    ? HeddleDiagnosticSeverity.Warning
                    : HeddleDiagnosticSeverity.Error;
                int offset = entry.Offset;
                int length = entry.Length;
                string message = entry.Message;
                string importedFrom = null;

                var origin = entry.ImportOrigin;
                if (origin != null)
                {
                    importedFrom = RenderPath(origin.Path);
                    offset = origin.Site.StartIndex;
                    length = 0;
                    message = $"imported '{importedFrom}': {entry.Message}";
                }

                result.Add(new HeddleDiagnostic(entry.Id, message, entry.Fix, severity, offset, length,
                    importedFrom));
            }

            return result;
        }

        private IReadOnlyList<DefinitionInfo> ProjectDefinitions(ParseContext parseContext, string analyzedPath,
            ICollection<string> namespaces)
        {
            var result = new List<DefinitionInfo>();
            foreach (var pair in parseContext.DefinitionsBlock.Definitions)
            {
                var definition = pair.Value;
                var sourcePath = definition.Context?.ImportOrigin?.Path ?? analyzedPath;
                var modelTypeName = definition.ModelType;
                ExType modelType = ResolveType(modelTypeName, namespaces);
                bool isPinned = modelType != null && !modelType.IsDynamic && modelType.Type != typeof(object);
                var props = FlattenProps(definition, namespaces, analyzedPath);
                var slotTypeName = FirstSlotType(definition);
                var regions = ProjectRegions(definition, namespaces);
                result.Add(new DefinitionInfo(definition.Name, sourcePath,
                    definition.Position.StartIndex, definition.Position.Length,
                    modelTypeName, isPinned ? modelType : null, isPinned, props, slotTypeName,
                    definition.BaseDefinition?.Name, regions));
            }

            return result;
        }

        private IReadOnlyList<PropInfo> FlattenProps(DefinitionItem definition, ICollection<string> namespaces,
            string analyzedPath)
        {
            // Inheritance flattening: the most-derived declaration of each prop name wins.
            var byName = new Dictionary<string, PropInfo>(StringComparer.Ordinal);
            for (var d = definition; d != null; d = d.BaseDefinition)
            {
                foreach (var declaration in d.PropDeclarations)
                {
                    if (byName.ContainsKey(declaration.Name))
                        continue;
                    var type = ResolveType(declaration.TypeName, namespaces);
                    byName[declaration.Name] = new PropInfo(declaration.Name, declaration.TypeName, type,
                        !declaration.HasDefault, declaration.DefaultValue,
                        declaration.Position.StartIndex, declaration.Position.Length,
                        d.Name, d.Context?.ImportOrigin?.Path ?? analyzedPath);
                }
            }

            return byName.Values.ToList();
        }

        /// <summary>Projects the parse-model region declarations — the LSP reads the parse model,
        /// it does not reimplement the region table.</summary>
        private IReadOnlyList<RegionInfo> ProjectRegions(DefinitionItem definition, ICollection<string> namespaces)
        {
            if (definition.Regions == null || definition.Regions.Count == 0)
                return Array.Empty<RegionInfo>();
            var result = new List<RegionInfo>(definition.Regions.Count);
            foreach (var region in definition.Regions)
            {
                result.Add(new RegionInfo(region.Name, region.IsPublic, region.TypeName,
                    ResolveType(region.TypeName, namespaces),
                    definition.Context.Offset + region.Position.StartIndex, region.Position.Length));
            }

            return result;
        }

        private static string FirstSlotType(DefinitionItem definition)
        {
            for (var d = definition; d != null; d = d.BaseDefinition)
            {
                if (!string.IsNullOrEmpty(d.SlotTypeName))
                    return d.SlotTypeName;
            }

            return null;
        }

        // Imported props can change the static type of an index, conditional or
        // function result without changing the caller. Rebind the expression only.
        internal static IReadOnlyList<ExType> LiveReceiverTypes(DocumentAnalysis analysis, int offset,
            BlockPosition target, HeddleLanguageServiceOptions options, Func<string, string> readOpenText,
            FunctionRegistry functions)
        {
            using var scope = new CompileScope(new CompileContext(new TemplateOptions { Functions = functions },
                analysis.Scopes.RootType));
            foreach (var ns in analysis.Namespaces ?? Array.Empty<string>())
                scope.Namespaces.Add(ns);
            var types = new List<ExType>();
            Rebind(analysis, analysis.Text, options, readOpenText, out _,
                observePropScope: (position, owner) =>
                {
                    if (position >= target.StartIndex && position - target.StartIndex < target.Length &&
                        scope.CompileContext.ActivePropLayout == null)
                        scope.CompileContext.ActivePropLayout = PropLayout.Resolve(owner, scope);
                },
                observeParse: parsed =>
                {
                    if (!parsed.Navigation.ReceiverExpressions.TryGetValue(offset, out var expression))
                        return;
                    foreach (var model in analysis.Scopes.GetModelTypesAt(offset).DefaultIfEmpty(ExType.Dynamic))
                    {
                        scope.ScopeType = model;
                        types.Add(NativeExpressionCompiler.InferType(expression, scope, parsed));
                    }
                });
            return types;
        }

        internal static ExType ResolveType(string name, ICollection<string> namespaces)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "object")
                return null;
            if (name == "dynamic")
                return ExType.Dynamic;
            try
            {
                var resolved = ReflectionHelper.ResolveType(name, namespaces ?? Array.Empty<string>());
                return resolved != null ? new ExType(resolved) : null;
            }
            catch
            {
                return null;
            }
        }

        private ImportLink BuildLink(ImportLinkKind kind, BlockPosition span, string raw)
        {
            string resolved = null;
            try
            {
                var root = string.IsNullOrEmpty(_options?.RootPath) ? AppContext.BaseDirectory : _options.RootPath;
                var candidate = kind == ImportLinkKind.Partial
                    ? Path.Combine(root, raw + (_options?.FileNamePostfix ?? string.Empty))
                    : Path.Combine(root, raw);
                if (File.Exists(candidate))
                    resolved = candidate;
            }
            catch
            {
                // ignore malformed paths — ResolvedPath stays null
            }

            return new ImportLink(kind, span.StartIndex, span.Length, raw, resolved);
        }

        private string RenderPath(string path) => RenderPath(path, _options?.RootPath);

        /// <summary>
        /// The display spelling of an import/partial origin: the template key it would have under
        /// <paramref name="root"/>, or the absolute path in <c>/</c> form when it has none. Uses
        /// <see cref="TemplateKey.TryMakeRelative"/> to avoid a prefix-strip bug where <c>StartsWith</c> matched
        /// sibling directories (<c>/root</c> vs <c>/rootx/a</c>). Paths outside root show absolute with backslashes
        /// normalized to forward slashes.
        /// </summary>
        internal static string RenderPath(string path, string root)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            if (!string.IsNullOrEmpty(root))
            {
                try
                {
                    if (TemplateKey.TryMakeRelative(Path.GetFullPath(path), Path.GetFullPath(root), out var key))
                        return key;
                }
                catch
                {
                    // malformed path or root — fall through to absolute
                }
            }

            return path.Replace('\\', '/');
        }
    }
}
