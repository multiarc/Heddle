using Antlr4.Runtime;
using Heddle.Language;
using System.Text;

namespace Heddle.LanguageServices.Completion
{
    internal readonly record struct Cursor(int Start, int Length, bool Callable, bool HasColon, bool AllowsModel);

    /// <summary>
    /// Repairs incomplete constructs by inserting a placeholder and closing unclosed parens,
    /// so the enclosing scope remains compilable. Offset is preserved for context detection.
    /// </summary>
    internal static class CompletionText
    {
        internal const string Placeholder = "_hcp_";

        // Replace the entire identifier being edited in the temporary buffer.
        // Using its start for both requests keeps partially typed props, functions
        // and member paths in the same scope as a request on an empty identifier.
        internal static string Repair(string text, int offset, bool forCall, out Cursor cursor)
        {
            offset = System.Math.Clamp(offset, 0, text.Length);
            cursor = default;
            // Inserting a marker inside a Unicode escape would split a single
            // identifier into several tokens. Locate that token before editing.
            if (text.IndexOf('\\', 0, offset) >= 0)
            {
                var original = new HeddleLexer(new AntlrInputStream(text));
                original.RemoveErrorListeners();
                try
                {
                    for (var token = original.NextToken(); token.Type != TokenConstants.EOF; token = original.NextToken())
                    {
                        if (token.StartIndex >= offset)
                            break;
                        if (token.Type == HeddleLexer.ID && offset < token.StartIndex + token.Text.TrimEnd().Length)
                        {
                            offset = token.StartIndex;
                            break;
                        }
                    }
                }
                catch (System.InvalidOperationException)
                {
                    return null;
                }
            }
            var lexer = new HeddleLexer(new AntlrInputStream(text.Insert(offset, Placeholder)));
            lexer.RemoveErrorListeners();
            int last = 0, depth = 0;
            try
            {
                for (var token = lexer.NextToken(); token.Type != TokenConstants.EOF; token = lexer.NextToken())
                {
                    if (token.Channel != TokenConstants.DefaultChannel || token.Type == HeddleLexer.WS)
                        continue;
                    if (token.StartIndex <= offset && token.StopIndex >= offset + Placeholder.Length - 1 &&
                        token.Type == HeddleLexer.ID)
                    {
                        // DEF and DEF_PROPS also use ID and parentheses. Their type
                        // names and defaults cannot accept expression or call edits.
                        if (lexer.CurrentMode is not (HeddleLexer.CALL or HeddleLexer.OUT_MODE))
                            return null;
                        int start = token.StartIndex;
                        int end = start + token.Text.TrimEnd().Length - Placeholder.Length;
                        // A colon can separate calls at any depth. Only accept this
                        // interpretation if the parser actually binds the marker as a call.
                        bool callable = last is HeddleLexer.OUT or HeddleLexer.DEF_OUT or HeddleLexer.DELIM;
                        bool argument = last is HeddleLexer.OUT_PARAMSTART or HeddleLexer.COMMA;
                        if (forCall && !callable && !argument)
                            return null;
                        string insert = !forCall ? string.Empty : callable ? "()" : ": 0";
                        var repaired = RepairSuffix(text, start, end, lexer, depth, insert, ref callable, out bool hasColon);
                        cursor = new Cursor(start, end - start, callable, hasColon,
                            !callable && last == HeddleLexer.OUT_PARAMSTART && !hasColon);
                        return repaired;
                    }
                    if (token.Type == HeddleLexer.OUT_PARAMSTART) depth++;
                    if (token.Type == HeddleLexer.OUT_PARAMEND && depth > 0) depth--;
                    last = token.Type;
                }
            }
            catch (System.InvalidOperationException)
            {
                // Incomplete lexer modes cannot establish an insertion position.
            }
            return null;
        }

        // Keep later arguments inside their original call so their names are
        // excluded from suggestions. Only synthesize parentheses still missing
        // at the end of the call or at the boundary of an unfinished body.
        private static string RepairSuffix(string text, int start, int end, HeddleLexer lexer,
            int depth, string insert, ref bool callable, out bool hasColon)
        {
            hasColon = false;
            int closeAt = text.Length;
            int missingValue = -1;
            bool afterColon = false;
            bool first = true;
            while (first || depth > 0)
            {
                var token = lexer.NextToken();
                if (token.Type == TokenConstants.EOF)
                    break;
                if (token.Channel != TokenConstants.DefaultChannel || token.Type == HeddleLexer.WS)
                    continue;
                if (afterColon)
                {
                    if (token.Type is not (HeddleLexer.OUT_PARAMEND or HeddleLexer.COMMA or HeddleLexer.CALL_UNKNOWN))
                        missingValue = -1;
                    afterColon = false;
                }
                if (first)
                {
                    hasColon = insert == ": 0" && token.Type == HeddleLexer.DELIM;
                    if (hasColon)
                    {
                        afterColon = true;
                        missingValue = token.StopIndex + 1 - Placeholder.Length;
                    }
                    if (insert.Length != 0 && token.Type == HeddleLexer.OUT_PARAMSTART)
                        callable = true;
                    if ((callable && token.Type == HeddleLexer.OUT_PARAMSTART) || hasColon)
                        insert = string.Empty;
                    if (insert == ": 0" && token.Type == HeddleLexer.ID)
                        insert += ", ";
                    first = false;
                }
                if (token.Type == HeddleLexer.CALL_UNKNOWN)
                {
                    closeAt = token.StartIndex - Placeholder.Length;
                    break;
                }
                if (token.Type == HeddleLexer.OUT_PARAMSTART) depth++;
                if (token.Type == HeddleLexer.OUT_PARAMEND && depth > 0) depth--;
            }
            var suffix = text.Substring(end, closeAt - end);
            if (missingValue >= 0)
                suffix = suffix.Insert(missingValue - end, "0");
            var repaired = text.Substring(0, start) + Placeholder + insert + suffix +
                new string(')', depth) + text.Substring(closeAt);
            return repaired + BodyClosers(repaired);
        }

        /// <summary>The closing braces of every body still open at the end of the text — a body is open for as
        /// long as it is being typed, and an open one leaves the parser nothing to type its contents by. Counted
        /// from the lexer's own mode stack, so braces in a string, a comment, a raw block or plain text count for
        /// nothing, exactly as they do when the document is compiled.</summary>
        private static string BodyClosers(string text)
        {
            var lexer = new Heddle.Language.HeddleLexer(new Antlr4.Runtime.AntlrInputStream(text));
            lexer.RemoveErrorListeners();
            try
            {
                while (lexer.NextToken().Type != Antlr4.Runtime.TokenConstants.EOF)
                {
                }
            }
            catch (System.InvalidOperationException)
            {
                // A closer with nothing open empties the lexer's mode stack and the next pop throws. The
                // document cannot be tokenized, which the analysis reports; there is nothing to close here.
                return string.Empty;
            }

            int open = lexer.CurrentMode == Heddle.Language.HeddleLexer.SUB_BLOCK ? 1 : 0;
            foreach (int mode in lexer.ModeStack)
            {
                if (mode == Heddle.Language.HeddleLexer.SUB_BLOCK)
                    open++;
            }

            if (open == 0)
                return string.Empty;
            var closers = new StringBuilder(open * 2);
            for (int i = 0; i < open; i++)
                closers.Append("}}");
            return closers.ToString();
        }

        // Use the grammar's identifier token (including escapes) and hidden trivia.
        // The editor and LSP must both apply ranges from the original buffer.
        internal static RegionEdit? FindRegionEdit(string text, int offset)
        {
            if (offset <= 0 || offset > text.Length || text.LastIndexOf('<', offset - 1) < 0)
                return null;
            var lexer = new HeddleLexer(new AntlrInputStream(text));
            lexer.RemoveErrorListeners();
            bool inComment = false;
            try
            {
                IToken Next()
                {
                    IToken token;
                    do
                    {
                        token = lexer.NextToken();
                        if (token.Type == HeddleLexer.DEF_COMMENT && offset >= token.StartIndex && offset <= token.StopIndex)
                            inComment = true;
                    }
                    while (token.Channel != TokenConstants.DefaultChannel && token.Type != TokenConstants.EOF);
                    return token;
                }

                var token = Next();
                while (token.Type != TokenConstants.EOF && token.StartIndex < offset)
                {
                    if (token.Type != HeddleLexer.DEF_STARTNAME)
                    {
                        token = Next();
                        continue;
                    }

                    token = Next();
                    bool hasName = token.Type == HeddleLexer.ID;
                    int start = hasName ? token.StartIndex : offset;
                    int length = hasName ? token.Text.TrimEnd().Length : 0;
                    if (hasName)
                        token = Next();
                    if (inComment || offset < start || offset > start + length || token.StartIndex < offset)
                        continue;

                    if (token.Type == HeddleLexer.DELIM)
                    {
                        int afterColon = token.StopIndex + 1;
                        var name = Next();
                        return name.Type == HeddleLexer.ID
                            ? new RegionEdit(start, length, name.StartIndex, name.Text.TrimEnd().Length)
                            : new RegionEdit(start, length, afterColon, 0);
                    }
                    if (token.Type == HeddleLexer.DEF_ENDNAME || token.Type == HeddleLexer.DEF_CLOSE ||
                        token.Type == TokenConstants.EOF)
                        return new RegionEdit(start, length, null, 0);
                }
            }
            catch (System.InvalidOperationException)
            {
                // Incomplete documents can end with an unmatched lexer mode.
            }
            return null;
        }

        internal static string RepairRegion(string text, RegionEdit edit)
        {
            // Recover a complete fill in the analysis copy even if either name
            // is missing or they temporarily differ. Preserve the unedited suffix.
            string name = Placeholder + edit.Start;
            int end = edit.BaseStart is int second ? second + edit.BaseLength : edit.Start + edit.Length;
            int next = end;
            while (next < text.Length)
            {
                if (char.IsWhiteSpace(text[next])) { next++; continue; }
                if (text[next] != '@' || next + 1 >= text.Length || text[next + 1] != '*')
                    break;
                int close = text.IndexOf("*@", next + 2, System.StringComparison.Ordinal);
                if (close < 0) break;
                next = close + 2;
            }
            string tail = next < text.Length && text[next] == '>' ? text.Substring(end)
                : next < text.Length && text[next] == '%' ? ">{{x}}" + text.Substring(end)
                : ">{{x}}%@" + text.Substring(end);
            string repaired = text.Substring(0, edit.Start) + name + ":" + name + tail;
            return repaired + BodyClosers(repaired);
        }
    }
}
