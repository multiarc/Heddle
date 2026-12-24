using System.Collections.Generic;

namespace Heddle.LanguageServices
{
    /// <summary>
    /// Item classes completion produces; the protocol layer maps each to the numeric LSP
    /// <c>CompletionItemKind</c> (Property → 10, Definition → 7, Extension → 3,
    /// Function → 3, Prop → 5, Keyword → 14).
    /// </summary>
    public enum CompletionItemKind
    {
        Property,
        Definition,
        Extension,
        Function,
        Prop,
        Keyword
    }

    /// <summary>Region fill replacement ranges in the original document. All positions
    /// and lengths count UTF-16 code units. Apply the later range first.</summary>
    /// <param name="Start">Zero-based start of the primary replacement.</param>
    /// <param name="Length">Number of code units replaced with <see cref="CompletionItem.InsertText"/>.</param>
    /// <param name="BaseStart">Start of the base name, or null when the primary edit includes both names.</param>
    /// <param name="BaseLength">Number of code units replaced with <see cref="CompletionItem.Label"/> at the base.</param>
    public readonly record struct RegionEdit(int Start, int Length, int? BaseStart, int BaseLength);

    /// <summary>Identifier span in the original document, in zero-based UTF-16 code units.</summary>
    public readonly record struct CompletionRange(int Start, int Length);

    /// <summary>One completion item: a label, an optional detail line, and the text to insert.</summary>
    public sealed class CompletionItem
    {
        /// <summary>Exact replacement ranges for a region completion. Null for other items.</summary>
        public RegionEdit? RegionEdit { get; internal init; }

        /// <summary>Replace this range with InsertText. For region suggestions also apply
        /// the optional base edit on RegionEdit, using the original document coordinates.</summary>
        public CompletionRange? Replacement { get; internal init; }

        internal CompletionItem(string label, CompletionItemKind kind, string detail, string insertText)
        {
            Label = label;
            Kind = kind;
            Detail = detail;
            InsertText = insertText;
        }

        public string Label { get; }
        public CompletionItemKind Kind { get; }

        /// <summary>CLR type, header/overload signature, prop declaration, or "varies by call site"; null
        /// for keyword items.</summary>
        public string Detail { get; }

        /// <summary>Primary insertion text. Props add a colon and space when the delimiter is absent. New region fills include
        /// both identifiers. In an existing fill, replace the name and its base with the same label.</summary>
        public string InsertText { get; }
    }

    /// <summary>
    /// Completion outcome for one offset. Immutable; items are fully materialized — no resolve
    /// round-trip.
    /// </summary>
    public sealed class CompletionResult
    {
        internal CompletionResult(IReadOnlyList<CompletionItem> items)
        {
            Items = items;
        }

        internal CompletionResult WithRange(CompletionRange range)
        {
            if (Items.Count == 0)
                return this;
            var items = new CompletionItem[Items.Count];
            for (int i = 0; i < items.Length; i++)
            {
                var item = Items[i];
                items[i] = new CompletionItem(item.Label, item.Kind, item.Detail, item.InsertText)
                    { Replacement = range, RegionEdit = item.RegionEdit };
            }
            return new CompletionResult(items);
        }

        internal static readonly CompletionResult Empty = new CompletionResult(System.Array.Empty<CompletionItem>());

        /// <summary>Items for the offset; empty when the detected context yields none (the no-guessing rule).</summary>
        public IReadOnlyList<CompletionItem> Items { get; }
    }

    /// <summary>Hover information for a location.</summary>
    public sealed class HoverResult
    {
        internal HoverResult(string markdown, int offset, int length)
        {
            Markdown = markdown;
            Offset = offset;
            Length = length;
        }

        public string Markdown { get; }
        public int Offset { get; }
        public int Length { get; }
    }

    /// <summary>Go-to-definition target location.</summary>
    public sealed class DefinitionTarget
    {
        internal DefinitionTarget(string sourcePath, int offset, int length, LineMap lines)
        {
            SourcePath = sourcePath;
            Offset = offset;
            Length = length;
            Lines = lines;
        }

        internal LineMap Lines { get; }
        public string SourcePath { get; }
        public int Offset { get; }
        public int Length { get; }
    }
}
