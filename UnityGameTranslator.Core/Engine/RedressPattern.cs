using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// What a key of the redress-with-holes rung asks of a text, found WITHOUT a regular expression.
    ///
    /// The key's text without its tags is literal runs and holes: `^lit(hole)lit(hole)…lit$`. A hole is a VALUE (a number slot
    /// of the line, else any run of characters on one line, the shortest first), a value BETWEEN BRACKETS that the game may
    /// have taken (`[value]`, else `value`), or a KEYWORD between asterisks that the game shows with both or with none.
    ///
    /// 🔴 **Why not the pattern engine.** Each hole tries its ends one after the other and, at a failure, goes back and tries the
    /// next: with short literals met many times in the text (` - `), the same literal at the same place is tried again for every
    /// way the holes before it were cut — a number of tries that multiplies with the length of the text at each hole. Measured
    /// here: six holes against 231 characters that do not end right, 419 ms (on the machine of the checks, a compiled engine; an
    /// IL2CPP game interprets). A game froze 688 s on such a pattern. And one pattern per key tried: 2.3 KB kept for each, 3 000
    /// keys beginning alike = 7 MB, 24 MB allocated, 30 ms the first time.
    ///
    /// Here the ends of each hole are tried in the SAME order the engine tries them, and a literal that cannot begin at a position
    /// is remembered as such: nothing after a hole depends on how the text before it was cut (no hole refers back to another),
    /// so that answer holds for every way of reaching it. The first cut found is the engine's first match, exactly (the check
    /// compares both on random patterns and texts); the cost is bounded by holes × positions × ends of a hole. A key costs its
    /// literals and kinds, a few bytes.
    ///
    /// Pure by contract: linked by Core.Checks. Characters are compared as they are (ordinal), no digit and no class of the
    /// runtime: a number slot is `[!v*` and ASCII digits and `]`, which is what the mod writes.
    /// </summary>
    internal sealed class RedressPattern
    {
        internal enum HoleKind { Value, Bracketed, Keyword }

        /// <summary>Where each hole's value stands in the text, and how the game showed it.</summary>
        internal sealed class Found
        {
            public int[] Start, End;     // the value (a keyword: with its asterisks); a bracketed value: inside the brackets when they are kept
            public bool[] Taken;         // a bracketed value the game showed WITHOUT its brackets
            public string[] Stars;       // a keyword: "*" when it was shown with its asterisks, else ""
            public Found(int holes) { Start = new int[holes]; End = new int[holes]; Taken = new bool[holes]; Stars = new string[holes]; }
        }

        private readonly string[] _literals;   // holes + 1
        private readonly HoleKind[] _kinds;
        private readonly string[] _words;      // a keyword's word

        public RedressPattern(IList<string> literals, IList<HoleKind> kinds, IList<string> words)
        {
            if (literals.Count != kinds.Count + 1 || words.Count != kinds.Count) throw new ArgumentException("one more literal than holes");
            _literals = new string[literals.Count]; literals.CopyTo(_literals, 0);
            _kinds = new HoleKind[kinds.Count]; kinds.CopyTo(_kinds, 0);
            _words = new string[words.Count]; words.CopyTo(_words, 0);
        }

        public int HoleCount => _kinds.Length;

        public Found Find(string text)
        {
            var found = new Found(_kinds.Length);
            var failed = new bool[(_kinds.Length + 1) * (text.Length + 1)];
            return Go(text, 0, 0, found, failed) ? found : null;
        }

        private bool Go(string text, int literal, int pos, Found found, bool[] failed)
        {
            int n = text.Length;
            int memo = literal * (n + 1) + pos;
            if (failed[memo]) return false;
            string lit = _literals[literal];
            // `^` for the first literal; the others begin where the hole before them ended
            bool ok = (literal != 0 || pos == 0) && pos + lit.Length <= n && string.CompareOrdinal(text, pos, lit, 0, lit.Length) == 0;
            int p = pos + lit.Length;
            // the last literal ends the pattern: `$` is the end of the text, or just before its final line break
            if (ok && literal == _kinds.Length) ok = p == n || (p == n - 1 && text[p] == '\n');
            if (!ok) { failed[memo] = true; return false; }
            if (literal == _kinds.Length) return true;

            switch (_kinds[literal])
            {
                case HoleKind.Value:
                    if (Value(text, literal, p, found, failed, false, false)) return true;
                    break;
                case HoleKind.Bracketed:
                    // `\[(value)\]`, then `(value)` without them
                    if (p < n && text[p] == '[' && Value(text, literal, p + 1, found, failed, true, false)) return true;
                    if (Value(text, literal, p, found, failed, false, true)) return true;
                    break;
                case HoleKind.Keyword:
                {
                    string word = _words[literal];
                    // `(\*?)word\k<s>`: with its asterisks first, then with none
                    if (p < n && text[p] == '*' && At(text, p + 1, word) && p + 1 + word.Length < n && text[p + 1 + word.Length] == '*')
                    {
                        found.Start[literal] = p; found.End[literal] = p + word.Length + 2; found.Stars[literal] = "*"; found.Taken[literal] = false;
                        if (Go(text, literal + 1, p + word.Length + 2, found, failed)) return true;
                    }
                    if (At(text, p, word))
                    {
                        found.Start[literal] = p; found.End[literal] = p + word.Length; found.Stars[literal] = ""; found.Taken[literal] = false;
                        if (Go(text, literal + 1, p + word.Length, found, failed)) return true;
                    }
                    break;
                }
            }
            failed[memo] = true;
            return false;
        }

        /// <summary>
        /// One value from <paramref name="at"/>: a number slot of the line first, else the shortest run of characters on one line.
        /// <paramref name="inBrackets"/>: it must be followed by `]`, which belongs to the hole.
        /// </summary>
        private bool Value(string text, int literal, int at, Found found, bool[] failed, bool inBrackets, bool taken)
        {
            int n = text.Length;
            bool Try(int end)
            {
                int next = end;
                if (inBrackets)
                {
                    if (end >= n || text[end] != ']') return false;
                    next = end + 1;
                }
                found.Start[literal] = at; found.End[literal] = end; found.Taken[literal] = taken; found.Stars[literal] = null;
                return Go(text, literal + 1, next, found, failed);
            }
            int slot = SlotEnd(text, at);
            if (slot > 0 && Try(slot)) return true;
            for (int c = at + 1; c <= n && text[c - 1] != '\n'; c++)
                if (Try(c)) return true;
            return false;
        }

        /// <summary>The end of a number slot (`[!v*` digits `]`) at <paramref name="at"/>; -1 when there is none.</summary>
        private static int SlotEnd(string text, int at)
        {
            const string open = "[!v*";
            if (!At(text, at, open)) return -1;
            int i = at + open.Length, digits = i;
            while (i < text.Length && text[i] >= '0' && text[i] <= '9') i++;
            return i > digits && i < text.Length && text[i] == ']' ? i + 1 : -1;
        }

        private static bool At(string text, int p, string s) => p >= 0 && p + s.Length <= text.Length && string.CompareOrdinal(text, p, s, 0, s.Length) == 0;
    }
}
