using System;
using UnityGameTranslator.Core;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>The clear text of a sentence written for a rich-text label, its terms in colour and the game's markup out (<see cref="PassagePreview"/>).</summary>
    internal static class PassagePreviewChecks
    {
        private static PreviewPassage P(int start, int length, string colour = "#00BCD4") => new PreviewPassage { Start = start, Length = length, Color = colour };

        public static void Run(Action<bool, string, string> check)
        {
            check(PassagePreview.Render("", new[] { P(0, 1) }) == "" && PassagePreview.Render(null, null) == "", "no text, no preview", "an empty line");
            check(PassagePreview.Render("Not enough coins!", null) == "Not enough coins!", "a text with no passage is the text", "nothing to colour");
            check(PassagePreview.Render("Not enough coins!", new[] { P(11, 5) }) == "Not enough <color=#00BCD4>coins</color>!", "a passage is wrapped in its colour", "the words a link reads today");
            check(PassagePreview.Render("a b c", new[] { P(0, 1, "#FF0000"), P(4, 1, "#00FF00") }) == "<color=#FF0000>a</color> b <color=#00FF00>c</color>",
                "several passages each in their own colour, given in any order", "the order of the text decides");
            check(PassagePreview.Render("a b c", new[] { P(4, 1, "#00FF00"), P(0, 1, "#FF0000") }) == "<color=#FF0000>a</color> b <color=#00FF00>c</color>", "…even when handed in reverse", "sorted here");
            check(PassagePreview.Render("ab", new[] { P(0, 1, "#111111"), P(1, 1, "#222222") }) == "<color=#111111>a</color><color=#222222>b</color>", "two passages touching are two", "no gap between them");

            // the game's markup is out, and the positions follow the characters
            check(PassagePreview.Render("<color=#FF0000>Red</color> and <b>bold</b>", null) == "Red and bold", "the game's tags are not in the preview", "it says what the sentence says; the field holds the characters");
            string raw = "<color=#FF0000>Star Coin</color> here";
            check(PassagePreview.Render(raw, new[] { P(15, 9) }) == "<color=#00BCD4>Star Coin</color> here",
                "a passage over words the game wrapped in tags is the words, not the tags", "positions are the clear text's");
            check(PassagePreview.Render("a <b>b</b> c", new[] { P(0, 8) }) == "<color=#00BCD4>a b</color> c",
                "a passage straddling a tag opens at its first shown character and closes at its last", "a <b>b</b> = 0..8");
            check(PassagePreview.Render("<b>x</b> y", new[] { P(0, 4) }) == "<color=#00BCD4>x</color> y",
                "a passage that begins inside a tag opens at the first character shown", "the colour would be lost on a character that is not drawn");
            check(PassagePreview.Render("a<b></b>c", new[] { P(1, 7) }) == "ac", "a passage wholly inside tags shows nothing and leaves no colour tag behind", "nothing to colour");

            // a sign that closes nothing is a character: the socle's rule of a tag
            string sheet = "Light<12" + (char)10 + "Overload>60";
            check(PassagePreview.Render(sheet, null) == sheet, "`<` and `>` on two lines close no tag and stay characters", "Markup.TagEnd: no tag spans a line break (a game's sheet compares with the signs themselves)");
            check(PassagePreview.Render("if a <b> c then", null) == "if a  c then", "…but on one line they ARE a tag, as the socle reads it", "what the rich text of the game would take for a tag too");
            check(PassagePreview.Render("Line one\n<b>two</b>\nthree", new[] { P(12, 3) }) == "Line one\n<color=#00BCD4>two</color>\nthree",
                "line breaks stay where they are", "the preview wraps as the sentence does");

            // positions in UTF-16 units: a pair of units is two
            string pair = "x\uD83D\uDE00y";
            check(PassagePreview.Render(pair, new[] { P(1, 2) }) == "x<color=#00BCD4>\uD83D\uDE00</color>y", "a surrogate pair is two units, coloured whole", "the socle's unit");

            // what is a bug of the caller is said, never repaired
            bool Throws(Action act) { try { act(); return false; } catch (ArgumentException) { return true; } }
            check(Throws(() => PassagePreview.Render("abc", new[] { P(2, 5) })), "a passage outside the text is refused", "the socle gives passages inside the text");
            check(Throws(() => PassagePreview.Render("abc", new[] { P(-1, 2) })) && Throws(() => PassagePreview.Render("abc", new[] { P(1, 0) })), "an empty or negative passage is refused", "a passage has a place and a length");
            check(Throws(() => PassagePreview.Render("abcd", new[] { P(0, 3), P(2, 2) })), "two passages that overlap are refused", "a word belongs to one term");
            check(Throws(() => PassagePreview.Render("abc", new[] { P(0, 1, "red") })) && Throws(() => PassagePreview.Render("abc", new[] { P(0, 1, null) })) && Throws(() => PassagePreview.Render("abc", new[] { P(0, 1, "#12345") })),
                "a colour that is not #RRGGBB is refused", "written into a tag a label parses: a bad one would draw as text");
        }
    }
}
