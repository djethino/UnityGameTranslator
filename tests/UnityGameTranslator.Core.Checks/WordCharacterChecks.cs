using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// « Is this character part of a word? » is asked four ways in the mod and the socle, and they are NOT one question:
    ///
    /// | reading | asks | called by |
    /// |---|---|---|
    /// | <c>Common.WordGlue.IsGlued</c> | may a TERM begin or end here: is the character written stuck into words (letters of a script that spaces its words, digits, their marks)? | the finding of links in a text (the socle) |
    /// | <c>ShapingTables.LineBreakClasses</c> | UAX #14: where may a LINE break? Per pair of characters; per character, which class | the line breaker (wrapping, and the composition's edges) |
    /// | <c>DisplayMatch.IsContent</c> | is this a CONTENT character of a line the composition cuts (not glue: a letter, mark, digit — a script with no space included)? | the cut into pieces (<c>Composed</c>) |
    /// | <c>TextNormalization.IsWordCategory</c> | does this look like a LETTER (letter, mark, private use) for counting letters of a text and for the space between two translated words? | read-back detection, the join's spacing |
    ///
    /// **Same question, two answers written by hand**: <c>WordGlue.IsGlued</c> and the line-break class — the socle's own note says
    /// the first IS the second read as yes/no. Held equal on every code point below; the socle may then read the table once.
    /// **Different questions on purpose**: a content character of a CUT includes the ideographs (they are the words of a script
    /// that writes no space: the cut finds its pieces among them), a glued one does not (a term may begin between two of them).
    /// What they disagree on is listed below, short, and read: a change of it is a Unicode moved to or a rule changed, and
    /// somebody must look.
    ///
    /// ⚠ Every reading goes through <see cref="UnicodeInfo"/> / the generated tables of the mod — never the game's runtime
    /// (<c>CharacterRangeChecks</c> refuses <c>char.IsLetter</c> and <c>CharUnicodeInfo</c> anywhere in the Core).
    /// </summary>
    internal static class WordCharacterChecks
    {
        private static readonly int[] GluedClasses =
        {
            ShapingTables.LineBreak.AI, ShapingTables.LineBreak.AK, ShapingTables.LineBreak.AL, ShapingTables.LineBreak.AP,
            ShapingTables.LineBreak.AS, ShapingTables.LineBreak.CM, ShapingTables.LineBreak.H2, ShapingTables.LineBreak.H3,
            ShapingTables.LineBreak.HL, ShapingTables.LineBreak.JL, ShapingTables.LineBreak.JT, ShapingTables.LineBreak.JV,
            ShapingTables.LineBreak.NU, ShapingTables.LineBreak.VF, ShapingTables.LineBreak.VI, ShapingTables.LineBreak.ZWJ,
        };

        private static int ClassOf(int cp)
        {
            var runs = ShapingTables.LineBreakClasses;
            int lo = 0, hi = runs.Length / 3 - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (cp < runs[mid * 3]) hi = mid - 1;
                else if (cp > runs[mid * 3 + 1]) lo = mid + 1;
                else return runs[mid * 3 + 2];
            }
            return ShapingTables.LineBreak.XX;
        }

        public static void Run(Action<bool, string, string> check)
        {
            var disagree = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var gluedVsClass = new List<string>();
            int looked = 0;
            for (int cp = 0; cp < 0x110000; cp++)
            {
                if (cp >= 0xD800 && cp <= 0xDFFF) continue;
                looked++;
                string s = char.ConvertFromUtf32(cp);
                var category = UnicodeInfo.CategoryOf(cp);
                bool glued = WordGlue.IsGlued(cp);
                bool lineBreakGlued = Array.IndexOf(GluedClasses, ClassOf(cp)) >= 0;
                bool content = DisplayMatch.IsContent(s, 0);
                bool letterLike = TextNormalization.IsWordCategory(category);

                if (glued != lineBreakGlued && gluedVsClass.Count < 5) gluedVsClass.Add("U+" + cp.ToString("X4"));

                // Only the general category of the two sides is kept: the table is read by a person, in words.
                if (content && !glued) Add(disagree, "content, not glued", category);
                if (glued && !content) Add(disagree, "glued, not content", category);
                if (content && !letterLike) Add(disagree, "content, not a letter-like character", category);
                if (letterLike && !content) Add(disagree, "letter-like character, not content", category);
            }

            check(gluedVsClass.Count == 0,
                $"WordGlue.IsGlued and the line-break classes agree on all {looked} code points" + (gluedVsClass.Count == 0 ? "" : ", not on " + string.Join(", ", gluedVsClass)),
                "the same data, read twice: the socle's note says so, and this is what holds it (one reading can then replace the other)");

            // The disagreements that are meant, read once (Unicode 18.0.0). A change of any count is a table moved or a rule changed.
            // (Unicode 18.0.0, pinned with every table of the project.)
            var expected = new SortedDictionary<string, int>(StringComparer.Ordinal)
            {
                ["content, not a letter-like character: DecimalDigitNumber"] = 770,   // digits: content of a cut, and a digit beside a letter is spaced (NeedsSpace adds them); the letter-like reading counts letters of a text, digits are not
                ["content, not a letter-like character: EnclosingMark"] = 13,   // marks that enclose a letter
                ["content, not a letter-like character: LetterNumber"] = 562,   // Roman numerals, Hangzhou numerals…: numbers written as letters
                ["content, not a letter-like character: OtherNumber"] = 915,   // fractions, circled digits…
                ["content, not glued: DecimalDigitNumber"] = 10,   // full-width digits (class ID): written without a space
                ["content, not glued: LetterNumber"] = 16,   // number letters of ideographic scripts (class ID)
                ["content, not glued: LowercaseLetter"] = 26,   // full-width latin small letters (class ID)
                ["content, not glued: ModifierLetter"] = 31,   // ideographic and kana modifiers (class ID / CJ)
                ["content, not glued: NonSpacingMark"] = 154,   // marks of scripts that write no space (class CM there is glued; these are others)
                ["content, not glued: OtherLetter"] = 125258,   // ideographs, kana, Hangul syllables of the unspaced blocks, Thai, Lao, Khmer, Myanmar: THE words of a script that writes no space — a cut finds its pieces among them, a term may begin between two
                ["content, not glued: OtherNumber"] = 77,   // ideographic numbers (class ID)
                ["content, not glued: SpacingCombiningMark"] = 59,   // vowel signs of scripts that write no space
                ["content, not glued: UppercaseLetter"] = 26,   // full-width latin capitals (class ID)
                ["glued, not content: ConnectorPunctuation"] = 4,   // line-break class AL for some connectors: stuck into words for a term, glue between pieces for a cut
                ["glued, not content: Control"] = 59,   // controls the line breaker folds into a word (class CM): the cut takes the game's invisible characters out beside tags (WithoutControls)
                ["glued, not content: DashPunctuation"] = 2,   // class AL dashes
                ["glued, not content: Format"] = 149,   // format characters (class CM / AL): invisible
                ["glued, not content: MathSymbol"] = 987,   // signs the line breaker calls alphabetic (class AL): never content of a line
                ["glued, not content: ModifierSymbol"] = 114,   // idem
                ["glued, not content: OtherPunctuation"] = 181,   // idem
                ["glued, not content: OtherSymbol"] = 4897,   // symbols and pictographs (class AL / ID-alphabetic): glue between pieces, not words
                ["letter-like character, not content: PrivateUse"] = 137468,   // private use: the mod's own markers (a number slot, a tag) are private-use characters, glue for the cut; the letter-like reading keeps them because shaped right-to-left text lives there
            };
            var differences = new List<string>();
            foreach (var kv in disagree)
                if (!expected.TryGetValue(kv.Key, out int was) || was != kv.Value)
                    differences.Add($"{kv.Key}: {kv.Value} (read as {(expected.TryGetValue(kv.Key, out was) ? was.ToString() : "absent")})");
            foreach (var kv in expected)
                if (!disagree.ContainsKey(kv.Key)) differences.Add($"{kv.Key}: gone (read as {kv.Value})");
            check(differences.Count == 0,
                "the four readings of « part of a word » disagree where they are meant to, and only there (" + disagree.Count + " groups, listed and read in this file)"
                + (differences.Count == 0 ? "" : " — CHANGED: " + string.Join("; ", differences)),
                "a count that moves is a Unicode moved to or a rule changed: somebody must read it again");
        }

        private static void Add(SortedDictionary<string, int> into, string kind, UnicodeCategory category)
        {
            string key = kind + ": " + category;
            into.TryGetValue(key, out int n);
            into[key] = n + 1;
        }
    }
}
