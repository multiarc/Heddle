using System;
using System.Collections.Generic;

namespace Heddle.Language
{
    /// <summary>The per-candidate outcome of the region-fill matching rule. The <em>decision</em> lives in the
    /// resolver; the <em>reaction</em> — retract the error, raise HED5019, materialize the fill — is the
    /// caller's, which is why this is a verdict rather than a bool.</summary>
    internal enum RegionFillVerdict
    {
        /// <summary>A public region matched and its region default was found; the fill is materialized.</summary>
        Matched,

        /// <summary>The candidate names no region of the callee — genuinely dangling.</summary>
        Dangling,

        /// <summary>The named region exists but is not public, so it cannot be overridden from a call site.</summary>
        Private,

        /// <summary>The region is declared but its default definition is not stored (defensive).</summary>
        DefaultMissing
    }

    /// <summary>Abstracts the callee's region table: the runtime wraps its cached reflection-bound
    /// <c>RegionLayout</c>.</summary>
    internal delegate bool TryLookupRegion(string name, out bool isPublic);

    /// <summary>
    /// <para>The call-site region-fill matching rule, written once: the four-step decision around the
    /// materialization leaf (<see cref="DefinitionMaterializer"/>) — origin-identity filter → region lookup →
    /// public gate → region-default fetch → materialize.</para>
    /// <para>The lookup is only consulted for candidates that pass the origin filter, so a caller may resolve its
    /// region table lazily inside <paramref name="lookup"/> (the runtime does, keeping its
    /// resolve-only-on-first-origin-match behavior).</para>
    /// </summary>
    internal static class RegionFillResolver
    {
        /// <summary>A fill can fall back to an unfilled sibling only when the component
        /// declares it publicly. Fetch the default from the current call's isolated body.</summary>
        internal static DefinitionItem PublicSibling(DefinitionItem component, string name)
        {
            if (component.Context.GetDefenition(name) is not { IsPublicRegion: true } region)
                return null;
            foreach (var declaration in component.Regions)
                if (declaration.Name == name && declaration.IsPublic)
                    return region;
            return null;
        }

        internal static void Resolve(IReadOnlyList<RegionFillCandidate> candidates, ParseContext origin,
            TryLookupRegion lookup, DefinitionItem calleeDefinition,
            Action<RegionFillCandidate, RegionFillVerdict, DefinitionItem> onVerdict)
        {
            if (candidates == null || candidates.Count == 0)
                return;

            for (int i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.Origin != origin)
                    continue;

                if (!lookup(candidate.Name, out var isPublic))
                {
                    onVerdict(candidate, RegionFillVerdict.Dangling, null);
                    continue;
                }

                if (!isPublic)
                {
                    onVerdict(candidate, RegionFillVerdict.Private, null);
                    continue;
                }

                // Region default for this call site; a self-call inside the override body resolves to this site's base.
                DefinitionItem regionDefault = null;
                calleeDefinition?.Context?.DefinitionsBlock?.TryGet(candidate.Name,
                    out regionDefault);
                if (regionDefault == null)
                {
                    onVerdict(candidate, RegionFillVerdict.DefaultMissing, null);
                    continue;
                }

                onVerdict(candidate, RegionFillVerdict.Matched,
                    DefinitionMaterializer.Materialize(candidate, regionDefault));
            }
        }
    }
}
