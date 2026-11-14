using System;
using System.Collections.Generic;
using System.Globalization;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// A key of the file, read as a pattern of the line the game shows once it has expanded it (rung "expansion").
    ///
    /// The key is its text exactly, with TOKENS in it: a keyword between asterisks (`*Word*`) and a number slot (`{[!v*N]}` as
    /// the game's format writes it, or `[!v*N]`). What the game shows in their place is dressed: a keyword with tags before and
    /// after it and its asterisks shown or gone (both or none); a slot with the value's tags around it, a sign the number pass
    /// took before them and a `%` after. The rest of the line is exactly the key's. This finds the shown line's parts, so the
    /// translation can be dressed the same way.
    ///
    /// Found WITHOUT the regular expression the rung used to build for each key it tried: the same first match, the alternatives
    /// tried in the same order (the longest run of tags first, the asterisks first, the sign first, the `%` first), a position
    /// where a part cannot begin remembered as such. No class of the runtime: white space is the socle's (<c>KeyChars</c>), a
    /// number slot is `[!v*` and ASCII digits and `]`, a tag is `&lt;` to `&gt;` with no `&lt;` or `&gt;` between.
    ///
    /// Pure by contract: linked by Core.Checks.
    /// </summary>
    internal sealed class ExpansionPattern
    {
        internal enum PartKind { Keyword, Slot }

        /// <summary>What the key holds besides its literal text, in order.</summary>
        internal struct Part
        {
            public PartKind Kind;
            public int Start, Length;     // in the text it was read from
            public string Word;           // a keyword's word
            public int Slot;              // a slot's number
        }

        /// <summary>The shown line's parts.</summary>
        internal sealed class Found
        {
            public string Lead, Trail;                 // the white space around the line
            public string[] Before, After, Star;       // a keyword: its tags before, after, and "*" when shown with its asterisks
            public string[] Value;                     // a slot: what stands in its place, dress and sign and percent with it
            public Found(int parts) { Before = new string[parts]; After = new string[parts]; Star = new string[parts]; Value = new string[parts]; }
        }

        private readonly string[] _literals;
        private readonly Part[] _parts;

        /// <summary>The tokens of a text, left to right, never overlapping — `*Word*`, `{[!v*N]}`, `[!v*N]`.</summary>
        public static List<Part> Parts(string text)
        {
            var parts = new List<Part>();
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '*')
                {
                    int j = i + 1;
                    while (j < text.Length && text[j] != '*' && text[j] != '{' && text[j] != '}' && text[j] != '[' && text[j] != ']' && text[j] != '\n') j++;
                    if (j > i + 1 && j < text.Length && text[j] == '*')
                    {
                        parts.Add(new Part { Kind = PartKind.Keyword, Start = i, Length = j - i + 1, Word = text.Substring(i + 1, j - i - 1) });
                        i = j + 1;
                        continue;
                    }
                }
                else if (c == '{' && SlotAt(text, i + 1, out int end, out int number) && end < text.Length && text[end] == '}')
                {
                    parts.Add(new Part { Kind = PartKind.Slot, Start = i, Length = end + 1 - i, Slot = number });
                    i = end + 1;
                    continue;
                }
                else if (c == '[' && SlotAt(text, i, out end, out number))
                {
                    parts.Add(new Part { Kind = PartKind.Slot, Start = i, Length = end - i, Slot = number });
                    i = end;
                    continue;
                }
                i++;
            }
            return parts;
        }

        /// <summary>A number slot (`[!v*` digits `]`) at <paramref name="at"/>: where it ends, and its number.</summary>
        internal static bool SlotAt(string text, int at, out int end, out int number)
        {
            end = -1; number = 0;
            const string open = "[!v*";
            if (at < 0 || at + open.Length > text.Length || string.CompareOrdinal(text, at, open, 0, open.Length) != 0) return false;
            int i = at + open.Length, digits = i;
            long value = 0;
            while (i < text.Length && text[i] >= '0' && text[i] <= '9') { value = Math.Min(value * 10 + (text[i] - '0'), int.MaxValue); i++; }
            if (i == digits || i >= text.Length || text[i] != ']') return false;
            end = i + 1; number = (int)value;
            return true;
        }

        public ExpansionPattern(string body)
        {
            var parts = Parts(body);
            _parts = parts.ToArray();
            _literals = new string[_parts.Length + 1];
            int at = 0;
            for (int i = 0; i < _parts.Length; i++) { _literals[i] = body.Substring(at, _parts[i].Start - at); at = _parts[i].Start + _parts[i].Length; }
            _literals[_parts.Length] = body.Substring(at);
        }

        public int PartCount => _parts.Length;

        /// <summary>The key's tokens, in order.</summary>
        public IReadOnlyList<Part> Tokens => _parts;

        public Found Find(string shown)
        {
            int lead = 0;
            while (lead < shown.Length && KeyChars.IsSpace(shown[lead])) lead++;
            var found = new Found(_parts.Length) { Lead = shown.Substring(0, lead) };
            var failed = new bool[(_parts.Length + 1) * (shown.Length + 1)];
            return Go(shown, 0, lead, found, failed) ? found : null;
        }

        private bool Go(string shown, int piece, int pos, Found found, bool[] failed)
        {
            int n = shown.Length;
            int memo = piece * (n + 1) + pos;
            if (failed[memo]) return false;
            string lit = _literals[piece];
            if (pos + lit.Length > n || string.CompareOrdinal(shown, pos, lit, 0, lit.Length) != 0) { failed[memo] = true; return false; }
            int p = pos + lit.Length;
            if (piece == _parts.Length)
            {
                // `(\s*)$`: the rest is white space
                for (int i = p; i < n; i++) if (!KeyChars.IsSpace(shown[i])) { failed[memo] = true; return false; }
                found.Trail = shown.Substring(p);
                return true;
            }
            bool ok = _parts[piece].Kind == PartKind.Keyword ? Keyword(shown, piece, p, found, failed) : Slot(shown, piece, p, found, failed);
            if (!ok) failed[memo] = true;
            return ok;
        }

        // `(TagRun)(\*?)word\2(TagRun)`: the longest run of tags first, with its asterisks first, the longest run after first
        private bool Keyword(string shown, int piece, int p, Found found, bool[] failed)
        {
            string word = _parts[piece].Word;
            foreach (int beforeEnd in TagRunEnds(shown, p))
                foreach (bool star in new[] { true, false })
                {
                    int at = beforeEnd;
                    if (star) { if (at >= shown.Length || shown[at] != '*') continue; at++; }
                    if (!At(shown, at, word)) continue;
                    at += word.Length;
                    if (star) { if (at >= shown.Length || shown[at] != '*') continue; at++; }
                    foreach (int afterEnd in TagRunEnds(shown, at))
                    {
                        found.Before[piece] = shown.Substring(p, beforeEnd - p);
                        found.Star[piece] = star ? "*" : "";
                        found.After[piece] = shown.Substring(at, afterEnd - at);
                        if (Go(shown, piece + 1, afterEnd, found, failed)) return true;
                    }
                }
            return false;
        }

        // `(-?TagRun)(\[!v\*\d+\])(TagRun%?)`: the sign first, the longest run first, the percent first
        private bool Slot(string shown, int piece, int p, Found found, bool[] failed)
        {
            var signs = p < shown.Length && shown[p] == '-' ? new[] { 1, 0 } : new[] { 0 };
            foreach (int sign in signs)
                foreach (int beforeEnd in TagRunEnds(shown, p + sign))
                {
                    if (!SlotAt(shown, beforeEnd, out int slotEnd, out _)) continue;
                    foreach (int afterEnd in TagRunEnds(shown, slotEnd))
                    {
                        if (afterEnd < shown.Length && shown[afterEnd] == '%')
                        {
                            found.Value[piece] = shown.Substring(p, afterEnd + 1 - p);
                            if (Go(shown, piece + 1, afterEnd + 1, found, failed)) return true;
                        }
                        found.Value[piece] = shown.Substring(p, afterEnd - p);
                        if (Go(shown, piece + 1, afterEnd, found, failed)) return true;
                    }
                }
            return false;
        }

        /// <summary>Where a run of tags from <paramref name="at"/> may end, the longest first: after each tag, down to none.</summary>
        private static List<int> TagRunEnds(string text, int at)
        {
            var ends = new List<int> { at };
            int p = at;
            while (p < text.Length && text[p] == '<')
            {
                int close = p + 1;
                while (close < text.Length && text[close] != '<' && text[close] != '>') close++;
                if (close >= text.Length || text[close] != '>') break;
                p = close + 1;
                ends.Add(p);
            }
            ends.Reverse();
            return ends;
        }

        private static bool At(string text, int p, string s) => p >= 0 && p + s.Length <= text.Length && string.CompareOrdinal(text, p, s, 0, s.Length) == 0;
    }
}
