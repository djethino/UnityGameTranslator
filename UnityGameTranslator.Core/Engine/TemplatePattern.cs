using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// A template of the file (a key with holes) asked of a text, found WITHOUT a regular expression.
    ///
    /// The key is literal runs and holes: `^lit(hole)lit(hole)…lit$`. A literal is exact text, and the key's own TAGS in it stand
    /// for any tag of their kind (an opening tag shown with another value, a closing tag shown as another name), which the search
    /// hands back as shown. A hole is a number slot of the line or else the shortest run of characters — on one line, or, for the
    /// last hole of a key that ends with one, with line breaks —, or any run on one line.
    ///
    /// 🔴 **Why not the pattern engine.** Each hole tries its ends one after the other and, at a failure, goes back and tries the
    /// next: with short literals met many times in the text, the same literal at the same place is tried again for every way the
    /// holes before it were cut — a number of tries that multiplies at each hole. A game froze 688 s, then 13 min at each piece of
    /// text its page gained, on a page of 157 characters (a prototype, 2026-11-07); the same search for the redress rung took six
    /// holes from 419 ms to 0.3 ms (RedressPattern, 2026-11-14).
    ///
    /// Here each hole's ends are tried in the SAME order the engine tries them, and a literal that cannot begin at a position is
    /// remembered as such: nothing after a hole depends on how the text before it was cut (no hole refers back to another), so the
    /// answer holds for every way of reaching it. The first cut found is the engine's first match, exactly — held by a check that
    /// compares the two on random templates and texts. A literal matches at most one way: its text is exact and a tag stops at the
    /// first `&gt;`.
    ///
    /// Pure by contract: linked by Core.Checks. No class of the runtime: a number slot is `[!v*`, ASCII digits and `]`.
    /// </summary>
    internal sealed class TemplatePattern
    {
        /// <summary>What a hole takes, in the order the engine tries it.</summary>
        internal enum HoleKind
        {
            /// <summary>A number slot of the line, else one character more at a time, on one line.</summary>
            SlotOrLine,
            /// <summary>The same, line breaks included (the last hole of a key that ends with one).</summary>
            SlotOrAny,
            /// <summary>One character more at a time, on one line.</summary>
            Line,
            /// <summary>An ENTRY of a list the game holds, never free text (a closed slot): each end an entry has there, shortest first.</summary>
            Closed,
            /// <summary>One entry or several glued (a closed slot of a list, ending with `*`): each end they can reach, shortest first.</summary>
            ClosedRepeated,
        }

        /// <summary>One part of a literal: exact text, or a tag of the key standing for a tag of its kind.</summary>
        internal struct Item
        {
            public string Text;       // exact text; null for a tag
            public bool Closing;      // a tag: `&lt;/…&gt;` (any closing tag) or an opening one (`&lt;` then not `/`, `&lt;`, `&gt;`)
            public static Item Of(string text) => new Item { Text = text };
            public static Item Tag(bool closing) => new Item { Closing = closing };
        }

        /// <summary>Where each hole stands in the text and the tags a literal showed.</summary>
        internal sealed class Found
        {
            public int[] Start, End;
            public string[] Tags;     // the tags of the literals as shown, in the order the template holds them
            public Found(int holes, int tags) { Start = new int[holes]; End = new int[holes]; Tags = new string[tags]; }
        }

        private readonly Item[][] _literals;      // holes + 1
        private readonly int[] _firstTag;         // the index of a literal's first tag among all the template's tags
        private readonly HoleKind[] _holes;
        private readonly ClosedSet[] _sets;       // the entries of each closed hole's list (null for the others)
        private readonly int _tagCount;

        public TemplatePattern(IList<IList<Item>> literals, IList<HoleKind> holes, IList<ClosedSet> sets = null)
        {
            if (literals.Count != holes.Count + 1) throw new ArgumentException("one more literal than holes");
            if (sets != null && sets.Count != holes.Count) throw new ArgumentException("one set (or null) for each hole");
            _sets = new ClosedSet[holes.Count];
            for (int h = 0; h < holes.Count; h++)
            {
                bool closed = holes[h] == HoleKind.Closed || holes[h] == HoleKind.ClosedRepeated;
                if (closed && (sets == null || sets[h] == null)) throw new ArgumentException("a closed hole needs the entries of its list");
                _sets[h] = closed ? sets[h] : null;
            }
            _literals = new Item[literals.Count][];
            _firstTag = new int[literals.Count];
            int tags = 0;
            for (int i = 0; i < literals.Count; i++)
            {
                _literals[i] = new Item[literals[i].Count];
                literals[i].CopyTo(_literals[i], 0);
                _firstTag[i] = tags;
                foreach (var item in _literals[i]) if (item.Text == null) tags++;
            }
            _holes = new HoleKind[holes.Count];
            holes.CopyTo(_holes, 0);
            _tagCount = tags;
        }

        public int HoleCount => _holes.Length;
        public int TagCount => _tagCount;

        /// <summary>
        /// The first match, hole <paramref name="cutHole"/> taking exactly <paramref name="cutLength"/> characters on one line when
        /// it is given (≥ 0); null when the template does not match.
        /// </summary>
        /// <param name="allow">Whether the text may be cut at a place (the whole-word rule), asked of the two ends of an entry in a closed hole: they
        /// are tried one after the other here, and judged after the match a hole whose first entry cut a word would never try its second.</param>
        public Found Find(string text, int cutHole = -1, int cutLength = 0, Func<int, bool> allow = null)
        {
            var found = new Found(_holes.Length, _tagCount);
            var failed = new bool[(_holes.Length + 1) * (text.Length + 1)];
            return Go(text, 0, 0, cutHole, cutLength, found, failed, allow) ? found : null;
        }

        private bool Go(string text, int literal, int pos, int cutHole, int cutLength, Found found, bool[] failed, Func<int, bool> allow)
        {
            int n = text.Length;
            int memo = literal * (n + 1) + pos;
            if (failed[memo]) return false;
            int p = LiteralEnd(text, literal, pos, found);
            // the last literal ends the pattern: `$` is the end of the text, or just before its final line break
            if (p >= 0 && literal == _holes.Length && !(p == n || (p == n - 1 && text[p] == '\n'))) p = -1;
            if (p < 0) { failed[memo] = true; return false; }
            if (literal == _holes.Length) return true;
            found.Start[literal] = p;

            if (literal == cutHole)
            {
                // `[^\n]{length}`
                if (cutLength >= 1 && p + cutLength <= n && text.IndexOf('\n', p, cutLength) < 0 && Next(text, literal, p + cutLength, cutHole, cutLength, found, failed, allow)) return true;
            }
            else if (_holes[literal] == HoleKind.Closed || _holes[literal] == HoleKind.ClosedRepeated)
            {
                // an entry of the list, and no other text: each end it can have here, shortest first
                var ends = new List<int>();
                if (_holes[literal] == HoleKind.Closed) _sets[literal].EndsAt(text, p, ends); else _sets[literal].RepeatedEndsAt(text, p, ends, allow);
                if (allow == null || allow(p))
                    foreach (int end in ends)
                        if ((allow == null || allow(end)) && Next(text, literal, end, cutHole, cutLength, found, failed, allow)) return true;
            }
            else
            {
                var kind = _holes[literal];
                if (kind != HoleKind.Line)
                {
                    int slot = SlotEnd(text, p);
                    if (slot > 0 && Next(text, literal, slot, cutHole, cutLength, found, failed, allow)) return true;
                }
                bool lines = kind == HoleKind.SlotOrAny;
                for (int c = p + 1; c <= n && (lines || text[c - 1] != '\n'); c++)
                    if (Next(text, literal, c, cutHole, cutLength, found, failed, allow)) return true;
            }
            failed[memo] = true;
            return false;
        }

        private bool Next(string text, int literal, int end, int cutHole, int cutLength, Found found, bool[] failed, Func<int, bool> allow)
        {
            found.End[literal] = end;
            return Go(text, literal + 1, end, cutHole, cutLength, found, failed, allow);
        }

        /// <summary>Where literal i, begun at <paramref name="pos"/>, ends; -1 when it does not match there (`^` for the first).</summary>
        private int LiteralEnd(string text, int i, int pos, Found found)
        {
            if (i == 0 && pos != 0) return -1;
            int p = pos, tag = _firstTag[i];
            foreach (var item in _literals[i])
            {
                if (item.Text != null)
                {
                    if (p + item.Text.Length > text.Length || string.CompareOrdinal(text, p, item.Text, 0, item.Text.Length) != 0) return -1;
                    p += item.Text.Length;
                    continue;
                }
                // an opening tag `<[^/<>][^<>]*>`, a closing one `</[^<>]*>`: up to the first `>`
                if (p >= text.Length || text[p] != '<') return -1;
                int q = p + 1;
                if (item.Closing) { if (q >= text.Length || text[q] != '/') return -1; q++; }
                else { if (q >= text.Length || text[q] == '/' || text[q] == '<' || text[q] == '>') return -1; q++; }
                while (q < text.Length && text[q] != '<' && text[q] != '>') q++;
                if (q >= text.Length || text[q] != '>') return -1;
                found.Tags[tag++] = text.Substring(p, q + 1 - p);
                p = q + 1;
            }
            return p;
        }

        /// <summary>The end of a number slot (`[!v*` digits `]`) at <paramref name="at"/>; -1 when there is none.</summary>
        private static int SlotEnd(string text, int at)
        {
            if (!ExpansionPattern.SlotAt(text, at, out int end, out _)) return -1;
            return end;
        }
    }
}
