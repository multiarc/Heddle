using System.Collections.Generic;
using Heddle.Language;
using Heddle.Strings.Core;

namespace Heddle.LanguageServices
{
    // Keep locations and immutable region metadata. A parsed call would retain its lexical context.
    internal readonly record struct DeclarationSite(BlockPosition Span, string ImportedFrom,
        bool IsDeclaration = false, int ReferenceLength = 0, bool IsDefaultChain = false,
        IReadOnlyList<RegionDeclaration> Regions = null, bool IsCall = false);

    /// <summary>
    /// Immutable snapshot of one analyzed document version. Every member is a projection of engine
    /// data; safe to share across threads.
    /// </summary>
    public sealed class DocumentAnalysis
    {
        internal DocumentAnalysis(
            string path, int version, string text, LineMap lines,
            IReadOnlyList<HeddleToken> tokens, IReadOnlyList<BlockPosition> skippedTokens,
            IReadOnlyList<HeddleDiagnostic> diagnostics, IReadOnlyList<DefinitionInfo> definitions,
            IReadOnlyList<ImportLink> imports, NavigationSites navigation,
            IReadOnlyDictionary<int, DeclarationSite> references,
            ScopeMapView scopes, bool cSharpTierUsed, string[] namespaces,
            IReadOnlyDictionary<string, string> importVersions = null)
        {
            Path = path;
            Version = version;
            Text = text;
            Lines = lines;
            Tokens = tokens;
            SkippedTokens = skippedTokens;
            Diagnostics = diagnostics;
            Definitions = definitions;
            Imports = imports;
            // Project only value metadata. The parser's body lists and contexts stay out of the cache.
            Receivers = navigation.Receivers;
            Functions = navigation.Functions;
            PropReads = navigation.PropReads;
            Partials = navigation.Partials;
            RegionReferences = navigation.RegionReferences;
            VisibleRegionBases = navigation.VisibleRegionBases;
            RegionDeclarations = navigation.RegionDeclarations;
            References = references;
            Scopes = scopes;
            Namespaces = namespaces;
            ImportVersions = importVersions;
            CSharpTierUsed = cSharpTierUsed;
        }

        internal IReadOnlyDictionary<int, NavigationSites.MemberReceiver> Receivers { get; }
        internal IReadOnlyDictionary<string, string> ImportVersions { get; }
        internal string[] Namespaces { get; }
        internal IReadOnlyList<BlockPosition> Functions { get; }
        internal IReadOnlyList<BlockPosition> PropReads { get; }
        internal IReadOnlyList<string> VisibleRegionBases { get; }
        public string Path { get; }
        public int Version { get; }
        public string Text { get; }
        public LineMap Lines { get; }
        public IReadOnlyList<HeddleToken> Tokens { get; }
        public IReadOnlyList<BlockPosition> SkippedTokens { get; }
        public IReadOnlyList<HeddleDiagnostic> Diagnostics { get; }
        public IReadOnlyList<DefinitionInfo> Definitions { get; }
        public IReadOnlyList<ImportLink> Imports { get; }
        internal IReadOnlyList<(int Owner, BlockPosition Body, string Path)> Partials { get; }
        internal IReadOnlyList<(int Offset, int Length, int Call)> RegionReferences { get; }
        internal IReadOnlyDictionary<int, (string Component, RegionDeclaration Region)> RegionDeclarations { get; }
        internal IReadOnlyDictionary<int, DeclarationSite> References { get; }
        public ScopeMapView Scopes { get; }

        /// <summary>True when the Roslyn (C# tier) pass ran for this analysis.</summary>
        public bool CSharpTierUsed { get; }
    }
}
