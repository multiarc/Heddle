using System;
using System.Collections.Generic;
using Heddle.Data;
using Heddle.Helpers;
using Heddle.Language;
using Heddle.Strings.Core;

namespace Heddle.Runtime.Expressions
{
    /// <summary>One resolved named-region slot of a component, mirroring <see cref="PropSlot"/>.
    /// <see cref="Definition"/> is the region's own definition (its default body) as seen by the component
    /// instance the layout was resolved from; the compile-time fill step re-fetches the per-call-site instance
    /// from the callee's isolated body context.</summary>
    internal sealed class RegionSlot
    {
        internal string Name;
        internal bool IsPublic;            // <:name> => true; a component's private inner <name> => false
        internal ExType ModelType;         // resolved <:name :: Type>; null when unresolvable/abstract
        internal string ModelTypeName;     // the unresolved name, for diagnostics
        internal BlockPosition Position;
        internal DefinitionItem Definition;
    }

    /// <summary>
    /// The named-region table: a flattened, index-stable, ordinally-keyed lookup of a component's
    /// directly-declared regions, resolved once per component and cached in
    /// <c>CompileContext.ResolvedRegionLayouts</c> (the <see cref="PropLayout"/> precedent). It does NOT detect
    /// duplicates — a duplicate <c>&lt;:name&gt;</c> is rejected at parse (HED5020) and never stored. The
    /// anonymous <c>@out()</c> slot is the table's implicit default entry and keeps its existing machinery: the
    /// table holds only the named regions, and a region-less definition has an empty table (no region code runs —
    /// the byte-identity anchor).
    /// </summary>
    internal sealed class RegionLayout
    {
        private readonly List<RegionSlot> _slots;
        private readonly Dictionary<string, RegionSlot> _byName;

        private RegionLayout(List<RegionSlot> slots, Dictionary<string, RegionSlot> byName)
        {
            _slots = slots;
            _byName = byName;
        }

        internal IReadOnlyList<RegionSlot> Slots => _slots;

        internal int Count => _slots.Count;

        /// <summary>Compile-time only; render never sees a region name.</summary>
        internal bool TryGet(string name, out RegionSlot slot) => _byName.TryGetValue(name, out slot);

        internal static RegionLayout Resolve(DefinitionItem component, CompileScope scope)
        {
            var slots = new List<RegionSlot>();
            var byName = new Dictionary<string, RegionSlot>(StringComparer.Ordinal);
            foreach (var declaration in component.Regions)
            {
                ExType modelType = null;
                try
                {
                    var resolved = ReflectionHelper.ResolveType(declaration.TypeName, scope.CSharpContext.Namespaces);
                    if (resolved != null)
                        modelType = new ExType(resolved);
                }
                catch (InvalidOperationException)
                {
                    // Unresolvable region model type: left null here; the ordinary definition-compile path
                    // raises the positioned resolution error when (and only when) the region is rendered.
                }

                DefinitionItem definition = null;
                component.Context?.DefinitionsBlock?.TryGet(declaration.Name, out definition);
                var slot = new RegionSlot
                {
                    Name = declaration.Name,
                    IsPublic = declaration.IsPublic,
                    ModelType = modelType,
                    ModelTypeName = declaration.TypeName,
                    Position = declaration.Position,
                    Definition = definition
                };
                slots.Add(slot);
                byName[declaration.Name] = slot;
            }

            return new RegionLayout(slots, byName);
        }
    }

    /// <summary>
    /// The call-scoped fill scope: a small immutable <c>regionName → materialized-fill
    /// DefinitionItem</c> map carried on <c>CompileContext</c> and copied into every nested body-compile by the
    /// child-context copy ctor (the proven <c>ActivePropLayout</c> propagation seam), so a fill reaches a region
    /// call at any depth. Consulted by <c>HeddleCompiler.CompileItem</c> before the parse-context lookup.
    /// </summary>
    internal sealed class RegionFillScope
    {
        private readonly DefinitionItem _component;
        private readonly Dictionary<string, DefinitionItem> _fills;
        private readonly Dictionary<string, DefinitionItem> _bindings;
        private readonly bool _insideFill;

        internal RegionFillScope(DefinitionItem component, Dictionary<string, DefinitionItem> fills)
        {
            _component = component;
            _fills = fills;
            _bindings = fills;
        }

        private RegionFillScope(RegionFillScope parent, Dictionary<string, DefinitionItem> bindings, bool insideFill)
        {
            _component = parent._component;
            _fills = parent._fills;
            _bindings = bindings;
            _insideFill = insideFill;
        }

        // The compiler and source navigation must apply the same precedence at each call.
        internal static DefinitionItem Resolve(RegionFillScope scope, ParseContext lexical, string name)
        {
            if (scope != null && scope._bindings.TryGetValue(name, out var bound))
                return bound;
            return lexical.GetDefenition(name) ?? scope?.UnfilledSibling(name);
        }

        // Completion considers the same candidates and precedence as a real call.
        internal static IEnumerable<DefinitionItem> VisibleDefinitions(RegionFillScope scope, ParseContext lexical)
        {
            var names = new HashSet<string>(lexical.DefinitionsBlock.Names(), StringComparer.Ordinal);
            if (scope != null)
                foreach (var region in scope._component.Regions)
                    if (region.IsPublic)
                        names.Add(region.Name);
            foreach (var name in names)
                if (Resolve(scope, lexical, name) is { } definition)
                    yield return definition;
        }

        internal bool IsFill(DefinitionItem region) =>
            _fills.TryGetValue(region.Name, out var fill) && ReferenceEquals(region, fill);

        // Consulted after lexical lookup. An exhausted self-binding must never be
        // reinstated as an unfilled sibling, even through a second fill's body.
        private DefinitionItem UnfilledSibling(string name) =>
            _insideFill && !_fills.ContainsKey(name) ? RegionFillResolver.PublicSibling(_component, name) : null;

        internal RegionFillScope ForRegionBody(DefinitionItem region)
        {
            // A default body has its own lexical scope. Only an actual fill needs
            // access to public siblings missing from the caller's lexical scope.
            if (!_bindings.TryGetValue(region.Name, out var bound) || !ReferenceEquals(bound, region))
                return _insideFill ? new RegionFillScope(this, _bindings, false) : this;

            var copy = new Dictionary<string, DefinitionItem>(_bindings, StringComparer.Ordinal);
            if (region.BaseDefinition == null)
                copy.Remove(region.Name);
            else
                copy[region.Name] = region.BaseDefinition;
            return new RegionFillScope(this, copy, IsFill(region));
        }
    }
}
