using System;
using System.Collections.Generic;
using Heddle.Data;
using Heddle.Precompiled;
using Heddle.Precompiled.CompiledForm;
using Heddle.Strings.Core;

namespace Heddle.Runtime
{
    /// <summary>The loader's answer to a body compile a hook requests while materializing a compiled form.
    /// It serves the item's recorded body (raw text) and checks the hook's live consumed types against the
    /// recorded ones; a hook that hands a differing data or chained type faults the item with
    /// <see cref="PrecompiledMismatchException"/> carrying
    /// <see cref="PrecompiledFallbackReason.ExtensionInitTypingMismatch"/>, which the per-item compile catch
    /// turns into a compile error and the binding gate later classifies.
    /// <para>Correlation is by document and item position: the loader parses the recorded raw text, so a
    /// served body re-parses to the positions the build recorded. Nested bodies stack by the served body's
    /// <c>CompiledDocumentRef</c>; a <c>null</c> ref (or <c>-1</c>) is a leaf and pushes an empty map.</para>
    /// <para>The cursor rides on <see cref="CompileScope.FormCursor"/> for bodies; materialization also arms
    /// it as the thread ambient so <c>HeddleTemplate.Compile(CompileContext)</c> — which only receives a
    /// context — can serve a named child from the same artifact. Hooks run unchanged in both cases.</para></summary>
    internal sealed class FormCursor
    {
        [ThreadStatic]
        private static FormCursor _current;

        /// <summary>The cursor armed by the in-flight materialization on this thread, if any.</summary>
        internal static FormCursor Current => _current;

        // A materialized strategy can outlive every adapter that renders it. Retire
        // compile-only chains at the end of replay, including those from nested bodies.
        private List<TemplateChain> _directives;

        internal void RetireAfterReplay(List<TemplateChain> directives)
        {
            (_directives ??= new List<TemplateChain>()).AddRange(directives);
        }

        private HashSet<TemplateItem> _retained;

        internal bool Retains(TemplateItem item) => _retained?.Contains(item) == true;

        internal void ReleaseDirectives(RuntimeDocument published)
        {
            if (_directives == null)
                return;
            if (published != null)
            {
                _retained = new HashSet<TemplateItem>();
                published.CollectRenderItems(_retained);
            }
            try
            {
                foreach (var chain in _directives)
                    chain.Dispose();
            }
            finally
            {
                _retained = null;
                _directives.Clear();
            }
        }

        /// <summary>An item's correlation key inside one document. <c>Anchor</c> is what tells two
        /// composition imports apart: they expand inline, so their chains land in this document carrying
        /// positions that are offsets into two different files, and <c>Start</c> alone is not unique.
        /// It is the <c>@&lt;&lt;</c> block's start for an imported item and <c>Start</c> itself for an
        /// item this template carries, so an unimported document keys exactly as it did.</summary>
        private readonly struct BodyKey : IEquatable<BodyKey>
        {
            internal readonly int Start;
            internal readonly int Length;
            internal readonly int Anchor;
            internal readonly string Template;

            internal BodyKey(int start, int length, int anchor, string template)
            {
                Start = start;
                Length = length;
                Anchor = anchor;
                Template = template ?? string.Empty;
            }

            public bool Equals(BodyKey other) =>
                Start == other.Start && Length == other.Length && Anchor == other.Anchor &&
                string.Equals(Template, other.Template, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is BodyKey other && Equals(other);

            public override int GetHashCode() =>
                (((Start * 397) ^ Length) * 397 ^ Anchor) * 397 ^ Template.GetHashCode();
        }

        private sealed class ServedBody
        {
            internal string RawText;
            internal CompiledTypeRef DataType;
            internal CompiledTypeRef ChainedType;
            internal int DocumentRef;
        }

        /// <summary>A recorded refusal source and the place in <b>this</b> template a fault in it is
        /// reported at. The anchor is the item's own position for a call the template carries, and the
        /// <c>@&lt;&lt;</c> import block for a call an imported file carries — whose own position is an
        /// offset into a file this template does not contain, and would read as a position here.</summary>
        private sealed class ServedRefusal
        {
            internal string SourceText;
            internal BlockPosition Anchor;
        }

        private readonly string _templateKey;
        private readonly List<Dictionary<BodyKey, ServedBody>> _documents =
            new List<Dictionary<BodyKey, ServedBody>>();
        private readonly Dictionary<string, int> _namedChildren =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<Dictionary<BodyKey, ServedRefusal>> _refusals =
            new List<Dictionary<BodyKey, ServedRefusal>>();

        /// <summary>One open document frame. <c>Bypass</c> marks a refusal-fragment compile: the
        /// fragment owns its recompile, so bodies serve nothing and never throw — embedded bodies
        /// compile from live text exactly as on a dynamic compile (the recorded bodies carry the
        /// build's typings, possibly deferred, which a bound recompile must not inherit). A bypass
        /// frame also records the refusal key it is serving, so the fragment's own top item cannot
        /// re-serve the same site into unbounded recursion; nested independent refusals still serve.
        /// A null parameter template normalizes to empty: both mean "no template".
        /// <para><c>IsRoot</c> marks a frame whose document is the text the open item positions are
        /// absolute in — the row's root, or a named child's own root. Every body frame pushed over one
        /// keeps those coordinates, so the nearest root frame is the document a position its own frame
        /// cannot locate resolves against.</para></summary>
        private struct Frame
        {
            internal int DocumentRef;
            internal bool Bypass;
            internal bool IsRoot;
            internal bool ServesRefusal;
            internal int ServedStart;
            internal int ServedLength;
            internal string ServedTemplate;
        }

        private readonly Stack<Frame> _open = new Stack<Frame>();
        private int _itemAnchor = -1;
        private readonly Dictionary<BodyKey, ServedBody> _empty =
            new Dictionary<BodyKey, ServedBody>();
        private IList<CompiledDocument> _shaped = new List<CompiledDocument>();

        private FormCursor(string templateKey)
        {
            _templateKey = templateKey ?? string.Empty;
        }

        /// <summary>Builds the cursor over a decoded artifact. No resolution happens here: recorded types
        /// are compared nominally, so nothing is loaded.</summary>
        internal static FormCursor OverArtifact(CompiledArtifact artifact, string templateKey)
        {
            if (artifact == null)
                throw new ArgumentNullException(nameof(artifact));
            var cursor = new FormCursor(templateKey);
            if (artifact.Documents == null)
                throw new ArgumentNullException(nameof(artifact));
            cursor._shaped = artifact.Documents;
            for (int d = 0; d < artifact.Documents.Count; d++)
            {
                var map = new Dictionary<BodyKey, ServedBody>();
                var refusals = new Dictionary<BodyKey, ServedRefusal>();
                var document = artifact.Documents[d];
                if (document != null)
                {
                    if (document.Elements != null)
                    {
                        foreach (var element in document.Elements)
                        {
                            if (element == null || !element.IsChain || element.Chain == null ||
                                element.Chain.Items == null)
                                continue;
                            foreach (var item in element.Chain.Items)
                                AddItem(item, map, refusals);
                        }
                    }
                    // Removed-element orphans: items the build compiled but cut from the elements.
                    // Their bodies were requested all the same, so they serve exactly like kept ones.
                    if (document.RemovedItems != null)
                        foreach (var removed in document.RemovedItems)
                            AddItem(removed, map, refusals);
                }

                cursor._documents.Add(map);
                cursor._refusals.Add(refusals);
            }

            if (artifact.Templates != null)
            {
                foreach (var row in artifact.Templates)
                {
                    if (row == null || string.IsNullOrEmpty(row.RegisteredName))
                        continue;
                    if (!cursor._namedChildren.ContainsKey(row.RegisteredName))
                        cursor._namedChildren.Add(row.RegisteredName, row.RootDocumentRef);
                }
            }

            return cursor;
        }

        /// <summary>Adds one recorded item's bodies (and refusals) to a document map. The primary body
        /// serves under the item's template; each alternate body serves under its own requested template
        /// (a definition's default body compiles under the definition's template, its caller content
        /// under the call's). Every body is also reachable under its own raw text. First writer wins on
        /// collision, as before.</summary>
        private static void AddItem(CompiledItem item, Dictionary<BodyKey, ServedBody> map,
            Dictionary<BodyKey, ServedRefusal> refusals)
        {
            if (item == null || item.Position == null)
                return;
            var refusal = item.Parameter != null &&
                item.Parameter.Kind == CompiledParameterKind.RefusalSite ? item.Parameter.Refusal : null;
            // The '@<<' block that composed the item's file, or the item's own start when this template
            // carries it — so an unimported document keys exactly as a position alone keyed it, and two
            // imports whose items sit at one offset of their own files stop being one key.
            int anchor = item.ImportAnchor >= 0 ? item.ImportAnchor : item.Position.Start;
            var key = new BodyKey(item.Position.Start, item.Position.Length, anchor,
                item.ParameterTemplate ?? string.Empty);
            if (item.Body != null)
                Serve(map, item.Position, anchor, item.ParameterTemplate, item.Body);
            if (item.AltBodies != null)
                foreach (var alt in item.AltBodies)
                    if (alt != null && alt.Body != null)
                        Serve(map, item.Position, anchor, alt.Template, alt.Body);

            if (refusal != null && refusal.SourceText != null && !refusals.ContainsKey(key))
            {
                var recorded = refusal.Position;
                refusals.Add(key, new ServedRefusal
                {
                    SourceText = refusal.SourceText,
                    Anchor = recorded != null
                        ? new BlockPosition(recorded.Start, recorded.Length)
                        : new BlockPosition(item.Position.Start, item.Position.Length)
                });
            }
        }

        private static void Serve(Dictionary<BodyKey, ServedBody> map, CompiledPosition position,
            int anchor, string template, CompiledBody body)
        {
            var served = new ServedBody
            {
                RawText = body.RawText ?? string.Empty,
                DataType = body.DataType,
                ChainedType = body.ChainedType,
                DocumentRef = body.CompiledDocumentRef ?? -1
            };
            // First writer wins. A definition body compiles once per call site, so one key legitimately
            // meets several recorded bodies of the same call; which of those the loader serves is settled
            // by the frame it serves under, not by the key. Two different files cannot meet here at all:
            // the anchor names the import that composed each one.
            var key = new BodyKey(position.Start, position.Length, anchor, template ?? string.Empty);
            if (!map.ContainsKey(key))
                map.Add(key, served);
            var alias = new BodyKey(position.Start, position.Length, anchor, served.RawText);
            if (!alias.Equals(key) && !map.ContainsKey(alias))
                map.Add(alias, served);
        }

        /// <summary>Declares which item's compile is in flight, by the <c>@&lt;&lt;</c> block that composed
        /// its file (or its own start). A hook asks for its body from inside its own compile and has only
        /// the item to name it by, while two imports can put a bodied call at one offset of their own
        /// files; the anchor is the part of the key the hook cannot supply. Returns the previous value for
        /// the caller to restore — a body's own items set and restore their own.</summary>
        internal int EnterItem(int anchor)
        {
            int saved = _itemAnchor;
            _itemAnchor = anchor;
            return saved;
        }

        internal void ExitItem(int saved)
        {
            _itemAnchor = saved;
        }

        /// <summary>Opens an unaffiliated file fallback: a child the artifact does not carry, compiled
        /// live from disk exactly as the build compiled it. Bodies serve live and refusals never match,
        /// so the outer document's recorded keys cannot collide with the file's positions. Balanced by
        /// <see cref="ExitBody"/>.</summary>
        internal void EnterUnaffiliated()
        {
            _open.Push(new Frame { DocumentRef = -1, Bypass = true });
        }

        /// <summary>Opens the root document. The loader calls this once before compiling the root text.</summary>
        internal void EnterRoot(int documentRef)
        {
            _open.Clear();
            Push(documentRef, true);
        }

        private void Push(int documentRef, bool isRoot = false)
        {
            _open.Push(new Frame { DocumentRef = documentRef, IsRoot = isRoot });
        }

        private Frame TopFrame()
        {
            if (_open.Count == 0)
                return new Frame { DocumentRef = -1 };
            return _open.Peek();
        }

        private Dictionary<BodyKey, ServedBody> Top()
        {
            var frame = TopFrame();
            if (frame.Bypass || frame.DocumentRef < 0 || frame.DocumentRef >= _documents.Count)
                return _empty;
            return _documents[frame.DocumentRef];
        }

        /// <summary>Serves the recorded body for the item at <paramref name="position"/>, pushing its
        /// nested map. A miss while armed is a host fault (<see cref="InvalidOperationException"/>): the
        /// artifact must cover every body the materialization requests — silently compiling the hook's
        /// text would hide an artifact that is not self-sufficient. The per-item compile catch turns the
        /// throw into a positioned compile error, so nothing renders.</summary>
        internal bool TryServeBody(BlockPosition position, string parameterTemplate, ExType dataType,
            ExType chainedType, out string rawText)
        {
            rawText = null;
            var frame = TopFrame();
            // A refusal-fragment frame serves nothing and never throws: the out value stays the
            // hook's live text, which the caller then compiles as a fresh recompile.
            if (frame.Bypass)
            {
                rawText = parameterTemplate;
                return false;
            }
            ServedBody served;
            int anchor = _itemAnchor >= 0 ? _itemAnchor : position.StartIndex;
            if (!Top().TryGetValue(new BodyKey(position.StartIndex, position.Length, anchor,
                parameterTemplate ?? string.Empty), out served))
                throw new InvalidOperationException("Cannot materialize '" + _templateKey +
                    "': the artifact carries no recorded body for the item at " +
                    position.StartIndex + ":" + position.Length + " ('" + parameterTemplate +
                    "'); the artifact does not cover this template.");
            CheckConsumedTypes(position, served, dataType, chainedType);
            Push(served.DocumentRef);
            rawText = served.RawText;
            return true;
        }

        /// <summary>Pops the map pushed by <see cref="TryServeBody"/> or
        /// <see cref="TryEnterNamedChild"/> after the served compile finishes.</summary>
        internal void ExitBody()
        {
            if (_open.Count != 0)
                _open.Pop();
        }

        /// <summary>Serves the refusal source recorded for the item at <paramref name="position"/> in the
        /// open document, if the build refused it. Returns false for ordinary items, for items under a
        /// fragment frame whose coordinates cannot match (fragment-local positions never equal the
        /// recorded outer keys — nested items compile normally), and for a site an enclosing fragment
        /// frame is already serving (its own top item re-matching would recurse without bound).
        /// <paramref name="faultAnchor"/> is where a fault inside the fragment is reported when the
        /// fragment's source is not a slice of any open text: the item's own position for a site this
        /// template carries, and the <c>@&lt;&lt;</c> import block for a site an imported file carries.</summary>
        internal bool TryGetRefusal(BlockPosition position, string parameterTemplate, int importAnchor,
            out string sourceText, out BlockPosition faultAnchor)
        {
            sourceText = null;
            faultAnchor = position;
            var frame = TopFrame();
            if (frame.DocumentRef < 0 || frame.DocumentRef >= _refusals.Count)
                return false;
            string template = parameterTemplate ?? string.Empty;
            // A site an enclosing fragment frame is already serving stays dark: the fragment's own
            // top item re-matching its site (a zero-offset slice re-parses to identical coordinates)
            // would otherwise recurse without bound, as would mutually-referential sites.
            foreach (var open in _open)
                if (open.ServesRefusal && open.ServedStart == position.StartIndex &&
                    open.ServedLength == position.Length &&
                    string.Equals(open.ServedTemplate, template, StringComparison.Ordinal))
                    return false;
            ServedRefusal served;
            if (!_refusals[frame.DocumentRef].TryGetValue(
                new BodyKey(position.StartIndex, position.Length, importAnchor, template), out served))
                return false;
            sourceText = served.SourceText;
            faultAnchor = served.Anchor;
            return true;
        }

        /// <summary>Opens the frame a refusal-fragment compile runs under. The frame always bypasses
        /// body serving (the fragment owns its recompile); the return is the source-text offset the
        /// fragment maps to, or -1 when <paramref name="sourceText"/> is not a true slice. The open
        /// document is tried first and the root its coordinates belong to second, mirroring the two
        /// passes the record sliced the source in: a nested body's recorded text drops the hidden tokens
        /// (comments, whitespace eaters) its span has, so a call past one of them translates to the wrong
        /// index there and is locatable only in the root text. A source the build sliced out of an
        /// <c>@&lt;&lt;</c> import is in neither, and is deliberately left untranslated: the offset it
        /// would map to is an offset into a file this template does not carry, so a fault in the fragment
        /// is anchored at the import block instead. Balanced by <see cref="ExitBody"/>.</summary>
        internal int EnterRefusalFragment(BlockPosition itemPosition, string parameterTemplate,
            string sourceText, BlockPosition faultAnchor)
        {
            var frame = TopFrame();
            int offset = -1;
            // A source the build sliced out of an '@<<' import is never translated, even when a recorded
            // body happens to carry it: that body's text is a span of the IMPORTED file, so the offset it
            // yields is an offset into a file this template does not contain, and publishing it would name
            // a place here that has nothing to do with the fault. The anchor differing from the item's own
            // position is exactly the record saying the item's coordinates are not this template's.
            bool imported = faultAnchor.StartIndex != itemPosition.StartIndex ||
                faultAnchor.Length != itemPosition.Length;
            if (!frame.Bypass && sourceText != null && !imported)
            {
                offset = TrueSliceOffset(frame.DocumentRef, itemPosition.StartIndex, sourceText);
                if (offset < 0)
                    offset = TrueSliceOffset(RootRef(), itemPosition.StartIndex, sourceText);
            }

            _open.Push(new Frame
            {
                DocumentRef = frame.DocumentRef,
                Bypass = true,
                ServesRefusal = true,
                ServedStart = itemPosition.StartIndex,
                ServedLength = itemPosition.Length,
                ServedTemplate = parameterTemplate ?? string.Empty
            });
            return offset;
        }

        /// <summary>The innermost open document the current item positions are absolute in.</summary>
        private int RootRef()
        {
            foreach (var open in _open)
                if (open.IsRoot)
                    return open.DocumentRef;
            return -1;
        }

        /// <summary>Where <paramref name="sourceText"/> begins in the coordinates
        /// <paramref name="start"/> is stated in, or -1 when the document at
        /// <paramref name="documentRef"/> does not carry it there. An item position is absolute in the
        /// text the parser ran over while a nested body's recorded text is only that body's span of it,
        /// so the position is translated into the document's own coordinates to index it and translated
        /// back to answer. A rebuilt source restores the call's leading <c>@</c> (item spans exclude it),
        /// so the item's own start is tried second after the <c>@</c> position.</summary>
        private int TrueSliceOffset(int documentRef, int start, string sourceText)
        {
            if (_shaped == null || documentRef < 0 || documentRef >= _shaped.Count ||
                _shaped[documentRef] == null)
                return -1;
            var document = _shaped[documentRef];
            string shaped = SourceText(document);
            int local = start - (document.ParseFacts != null ? document.ParseFacts.Offset : 0);
            if (local < 0)
                return -1;
            if (IsTrueSlice(shaped, local, sourceText))
                return start;
            if (local > 0 && local - 1 + sourceText.Length <= shaped.Length &&
                shaped[local - 1] == '@' && IsTrueSlice(shaped, local - 1, sourceText))
                return start - 1;
            return -1;
        }

        private static bool IsTrueSlice(string shaped, int offset, string sourceText)
        {
            if (shaped == null || offset < 0 || sourceText.Length == 0 ||
                offset + sourceText.Length > shaped.Length)
                return false;
            for (int i = 0; i < sourceText.Length; i++)
                if (shaped[offset + i] != sourceText[i])
                    return false;
            return true;
        }

        /// <summary>Serves the root text of the sibling row registered under <paramref name="name"/>,
        /// pushing its document map. Returns false when the artifact carries no such row.</summary>
        internal bool TryEnterNamedChild(string name, out string shapedText)
        {
            shapedText = null;
            if (string.IsNullOrEmpty(name))
                return false;
            int documentRef;
            if (!_namedChildren.TryGetValue(name, out documentRef))
                return false;
            if (_shaped == null || documentRef < 0 || documentRef >= _shaped.Count ||
                _shaped[documentRef] == null)
                return false;
            // The child's text is parsed fresh, so its own items are absolute in it, not in the parent.
            Push(documentRef, true);
            shapedText = SourceText(_shaped[documentRef]);
            return true;
        }

        /// <summary>The text the loader parses for a recorded document: the pre-shaping source when
        /// the build recorded one, else the shaped text (synthesized fragment documents, which the
        /// loader never parses, and artifacts predating raw recording).</summary>
        internal static string SourceText(CompiledDocument document)
        {
            if (document == null)
                return string.Empty;
            return !string.IsNullOrEmpty(document.RawText) ? document.RawText :
                document.ShapedText ?? string.Empty;
        }

        private void CheckConsumedTypes(BlockPosition position, ServedBody served, ExType dataType,
            ExType chainedType)
        {
            string dataDetail = MismatchDetail("data", served.DataType, dataType);
            if (dataDetail != null)
                throw Fault(position, dataDetail);
            string chainedDetail = MismatchDetail("chained", served.ChainedType, chainedType);
            if (chainedDetail != null)
                throw Fault(position, chainedDetail);
        }

        private static string MismatchDetail(string side, CompiledTypeRef recorded, ExType live)
        {
            if (recorded == null)
                return null;
            string recordedNominal = recorded.Nominal();
            string liveNominal = FormRecord.ToTypeRef(live, null)?.Nominal();
            if (string.Equals(recordedNominal, liveNominal, StringComparison.Ordinal))
                return null;
            // A framework type compares by full name alone, so a body typed over System.Object
            // recorded on .NET 10 (System.Private.CoreLib) is the same type on net48 (mscorlib).
            var liveType = live != null ? live.Type : null;
            if (liveType != null && !(recorded is DynamicTypeRef) &&
                Heddle.Precompiled.PrecompiledGauntlet.TypeRefMatches(recorded, liveType))
                return null;
            return "the " + side + " type (" + (liveNominal ?? "<untyped>") +
                ") differs from the recorded consumed type (" + recordedNominal + ")";
        }

        private PrecompiledMismatchException Fault(BlockPosition position, string detail) =>
            new PrecompiledMismatchException(_templateKey,
                PrecompiledFallbackReason.ExtensionInitTypingMismatch,
                "a body at " + position.StartIndex + ":" + position.Length +
                " compiled against " + detail);

        /// <summary>Arms the thread ambient for the duration of a materialization. Nested arms stack by
        /// previous value; the caller disposes to restore.</summary>
        internal IDisposable ArmAmbient()
        {
            var previous = _current;
            _current = this;
            return new AmbientRestore(previous);
        }

        private sealed class AmbientRestore : IDisposable
        {
            private readonly FormCursor _previous;
            private bool _disposed;

            internal AmbientRestore(FormCursor previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _current = _previous;
                }
            }
        }
    }
}
