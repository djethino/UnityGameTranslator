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
    /// **Same question, but no longer the same answer** (the socle, 0a7440c): <c>WordGlue.IsGlued</c> is the line-break class read as yes/no
    /// AND a Word_Break value that is a word's own — UAX #14 answers « where may a LINE break », which glued 6 388 signs to letters. What is
    /// held, on every code point below: WordGlue never sticks where the line breaker does not (the inclusion), and where the line breaker
    /// sticks and WordGlue does not, the groups « line-break glued, not WordGlue » say what those characters are, one group at a time.
    /// <b>The Core reads WordGlue nowhere itself</b> — only through the socle's <c>LinkFinding.Find</c> (<c>LineWriter</c>, a person's correction or a
    /// retranslation) — and reads the line breaker directly (the composition's edges, the whole-word rule of the templates, the fit of a text):
    /// the line breaker's answers did not change, so neither did the cut.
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

                // WordGlue is a LINE-BREAK class that is glued AND a Word_Break value that is a word's own (the socle, 0a7440c): never glued where the line
                // breaker does not glue; where it glues and WordGlue does not, the signs and tags UAX #14 sticks to letters (listed below)
                if (glued && !lineBreakGlued && gluedVsClass.Count < 5) gluedVsClass.Add("U+" + cp.ToString("X4"));
                if (lineBreakGlued && !glued) Add(disagree, "line-break glued, not WordGlue", category);

                // Only the general category of the two sides is kept: the table is read by a person, in words.
                if (content && !glued) Add(disagree, "content, not glued", category);
                if (glued && !content) Add(disagree, "glued, not content", category);
                if (content && !letterLike) Add(disagree, "content, not a letter-like character", category);
                if (letterLike && !content) Add(disagree, "letter-like character, not content", category);
            }

            check(gluedVsClass.Count == 0,
                $"WordGlue.IsGlued holds only where the line-break classes glue, on all {looked} code points" + (gluedVsClass.Count == 0 ? "" : ", not on " + string.Join(", ", gluedVsClass)),
                "the inclusion that is left of « the same data read twice »: a character WordGlue sticks into a word is one the line breaker sticks too; the converse is the group « line-break glued, not WordGlue » below");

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
                ["content, not glued: ModifierLetter"] = 45,   // ideographic and kana modifiers (class ID / CJ), and 14 the line breaker glues (U+3035, the Small Kana Extension's tone marks): Word_Break Katakana or Other, kana is not a word's own letter
                ["content, not glued: NonSpacingMark"] = 154,   // marks of scripts that write no space (class CM there is glued; these are others)
                ["content, not glued: OtherLetter"] = 125734,   // ideographs, kana, Hangul syllables of the unspaced blocks, Thai, Lao, Khmer, Myanmar, and (476, new) the Khitan small script, U+18B00 on: THE words of a script that writes no space — a cut finds its pieces among them, a term may begin between two
                ["content, not glued: OtherNumber"] = 914,   // ideographic numbers (class ID: 77), and 837 the line breaker glues (², ³, ¼, ⑤, ⁹, ₂): Word_Break Other, not a number written in a word — a term may stand against them
                ["content, not glued: SpacingCombiningMark"] = 59,   // vowel signs of scripts that write no space
                ["content, not glued: UppercaseLetter"] = 26,   // full-width latin capitals (class ID)
                ["glued, not content: ConnectorPunctuation"] = 4,   // line-break class AL for some connectors: stuck into words for a term, glue between pieces for a cut
                ["glued, not content: Format"] = 149,   // format characters (class CM / AL): invisible
                ["glued, not content: ModifierSymbol"] = 57,   // the modifier signs Unicode counts in a word (Word_Break ALetter: ¸, ˂ to ˅, ˒ to ˗, tone letters): glued for a term, glue between pieces for a cut
                ["glued, not content: OtherPunctuation"] = 6,   // the punctuation Unicode counts in a word: Armenian apostrophe and emphasis marks (U+055A to 055C, 055E), Hebrew geresh (U+05F3), Arabic decimal separator (U+066B)
                ["glued, not content: OtherSymbol"] = 130,   // the circled and squared Latin letters (U+24B6 to 24E9, U+1F130 to 1F189): Word_Break ALetter, letters in a symbol's shape
                // WHERE THE SOCLE'S NEW WORD READING (0a7440c: the line-break class AND a Word_Break that is a word's own) STICKS LESS THAN THE LINE BREAKER, read one group at a time:
                ["line-break glued, not WordGlue: Control"] = 59,   // C0, DEL and C1 controls: UAX #14 folds them into a word (class CM); no control is a word's letter
                ["line-break glued, not WordGlue: DashPunctuation"] = 2,   // U+2015 and U+2E1A (class AL): a dash is not a letter
                ["line-break glued, not WordGlue: MathSymbol"] = 987,   // < = > ~ ¬ × ÷ and the arrows and operators the line breaker calls alphabetic: signs, not letters (a term beside `<b>` or `=` is found)
                ["line-break glued, not WordGlue: ModifierLetter"] = 14,   // U+3035 and the Small Kana Extension's tone marks: kana, which Word_Break gives to Katakana, a script that writes no space
                ["line-break glued, not WordGlue: ModifierSymbol"] = 57,   // ^ ` ¨ ¯ ´ and the like: signs
                ["line-break glued, not WordGlue: OtherLetter"] = 476,   // the Khitan small script (U+18B00 to 18CFF): written without spaces, like the ideographs
                ["line-break glued, not WordGlue: OtherNumber"] = 837,   // superscripts and subscripts, fractions, circled and parenthesised numbers: Word_Break Other, not the digits of a word
                ["line-break glued, not WordGlue: OtherPunctuation"] = 175,   // # & * @ § ¶ and the rest: the signs a term is written between (a term in `*bold*` was not found)
                ["line-break glued, not WordGlue: OtherSymbol"] = 4767,   // © ® ¦ and the pictographs: signs, not letters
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
