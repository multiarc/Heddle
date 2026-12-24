using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Strings.Core;

namespace Heddle.Language {
    internal sealed class HeddleMainListener: HeddleParserBaseListener {
        private readonly ParserSettings _settings;
        private readonly Stack<ParseContext> _parserContextStack;

        public ParseContext CurrentParseContext => _parserContextStack.Peek();

        public HeddleMainListener(ParseContext context, ParserSettings settings) {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            if (context == null) throw new ArgumentNullException(nameof(context));
            _parserContextStack = new Stack<ParseContext>();
            _parserContextStack.Push(context);
        }

        public override void EnterDefinition(HeddleParser.DefinitionContext context) {
            if (context == null) throw new ArgumentNullException(nameof(context));
            CurrentParseContext.InDefinition = true;
            CurrentParseContext.DefinitionsBlock.AddNewBlockPosition(CurrentParseContext.GetBlockPosition(context));
            if (CurrentParseContext.ProvideLanguageFeatures)
            {
                CurrentParseContext.AddToken(context.DEF_START(), HeddleTokenType.DefStart);
            }
        }

        public override void ExitDefinition(HeddleParser.DefinitionContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            CurrentParseContext.InDefinition = false;
            if (CurrentParseContext.ProvideLanguageFeatures)
            {
                CurrentParseContext.AddToken(context.DEF_CLOSE(), HeddleTokenType.DefClose);
            }
        }

        public override void EnterDef(HeddleParser.DefContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            CurrentParseContext.CurrentDefenition = CurrentParseContext.CreateDefinition(context, out var chain);
            if (CurrentParseContext.CurrentDefenition == null)
            {
                CurrentParseContext.Errors.Add(
                    "Cannot create definition".ToError(CurrentParseContext.GetBlockPosition(context)));
                return;
            }
            if (CurrentParseContext.ProvideLanguageFeatures)
            {
                var definition = CurrentParseContext.CurrentDefenition;
                // A nonempty body inherits the origin on entry. An empty body keeps this
                // placeholder. Only stamp this declaration, never an inherited caller's base.
                definition.Context.ImportOrigin = CurrentParseContext.ImportOrigin;
                if (CurrentParseContext.ImportOrigin == null)
                {
                    var headers = CurrentParseContext.Navigation.Headers;
                    int nameOffset = context.ID().Symbol.StartIndex;
                    headers.Add((nameOffset, context.ID().GetText().Length,
                        CurrentParseContext.GetAbsoluteBlockPosition(context), null));
                    // Only a same-name replacement inherits the base's region status.
                    bool replacesRegion = definition.FullOverride && definition.BaseDefinition?.IsRegion == true;
                    if (!definition.IsFillCandidate && !definition.IsRegion && !replacesRegion)
                        _settings.ObserveDefinition?.Invoke(nameOffset, definition, null);
                    if (context.def_base() is { } baseClause)
                    {
                        var parent = definition.BaseDefinition;
                        int baseOffset = baseClause.ID().Symbol.StartIndex;
                        if (parent is { IsRegion: false })
                            _settings.ObserveDefinition?.Invoke(baseOffset, parent, null);
                        headers.Add((baseOffset, baseClause.ID().GetText().Length,
                            parent?.Position ?? default, parent?.BodyOrigin));
                        if ((definition.IsFillCandidate || definition.FullOverride && _settings.RegionCompletionOffset == nameOffset) &&
                            _parserContextStack.Skip(1).FirstOrDefault()?.CurrentChain?.Chain is { Count: > 0 } chainItems)
                        {
                            int owner = chainItems[0].Position.StartIndex;
                            if (_settings.RegionCompletionOffset == nameOffset)
                                CurrentParseContext.Navigation.VisibleRegionBases = CurrentParseContext.DefinitionsBlock.Names();
                            var fills = CurrentParseContext.Navigation.RegionReferences;
                            fills.Add((nameOffset, definition.Name.Length, owner));
                            fills.Add((baseOffset, definition.Name.Length, owner));
                        }
                    }
                    foreach (var prop in definition.PropDeclarations)
                    {
                        var position = new BlockPosition(CurrentParseContext.Offset + prop.Position.StartIndex,
                            prop.Position.Length);
                        headers.Add((position.StartIndex, prop.Name.Length, position, null));
                        _settings.ObserveDefinition?.Invoke(position.StartIndex, definition, prop);
                    }
                }
            }
            if (CurrentParseContext.CurrentDefenition.IsFillCandidate)
            {
                return;
            }
            if (CurrentParseContext.CurrentDefenition.BaseDefinition == null)
            {
                if (CurrentParseContext.DefinitionsBlock.TryGet(CurrentParseContext.CurrentDefenition.Name, out var stored))
                {
                    if (stored.IsPublicRegion && CurrentParseContext.CurrentDefenition.IsPublicRegion)
                    {
                        CurrentParseContext.Errors.Add(
                            $"Definition '{EnclosingDefinitionName()}' declares more than one public region named '{CurrentParseContext.CurrentDefenition.Name}'."
                                .ToError(CurrentParseContext.GetBlockPosition(context),
                                    HeddleDiagnosticIds.DuplicateRegionDeclaration));
                        return;
                    }
                    CurrentParseContext.Errors.Add(
                        $"The definition <{CurrentParseContext.CurrentDefenition.Name}> with the same name already exists".ToError(CurrentParseContext.GetBlockPosition(context)));
                    return;
                }
                CurrentParseContext.DefinitionsBlock.Set(CurrentParseContext.CurrentDefenition.Name,
                    CurrentParseContext.CurrentDefenition);
                RecordRegionDeclaration(CurrentParseContext.CurrentDefenition);
            }
            if (chain != null)
            {
                CurrentParseContext.DefaultChains.Add(chain);
            }
        }

        /// <summary>Records a region declaration into the declaring context's
        /// <see cref="ParseContext.DeclaredRegions"/> on the store-success path only, so a rejected duplicate
        /// never lands in the enclosing component's <see cref="DefinitionItem.Regions"/>.</summary>
        private void RecordRegionDeclaration(DefinitionItem definition, bool replacement = false)
        {
            if (!definition.IsRegion)
                return;
            var region = new RegionDeclaration(definition.Name, definition.ModelType, definition.IsPublicRegion,
                definition.Position);
            // The component exposes one slot per region in declaration order. A
            // replacement can narrow its type. Keep both source sites for hover.
            var slots = CurrentParseContext.DeclaredRegions;
            if (replacement)
            {
                int index = slots.FindIndex(slot => slot.Name == definition.Name);
                if (index >= 0)
                    slots[index] = region;
            }
            else
                slots.Add(region);
            if (CurrentParseContext.ProvideLanguageFeatures && CurrentParseContext.ImportOrigin == null)
            {
                int start = CurrentParseContext.Offset + definition.Position.StartIndex;
                CurrentParseContext.Navigation.RegionDeclarations[start] = (EnclosingDefinitionName(), region);
            }
        }

        /// <summary>The name of the enclosing definition being parsed (the component a region belongs to) —
        /// the nearest lower stack context with an in-flight definition; <c>"?"</c> when none.</summary>
        private string EnclosingDefinitionName()
        {
            bool first = true;
            foreach (var context in _parserContextStack)
            {
                if (first) { first = false; continue; }
                if (context.CurrentDefenition != null)
                    return context.CurrentDefenition.Name;
            }

            return "?";
        }

        public override void ExitDef(HeddleParser.DefContext context) {
            if (context == null) throw new ArgumentNullException(nameof(context));
            // Header and prop positions are relative to the declaring body. Its absolute
            // offset belongs to this layer, even for an empty body or a full override.
            if (CurrentParseContext.ProvideLanguageFeatures)
                CurrentParseContext.Navigation.DeclarationOffsets[CurrentParseContext.CurrentDefenition.BodyOrigin] =
                    CurrentParseContext.Offset;
            if (CurrentParseContext.CurrentDefenition.BaseDefinition != null)
            {
                if (!CurrentParseContext.DefinitionsBlock.TryGet(CurrentParseContext.CurrentDefenition.Name, out var definition))
                {
                    CurrentParseContext.DefinitionsBlock.Set(CurrentParseContext.CurrentDefenition.Name,
                        CurrentParseContext.CurrentDefenition);
                    RecordRegionDeclaration(CurrentParseContext.CurrentDefenition);
                }
                else
                {
                    if (CurrentParseContext.InDefintionContext)
                    {
                        if (definition != CurrentParseContext.CurrentDefenition.BaseDefinition)
                        {
                            CurrentParseContext.Errors.Add(
                                $"The definition <{CurrentParseContext.CurrentDefenition.Name}> with the same name already exists".ToError(
                                    CurrentParseContext.GetBlockPosition(context)));
                            return;
                        }
                        if (definition.IsRegion)
                        {
                            CurrentParseContext.CurrentDefenition.IsRegion = true;
                            CurrentParseContext.CurrentDefenition.IsPublicRegion = definition.IsPublicRegion;
                            RecordRegionDeclaration(CurrentParseContext.CurrentDefenition, replacement: true);
                        }
                        CurrentParseContext.DefinitionsBlock.Set(CurrentParseContext.CurrentDefenition.Name,
                            CurrentParseContext.CurrentDefenition);
                    }
                    else
                    {
                        if (definition != CurrentParseContext.CurrentDefenition.BaseDefinition)
                        {
                            CurrentParseContext.Errors.Add(
                                $"The definition <{CurrentParseContext.CurrentDefenition.Name}> with the same name already exists".ToError(
                                    CurrentParseContext.GetBlockPosition(context)));
                            return;
                        }
                        definition.OverrideWith(
                            CurrentParseContext.CurrentDefenition);
                    }
                }
            }
            CurrentParseContext.CurrentDefenition = null;
        }

        public override void EnterMemberHopExpr(HeddleParser.MemberHopExprContext context)
        {
            if (!CurrentParseContext.ProvideLanguageFeatures || CurrentParseContext.ImportOrigin != null)
                return;
            // Keep the entire path across grouping. The compiler supplies the type
            // of a non-path receiver such as an index, function or conditional.
            var target = context.expr();
            var segments = new Stack<string>();
            while (true)
            {
                if (target is HeddleParser.GroupExprContext group)
                    target = group.expr();
                else if (target is HeddleParser.MemberHopExprContext hop)
                {
                    segments.Push(hop.ID().GetText().Trim());
                    target = hop.expr();
                }
                else
                    break;
            }

            bool root = false;
            BlockPosition? expression = null;
            if (target is HeddleParser.PathRootExprContext path)
            {
                root = path.ROOT_REF() != null;
                segments.Push(path.ID().GetText().Trim());
            }
            else if (target is HeddleParser.ThisExprContext)
                segments.Push("this");
            else
                expression = CurrentParseContext.GetAbsoluteBlockPosition(target);
            CurrentParseContext.Navigation.Receivers[context.ID().Symbol.StartIndex] =
                new NavigationSites.MemberReceiver(segments.ToArray(), root, target.Start.StartIndex, expression);
        }

        public override void EnterFunctionCallExpr(HeddleParser.FunctionCallExprContext context)
        {
            if (CurrentParseContext.ProvideLanguageFeatures && CurrentParseContext.ImportOrigin == null &&
                context.ID() is { } id)
                CurrentParseContext.Navigation.Functions.Add(new BlockPosition(id.Symbol.StartIndex, id.GetText().Trim().Length));
        }

        public override void EnterMember_expression(HeddleParser.Member_expressionContext context)
        {
            if (CurrentParseContext.ProvideLanguageFeatures && context.ROOT_REF() == null)
                RecordPropRead(context.ID(0));
        }

        public override void EnterPathRootExpr(HeddleParser.PathRootExprContext context)
        {
            if (CurrentParseContext.ProvideLanguageFeatures && context.ROOT_REF() == null)
                RecordPropRead(context.ID());
        }

        private void RecordPropRead(Antlr4.Runtime.Tree.ITerminalNode id)
        {
            if (id == null || CurrentParseContext.ImportOrigin != null)
                return;
            // A region keeps its enclosing component's props. A caller-supplied
            // fill gets that component only when its owning call is resolved.
            foreach (var context in _parserContextStack)
            {
                // A default output chain is outside the body it calls.
                if (ReferenceEquals(context, CurrentParseContext))
                    continue;
                var owner = context.CurrentDefenition;
                if (owner == null || owner.IsRegion || (owner.FullOverride && owner.BaseDefinition?.IsRegion == true))
                    continue;
                var navigation = CurrentParseContext.Navigation;
                int start = id.Symbol.StartIndex;
                string name = id.GetText().Trim();
                navigation.PropReads.Add(new BlockPosition(start, name.Length));
                if (_settings.ObserveDefinition == null && _settings.ObservePropScope == null)
                    return;
                if (owner.IsFillCandidate)
                {
                    if (!navigation.FillReads.TryGetValue(owner, out var reads))
                        navigation.FillReads[owner] = reads = new List<(string, int)>();
                    reads.Add((name, start));
                    return;
                }
                _settings.ObserveRead(start, name, owner);
                return;
            }
        }

        public override void EnterOutblock(HeddleParser.OutblockContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            CurrentParseContext.CurrentChain = CurrentParseContext.CreateOutputChain(context);
        }

        public override void ExitOutblock(HeddleParser.OutblockContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (_settings.ProbeDirectiveLiterals && CurrentParseContext.CurrentChain.Chain is { Count: > 0 } calls &&
                calls[0].ExtensionName is "model" or "using" && context.subtemplate()?.heddle() is { } directive)
                calls[0].ParameterTemplate = LiteralBody(directive);

            if (CurrentParseContext.ProvideLanguageFeatures && CurrentParseContext.ImportOrigin == null &&
                CurrentParseContext.CurrentChain.Chain is { Count: > 0 } items &&
                items[0].ExtensionName == "partial" && !string.IsNullOrWhiteSpace(items[0].ParameterTemplate) &&
                context.subtemplate()?.heddle() is { } body && LiteralBody(body) is { Length: > 0 } filename)
            {
                // The first call owns the body, even when it consumes a producer to its right.
                // Keep the literal filename separate from parameters and defer shadowing to lookup.
                CurrentParseContext.Navigation.Partials.Add((items[0].Position.StartIndex,
                    CurrentParseContext.GetAbsoluteBlockPosition(body), filename));
            }
            CurrentParseContext.OutputChains.Add(CurrentParseContext.CurrentChain);
            CurrentParseContext.CurrentChain = null;
        }

        private string LiteralBody(HeddleParser.HeddleContext body)
        {
            // Use the parser's raw expansion, including @@. An executable body
            // has no reliable literal value until it runs.
            var name = new System.Text.StringBuilder();
            for (int i = 0; i < body.ChildCount; i++)
            {
                var part = body.GetChild(i);
                if (part is HeddleParser.TextContext)
                    name.Append(part.GetText());
                else if (part is HeddleParser.RawContext raw)
                    name.Append(CurrentParseContext.CreateRawOutputItem(raw).Text);
                else
                    return null;
            }
            return name.ToString().Trim();
        }

        public override void EnterRaw(HeddleParser.RawContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            CurrentParseContext.RawOutputItems.Add(CurrentParseContext.CreateRawOutputItem(context));
        }

        public override void EnterSubtemplate(HeddleParser.SubtemplateContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            var heddleCtx = context.heddle();
            if (heddleCtx?.Stop == null || heddleCtx.Start == null)
                throw new ArgumentException();
            if (heddleCtx.Stop.StopIndex - heddleCtx.Start.StartIndex + 1 > 0)
            {
                var currentContext = CurrentParseContext;
                var newContext = new ParseContext(currentContext, heddleCtx.Start.StartIndex)
                {
                    SourceLength = heddleCtx.Stop.StopIndex - heddleCtx.Start.StartIndex + 1
                };

                var currentOffset = currentContext.Offset;

                //transfer parent skipped tokens inside with offset
                newContext.SkippedTokens.AddRange(currentContext.SkippedTokens
                    .Where(t =>
                    {
                        var startIndex = t.StartIndex + currentOffset;
                        var stopIndex = startIndex + t.Length - 1;

                        return startIndex >= heddleCtx.Start.StartIndex && stopIndex <= heddleCtx.Stop.StopIndex;
                    })
                    .Select(t => new BlockPosition(t.StartIndex + currentOffset - heddleCtx.Start.StartIndex, t.Length)));

                currentContext.AddSubContext(newContext);
                if (!currentContext.InDefintionContext && !currentContext.InDefinition)
                {
                    newContext = newContext.IsolateContextWithTree();
                }
                else {
                    if (currentContext.InDefinition && currentContext.CurrentDefenition != null &&
                        currentContext.CurrentDefenition.FullOverride) {
                        newContext = newContext.IsolateContextWithTree(currentContext.CurrentDefenition.Name);
                    }
                }
                if (newContext.ProvideLanguageFeatures && newContext.ImportOrigin == null)
                    newContext.Navigation.LocalBodies.Add(newContext);
                _parserContextStack.Push(newContext);
            }
        }

        public override void ExitSubtemplate(HeddleParser.SubtemplateContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            var heddleCtx = context.heddle();
            if (heddleCtx?.Stop == null || heddleCtx.Start == null)
                throw new ArgumentException();
            if (heddleCtx.Stop.StopIndex - heddleCtx.Start.StartIndex + 1 > 0)
            {
                if (_parserContextStack.Count <= 1)
                {
                    throw new TemplateParseException("Subtemplate close block appears too early.".ToError(CurrentParseContext.GetAbsoluteBlockPosition(context)));
                }
                var parserContext = _parserContextStack.Pop();
                if (CurrentParseContext.InDefinition)
                {
                    CurrentParseContext.CurrentDefenition.Context = parserContext;
                    // Transfer the body's directly-declared regions (store-success entries only,
                    // declaration order) onto the enclosing component.
                    if (parserContext.DeclaredRegions.Count != 0)
                        CurrentParseContext.CurrentDefenition.Regions = parserContext.DeclaredRegions;
                }
                else
                {
                    var chainItem = CurrentParseContext.CurrentChain.Chain.First();
                    chainItem.Context = parserContext;
                }
            }
        }

        public override void ExitExtension_id(HeddleParser.Extension_idContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (context.GetText() != "import")
                return;

            var call = context.Parent as HeddleParser.CallContext;
            if (call == null)
                return;

            CurrentParseContext.Errors.Add(
                ("'@import' has been removed. Use '@<<{{ path }}' to share definitions and layouts across " +
                 "files, or '@partial(){{ name }}' to embed another template's rendered output inline. " +
                 "See docs/language-reference.md#imports--.")
                .ToError(CurrentParseContext.GetAbsoluteBlockPosition(call),
                    HeddleDiagnosticIds.LegacyImportDirective));
        }

        public override void ExitImport_block(HeddleParser.Import_blockContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));

            // A @<< composition import is only well-defined at document scope: it merges the imported file's
            // definitions into the current document and re-bases the imported file's own output chains to the
            // import position. It re-parses the imported file in its own 0-based coordinate space, so every
            // ParseContext.GetBlockPosition in that parse subtracts the *current* context's offset; when that
            // offset is non-zero the result goes negative and BlockPosition's ctor throws a raw ArgumentException.
            // The load-bearing hazard is therefore CurrentParseContext.Offset != 0, not stack depth:
            //   - in-file nesting (@if/@for body, output block, definition body) pushes a sub-context whose offset
            //     is the body's document position (> 0) — caught by the offset test, and by Count > 1.
            // Chained @<< composition re-parses into a context whose offset is inherited from its parent (0 at the
            // document root, staying 0 all the way down the @<< chain), so a legitimate chained compose has
            // Offset == 0 and is left to compose. Collect a positioned diagnostic and skip the import rather than
            // letting the offset defect throw out of the compile. The Count > 1 disjunct is kept as a belt-and-
            // suspenders guard for any nested scope that might present a zero offset.
            if (CurrentParseContext.Offset != 0 || _parserContextStack.Count > 1)
            {
                CurrentParseContext.Errors.Add(
                    ("A '@<<' composition import must appear at the top level of a document; it cannot be nested " +
                     "inside a subtemplate such as an @if/@for body, an output block, or a definition body. Move the " +
                     "import to the top level.")
                    .ToError(CurrentParseContext.GetAbsoluteBlockPosition(context),
                        HeddleDiagnosticIds.ComposeImportNotTopLevel));
                return;
            }

            var path = string.Concat(context.text().Select(t => t.GetText()));
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (CurrentParseContext.ProvideLanguageFeatures && CurrentParseContext.ImportOrigin == null)
                    CurrentParseContext.Navigation.Imports.Add((CurrentParseContext.GetAbsoluteBlockPosition(context), path));
                var importKey = _settings.ImportIdentity(path);
                var parseState = ImportParseState.Current;
                if (parseState.ActiveImports.Contains(importKey))
                {
                    if (parseState.CycleReportBudget > 0)
                    {
                        parseState.CycleReportBudget--;
                        var chain = string.Join(" -> ", parseState.ActiveImports.Concat(new[] { importKey }));
                        CurrentParseContext.Errors.Add(
                            $"A '@<<' composition import cycle: {chain}. The repeated import is skipped."
                                .ToError(CurrentParseContext.GetAbsoluteBlockPosition(context),
                                    HeddleDiagnosticIds.ComposeImportCycle));
                    }

                    return;
                }

                // Depth, which the cycle check above cannot see: a chain of thousands of distinct files contains no
                // repeat and still parses itself onto the floor, because each import parses in place.
                if (parseState.ActiveImports.Count >= ParserSettings.MaxImportDepth)
                {
                    CurrentParseContext.Errors.Add(
                        ($"'@<<' composition imports nest deeper than {ParserSettings.MaxImportDepth} levels. " +
                         "The import is skipped.")
                        .ToError(CurrentParseContext.GetAbsoluteBlockPosition(context),
                            HeddleDiagnosticIds.TemplateNestedTooDeeply));
                    return;
                }

                // Fan-out, which neither the cycle guard nor the depth guard can see: a document already parsed and
                // popped is parsed again every time it is reached, so a shallow acyclic graph that imports each
                // file twice expands two to the power of its levels.
                if (parseState.ImportExpansionsRemaining <= 0)
                {
                    if (!parseState.FanOutReported)
                    {
                        parseState.FanOutReported = true;
                        CurrentParseContext.Errors.Add(
                            ($"This document expands more than {ParserSettings.MaxImportExpansions} '@<<' " +
                             "composition imports. Every repeat of an import is parsed again, so a file imported " +
                             "from several places multiplies out; the remaining imports are skipped.")
                            .ToError(CurrentParseContext.GetAbsoluteBlockPosition(context),
                                HeddleDiagnosticIds.ComposeImportFanOut));
                    }

                    return;
                }

                parseState.ImportExpansionsRemaining--;

                // An import whose file is not there is an ordinary editing state — a rename in progress, a path being
                // typed — and the read runs inside the tree walk, outside the parser's own guard. Letting it throw
                // took the whole analysis down and published nothing at all, on a document the reader was mid-edit.
                // Any exception, not the disk reader's set: ImportReader is a public seam a host supplies, and the
                // two idiomatic ways to say "no such import" — returning null, and letting a dictionary lookup throw
                // — both escaped a narrower catch and took the parse down, which is the failure this guard exists to
                // stop.
                string document;
                var outerCallback = ImportParseState.EnterHostCallback();
                try
                {
                    document = _settings.ReadImport(path);
                }
                catch (Exception e)
                {
                    CurrentParseContext.Errors.Add(
                        ($"The '@<<' import '{path}' cannot be read: {e.Message} The import is skipped.")
                        .ToError(CurrentParseContext.GetAbsoluteBlockPosition(context),
                            HeddleDiagnosticIds.ComposeImportUnreadable));
                    return;
                }
                finally
                {
                    ImportParseState.ExitHostCallback(outerCallback);
                }

                if (document == null)
                {
                    CurrentParseContext.Errors.Add(
                        ($"The '@<<' import '{path}' cannot be read: the import reader returned no content. " +
                         "The import is skipped.")
                        .ToError(CurrentParseContext.GetAbsoluteBlockPosition(context),
                            HeddleDiagnosticIds.ComposeImportUnreadable));
                    return;
                }

                bool markProvenance = CurrentParseContext.ProvideLanguageFeatures;
                ImportOrigin origin = null;
                int peMark = 0, pwMark = 0;
                if (markProvenance)
                {
                    // Delayed diagnostics can arrive after the parse-time re-anchoring pass.
                    // Give even a clean nested import its caller-visible site from the start.
                    origin = new ImportOrigin(_settings.ResolveImportPath(path),
                        CurrentParseContext.ImportSource?.RootSite ?? CurrentParseContext.GetAbsoluteBlockPosition(context));
                    peMark = CurrentParseContext.Errors.Count;
                    pwMark = CurrentParseContext.Warnings.Count;
                }

                var isolatedContext = CurrentParseContext.IsolateContextWithTree();
                // The imported chains compile into this document and never get one of their own, while
                // their positions stay absolute in the text just read. Every tier marks them, because a
                // position alone no longer tells two imports' sites apart once both expand into one
                // document; only the recording build keeps the text, which is what it slices a refused
                // call's own source out of.
                isolatedContext.ImportSource = new ImportSource(
                    _settings.CaptureImportSource ? document : null,
                    CurrentParseContext.GetAbsoluteBlockPosition(context),
                    CurrentParseContext.ImportSource);
                if (markProvenance)
                    isolatedContext.ImportOrigin = origin;
                isolatedContext.ClearOutputChains();
                isolatedContext.SkippedTokens.Clear();
                parseState.ActiveImports.Add(importKey);
                try
                {
                    DocumentParser.Parse(document, isolatedContext, _settings/*, true*/);
                }
                finally
                {
                    parseState.ActiveImports.RemoveAt(parseState.ActiveImports.Count - 1);
                }
                CurrentParseContext.ReplaceDefaultChains(isolatedContext.DefaultChains);
                CurrentParseContext.DefinitionsBlock.Reset(isolatedContext.DefinitionsBlock.Entries());
                foreach (var isolatedChain in isolatedContext.OutputChains)
                {
                    isolatedChain.BlockPosition = new BlockPosition(CurrentParseContext.GetBlockPosition(context).StartIndex, 0);
                    CurrentParseContext.OutputChains.Add(isolatedChain);
                }

                if (markProvenance)
                {
                    StampImportedRange(CurrentParseContext.Errors, peMark, origin);
                    StampImportedRange(CurrentParseContext.Warnings, pwMark, origin);
                }
            }
            CurrentParseContext.DefinitionsBlock.AddNewBlockPosition(CurrentParseContext.GetBlockPosition(context));
        }

        /// <summary>
        /// Stamps every entry appended after <paramref name="mark"/> with <paramref name="origin"/>.
        /// A null-marker entry (a diagnostic of the imported document itself) takes the shared instance; an entry
        /// already carrying a marker (a nested import's) has only its <see cref="ImportOrigin.Site"/> re-anchored
        /// to this site — the shared instance keeps the deepest <see cref="ImportOrigin.Path"/>.
        /// </summary>
        private static void StampImportedRange<T>(List<T> list, int mark, ImportOrigin origin)
            where T : HeddleCompileError
        {
            for (int i = mark; i < list.Count; i++)
            {
                var existing = list[i].ImportOrigin;
                if (existing == null)
                    list[i].ImportOrigin = origin;
                else if (!ReferenceEquals(existing, origin))
                    existing.Site = origin.Site;
            }
        }

    }
}
