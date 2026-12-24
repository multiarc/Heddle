using System;
using System.Collections.Generic;
using Antlr4.Runtime;
using Heddle.Language;

namespace Heddle.LanguageServices.Completion
{
    internal enum CompletionContextKind
    {
        None,
        CallableNames,
        ExpressionPosition,
        MemberOfPrefix,
        RootMembers,

        /// <summary>A call-body region-override position — <c>@feed(){{ @% &lt;│ %@ }}</c>.
        /// <see cref="CompletionContext.CallName"/> carries the enclosing call's name; the provider offers the
        /// callee's PUBLIC region names.</summary>
        RegionOverride
    }

    internal readonly struct CompletionContext
    {
        public CompletionContext(CompletionContextKind kind, string[] prefix, bool rootReference, string callName,
            int callOffset = -1)
        {
            Kind = kind;
            Prefix = prefix;
            RootReference = rootReference;
            CallName = callName;
            CallOffset = callOffset;
        }

        public CompletionContextKind Kind { get; }
        public string[] Prefix { get; }
        public bool RootReference { get; }
        public string CallName { get; }
        public int CallOffset { get; }

        public static readonly CompletionContext None =
            new CompletionContext(CompletionContextKind.None, null, false, null);
    }

    /// <summary>
    /// Classifies the completion context from the text before the offset plus the innermost scope span;
    /// first match wins. Text-driven so it stays robust on the incomplete input a user types.
    /// </summary>
    internal static class ContextDetector
    {
        internal static CompletionContext Detect(DocumentAnalysis analysis, int offset)
        {
            // A parsed fill header takes precedence over call-like text in a comment.
            if (analysis.VisibleRegionBases != null)
                foreach (var header in analysis.RegionReferences)
                    if (header.Offset == offset && analysis.References.TryGetValue(header.Call, out var owner))
                        return new CompletionContext(CompletionContextKind.RegionOverride, null, false,
                            analysis.Text.Substring(header.Call, owner.ReferenceLength), header.Call);
            return AtIdentifier(analysis.Text, offset);
        }

        // Completion and hover share one significant-token lookup. Whitespace,
        // comments and punctuation inside literals cannot hide or invent a dot.
        internal static CompletionContext AtIdentifier(string text, int offset)
        {
            if (offset < 0 || offset > text.Length)
                return CompletionContext.None;
            var lexer = new HeddleLexer(new AntlrInputStream(text));
            lexer.RemoveErrorListeners();
            int last = 0, lastStart = -1, depth = 0;
            try
            {
                for (var token = lexer.NextToken(); token.Type != TokenConstants.EOF; token = lexer.NextToken())
                {
                    if (token.StartIndex >= offset)
                        break;
                    if (token.Channel != TokenConstants.DefaultChannel || token.Type == HeddleLexer.WS)
                        continue;
                    if (token.Type == HeddleLexer.OUT_PARAMSTART) depth++;
                    if (token.Type == HeddleLexer.OUT_PARAMEND && depth > 0) depth--;
                    last = token.Type;
                    lastStart = token.StartIndex;
                }
            }
            catch (InvalidOperationException)
            {
                return CompletionContext.None;
            }
            if (last == HeddleLexer.MEMBER_P)
            {
                var (prefix, rootRef, start) = ReadPathBefore(text, lastStart);
                return new CompletionContext(CompletionContextKind.MemberOfPrefix, prefix, rootRef, null, start);
            }
            if (last == HeddleLexer.ROOT_REF)
                return new CompletionContext(CompletionContextKind.RootMembers, null, true, null);
            if (depth > 0)
                return new CompletionContext(CompletionContextKind.ExpressionPosition, null, false, null);
            if (last is HeddleLexer.OUT or HeddleLexer.DELIM or HeddleLexer.DEF_OUT)
                return new CompletionContext(CompletionContextKind.CallableNames, null, false, null);
            return CompletionContext.None;
        }

        private static (string[] segments, bool rootRef, int start) ReadPathBefore(string text, int dotIndex)
        {
            // The grammar permits whitespace, comments and escaped identifiers
            // between hops. Only a path ending at this dot is a usable prefix.
            var lexer = new HeddleLexer(new AntlrInputStream(text.Substring(0, dotIndex + 1)));
            lexer.RemoveErrorListeners();
            var segments = new List<string>();
            int start = -1;
            bool root = false, expectName = true;
            try
            {
                for (var token = lexer.NextToken(); token.Type != TokenConstants.EOF; token = lexer.NextToken())
                {
                    if (token.Channel != TokenConstants.DefaultChannel || token.Type == HeddleLexer.WS)
                        continue;
                    if (token.Type == HeddleLexer.MEMBER_P && !expectName)
                    {
                        if (token.StartIndex == dotIndex)
                            return (segments.ToArray(), root, start);
                        expectName = true;
                    }
                    else if (expectName && token.Type is HeddleLexer.ID or HeddleLexer.THIS)
                    {
                        if (segments.Count == 0)
                            start = token.StartIndex;
                        segments.Add(token.Text.Trim());
                        expectName = false;
                    }
                    else
                    {
                        segments.Clear();
                        root = token.Type == HeddleLexer.ROOT_REF;
                        expectName = true;
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Incomplete lexer modes cannot establish a prefix.
            }
            return (Array.Empty<string>(), false, -1);
        }
    }
}
