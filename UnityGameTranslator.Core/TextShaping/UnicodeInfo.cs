using System;
using System.Globalization;

namespace UnityGameTranslator.Core.TextShaping
{
    /// <summary>
    /// What a character IS — its general category, whether it is a letter, a digit, a mark, a
    /// space — from the Unicode tables generated into the mod (ShapingTables.g.cs), one version for
    /// all of them.
    ///
    /// 🔴 **Never the game's runtime.** <c>CharUnicodeInfo</c> and <c>char.IsLetter</c> answer from
    /// the tables of the .NET a game ships: Unicode 6 or 8 in an old Unity Mono, a corlib trimmed
    /// to half its size in another — a letter of a script added since is "not assigned" there, a
    /// combining mark a symbol. The same text would be read differently from one game to the next.
    /// Asked here, every game reads it the same, at the Unicode the mod is generated from
    /// (<see cref="ShapingTables.UnicodeVersion"/>). <c>CharacterRangeChecks</c> refuses the
    /// runtime's answers anywhere else.
    ///
    /// PURE by contract — linked into Core.Checks.
    /// </summary>
    internal static class UnicodeInfo
    {
        /// <summary>The general category of a code point (OtherNotAssigned when Unicode assigns none).</summary>
        internal static UnicodeCategory CategoryOf(int cp) => cp >= 0 && cp < LowCategory.Length ? LowCategory[cp] : SearchCategory(cp);

        // The first 256 code points, read once from the table: the question is asked of every letter of every text, and most
        // of what a game shows is there. Derived from the table, never written beside it.
        private static readonly UnicodeCategory[] LowCategory = LowCategories();

        private static UnicodeCategory[] LowCategories()
        {
            var low = new UnicodeCategory[256];
            for (int cp = 0; cp < low.Length; cp++) low[cp] = SearchCategory(cp);
            return low;
        }

        private static UnicodeCategory SearchCategory(int cp)
        {
            var runs = ShapingTables.GeneralCategories;
            int lo = 0, hi = runs.Length / 3 - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (cp < runs[mid * 3]) hi = mid - 1;
                else if (cp > runs[mid * 3 + 1]) lo = mid + 1;
                else return (UnicodeCategory)runs[mid * 3 + 2];
            }
            return UnicodeCategory.OtherNotAssigned;
        }

        /// <summary>The general category of the code point at <paramref name="i"/>, a surrogate pair read as one.</summary>
        internal static UnicodeCategory CategoryOf(string s, int i) => CategoryOf(CodePointAt(s, i));

        /// <summary>A combining mark: nonspacing, spacing or enclosing (Mn, Mc, Me).</summary>
        internal static bool IsMark(int cp)
        {
            var c = CategoryOf(cp);
            return c == UnicodeCategory.NonSpacingMark || c == UnicodeCategory.SpacingCombiningMark || c == UnicodeCategory.EnclosingMark;
        }

        /// <summary>A letter of any kind (Lu, Ll, Lt, Lm, Lo) — what <c>char.IsLetter</c> means.</summary>
        internal static bool IsLetter(int cp) => CategoryOf(cp) <= UnicodeCategory.OtherLetter;

        /// <summary>A decimal digit of any script (Nd) — what <c>char.IsDigit</c> means.</summary>
        internal static bool IsDigit(int cp) => CategoryOf(cp) == UnicodeCategory.DecimalDigitNumber;

        /// <summary>A letter or a decimal digit.</summary>
        internal static bool IsLetterOrDigit(int cp) => IsLetter(cp) || IsDigit(cp);

        /// <summary>A control character (Cc).</summary>
        internal static bool IsControl(int cp) => CategoryOf(cp) == UnicodeCategory.Control;

        /// <summary>Unicode's White_Space property — tab and line feed included, though they are controls.</summary>
        internal static bool IsWhiteSpace(int cp) => InRanges(ShapingTables.WhiteSpace, cp);

        /// <summary>
        /// A character UAX #29 keeps inside a number between two digits (Word_Break MidNum,
        /// MidNumLet, Single_Quote; rules WB11-12): the apostrophe of 3'000, the point, the comma,
        /// the Arabic thousands separator.
        /// </summary>
        internal static bool IsNumericJoiner(int cp) => InRanges(ShapingTables.NumericJoiners, cp);

        /// <summary>A digit as UAX #29 reads one (Word_Break Numeric).</summary>
        internal static bool IsWordNumeric(int cp) => InRanges(ShapingTables.WordNumeric, cp);

        /// <summary>Whether <paramref name="cp"/> falls in one of the sorted inclusive (first, last) pairs.</summary>
        internal static bool InRanges(int[] ranges, int cp)
        {
            int lo = 0, hi = ranges.Length / 2 - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (cp < ranges[mid * 2]) hi = mid - 1;
                else if (cp > ranges[mid * 2 + 1]) lo = mid + 1;
                else return true;
            }
            return false;
        }

        /// <summary>
        /// The character drawn in place of this one at a right-to-left level (rule L4) — Unicode's
        /// Bidi_Mirroring_Glyph: brackets, quotation marks, mathematical symbols; the code point
        /// itself when it has none.
        /// </summary>
        internal static int MirrorOf(int cp)
        {
            var pairs = ShapingTables.BidiMirrors;
            int lo = 0, hi = pairs.Length / 2 - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int key = pairs[mid * 2];
                if (cp < key) hi = mid - 1;
                else if (cp > key) lo = mid + 1;
                else return pairs[mid * 2 + 1];
            }
            return cp;
        }

        // The case of the FIRST letter of a text is the socle's (Common.Casing): one definition for the mod, the
        // Manager and the site. What follows is the case of a WHOLE text, which the socle does not hold.

        /// <summary>The whole text in capitals (full unconditional uppercase: « ß » gives « SS »). Language-independent, from the pinned Unicode.</summary>
        internal static string ToUpper(string text) => MapAll(text, CaseTables.UpperKeys, CaseTables.UpperValues, UpperLow);

        /// <summary>The whole text in small letters (unconditional lowercase, letter by letter: no final-sigma rule, which depends on the neighbours).</summary>
        internal static string ToLower(string text) => MapAll(text, CaseTables.SmallKeys, CaseTables.SmallValues, SmallLow);

        // The first 256 code points of each table, read once from the generated one: most of what a game shows is there, and
        // a binary search over every mapping for each letter is the cost of every text the index meets. Derived from the
        // table, never written beside it: the table stays the only source (an empty string = no mapping).
        private const int Low = 256;
        private static readonly string[] UpperLow = LowOf(CaseTables.UpperKeys, CaseTables.UpperValues);
        private static readonly string[] SmallLow = LowOf(CaseTables.SmallKeys, CaseTables.SmallValues);

        private static string[] LowOf(int[] keys, string[] values)
        {
            var low = new string[Low];
            for (int cp = 0; cp < Low; cp++)
            {
                int at = System.Array.BinarySearch(keys, cp);
                low[cp] = at >= 0 ? values[at] : "";
            }
            return low;
        }

        private static string MapAll(string text, int[] keys, string[] values, string[] low)
        {
            if (string.IsNullOrEmpty(text)) return text;
            System.Text.StringBuilder built = null;
            for (int i = 0; i < text.Length;)
            {
                int cp = CodePointAt(text, i);
                int length = cp > 0xFFFF ? 2 : 1;
                string mapped;
                if (cp < Low) mapped = low[cp].Length == 0 ? null : low[cp];
                else { int at = System.Array.BinarySearch(keys, cp); mapped = at >= 0 ? values[at] : null; }
                if (mapped != null)
                {
                    if (built == null) built = new System.Text.StringBuilder(text.Length + 4).Append(text, 0, i);
                    built.Append(mapped);
                }
                else if (built != null) built.Append(text, i, length);
                i += length;
            }
            return built == null ? text : built.ToString();
        }

        private static int CodePointAt(string s, int i)
        {
            char c = s[i];
            return char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? char.ConvertToUtf32(c, s[i + 1]) : c;
        }
    }
}
