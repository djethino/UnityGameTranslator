using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// An empty element at the edge of a text — the residue of a reveal that moved a tag along a sentence — is not part of the sentence:
    /// the file holds one line for it, and the game's two ways of ending (the tag left in place, the animation skipped) both answer.
    /// Read on three sentences a real game wrote, reduced; the keys held both ways, as a file of today and as a file written before.
    /// </summary>
    internal static class TagResidueChecks
    {
        private const string Empty = "<color=#00000000></color>";

        public static void Run(Action<bool, string, string> check)
        {
            WhatIsResidue(check);
            BothEndsAnswer(check);
            WhatItDoesNotTouch(check);
            TheKeyIsStoredBare(check);
        }

        private static TranslationEntry Line(string value) => new TranslationEntry { Value = value, Tag = "A" };

        private static string Asked(Dictionary<string, TranslationEntry> store, string shown)
        {
            var look = TextGate.Lookup(shown, false, store, true, null, null, DisplayMatch.For(store));
            return look.Outcome == GateOutcome.Hit ? look.Value : null;
        }

        private static void WhatIsResidue(Action<bool, string, string> check)
        {
            string Split(string text) => TagResidue.Split(text, out string head, out string bare, out string tail) ? head + "|" + bare + "|" + tail : "-";
            check(Split("Can you help?" + Empty) == "|Can you help?|" + Empty, "an empty element at the end is residue", Split("Can you help?" + Empty));
            check(Split(Empty + "Can you help?") == Empty + "|Can you help?|", "…and at the start", Split(Empty + "Can you help?"));
            check(Split("<b></b>Go<i></i><color=red></color>") == "<b></b>|Go|<i></i><color=red></color>",
                "…several in a row, whatever their names and attributes: no tag is named", Split("<b></b>Go<i></i><color=red></color>"));
            check(Split("Can <b></b>you help?") == "-", "an empty element in the middle is not touched", Split("Can <b></b>you help?"));
            check(Split("Go<b>x</b>") == "-" && Split("Go<b></i>") == "-" && Split("Go<br/>") == "-",
                "…nor an element with something in it, a pair that does not close itself, a self-closing tag", "words stay words");
            check(Split(Empty) == "-" && Split("") == "-" && Split(null) == "-", "a text that is only an empty element has no words to be the same as", "nothing left");
        }

        private static void BothEndsAnswer(Action<bool, string, string> check)
        {
            const string S1 = "The earthquake destroyed [!v*0] of the wind tubines.", F1 = "Le séisme a détruit [!v*0] des éoliennes.";
            const string S2 = " I also got injured during the earthquake.", F2 = " J'ai aussi été blessé lors du séisme.";
            const string S3 = " Can you get [!v*0] medicine and [!v*1] tools?", F3 = " Peux-tu récupérer [!v*0] médicaments et [!v*1] outils ?";

            // the file as today's mod writes it: the words, bare
            var bare = new Dictionary<string, TranslationEntry> { [S1] = Line(F1), [S2] = Line(F2), [S3] = Line(F3) };
            // the file as it was written before: the key as the animation ended, the empty tag after it, in the translation too
            var old = new Dictionary<string, TranslationEntry> { [S1 + Empty] = Line(F1 + Empty), [S2 + Empty] = Line(F2 + Empty), [S3] = Line(F3) };

            foreach (var (name, store) in new[] { ("a bare key", bare), ("a key written with the residue", old) })
            {
                check(Asked(store, "The earthquake destroyed 2 of the wind tubines." + Empty) == "Le séisme a détruit 2 des éoliennes." + Empty,
                    name + ": the sentence the animation LEFT with its tag is answered, its own tag after the translation", Asked(store, "The earthquake destroyed 2 of the wind tubines." + Empty));
                check(Asked(store, "The earthquake destroyed 2 of the wind tubines.") == "Le séisme a détruit 2 des éoliennes.",
                    name + ": the sentence the player SKIPPED, with no tag, is answered, with none", Asked(store, "The earthquake destroyed 2 of the wind tubines."));
                check(Asked(store, " I also got injured during the earthquake." + Empty) == F2 + Empty && Asked(store, " I also got injured during the earthquake.") == F2,
                    name + ": a sentence with no number, both ends", Asked(store, " I also got injured during the earthquake.") ?? "miss");
                check(Asked(store, " Can you get 3 medicine and 2 tools?") == " Peux-tu récupérer 3 médicaments et 2 outils ?"
                      && Asked(store, " Can you get 3 medicine and 2 tools?" + Empty) == " Peux-tu récupérer 3 médicaments et 2 outils ?" + Empty,
                    name + ": a sentence with two numbers, both ends", Asked(store, " Can you get 3 medicine and 2 tools?" + Empty) ?? "miss");
            }

            // another empty tag than the key's: the same words
            check(Asked(old, "The earthquake destroyed 2 of the wind tubines.<b></b>") == "Le séisme a détruit 2 des éoliennes.<b></b>",
                "a key written with one empty tag answers the same words under another", Asked(old, "The earthquake destroyed 2 of the wind tubines.<b></b>"));

            // a key that is the sentence and its empty element is not a LONGER text: a sentence the player skipped is not held as the beginning of it
            var display = DisplayMatch.For(old);
            check(!display.BeginsLonger("The earthquake destroyed [!v*0] of the wind tubines.") && !display.BeginsLonger(" I also got injured during the earthquake."),
                "a sentence the file holds with an empty tag after it is not 'the beginning of a longer text'", "so a skipped sentence is answered at once, not when its reveal is given up");
            var longer = new Dictionary<string, TranslationEntry> { ["Go west" + Empty] = Line("Va à l'ouest" + Empty), ["Go west, then north"] = Line("Va à l'ouest, puis au nord") };
            check(DisplayMatch.For(longer).BeginsLonger("Go west"), "…and a really longer text still is", "the guard is kept");

            // no line is made: asking changes nothing in the file
            check(old.Count == 3 && bare.Count == 3, "nothing is written by asking: no second line for the other end", old.Count + " / " + bare.Count);
        }

        private static void WhatItDoesNotTouch(Action<bool, string, string> check)
        {
            var store = new Dictionary<string, TranslationEntry>
            {
                ["Can you help?"] = Line("Peux-tu aider ?"),
                ["Go west" + Empty] = Line("Va à l'ouest" + Empty),
                ["Stay"] = new TranslationEntry { Value = "Stay", Tag = "A" },
            };
            check(Asked(store, "Can you help?") == "Peux-tu aider ?", "the exact line still answers by its own rung", "unchanged");
            check(Asked(store, "Can you<b></b> help?") == null, "an empty element in the MIDDLE of a text makes it another text", "only the edges are residue");
            check(Asked(store, "Can you help?<b>x</b>") == null, "…and an element with something in it", "words are words");
            check(Asked(store, "Go east" + Empty) == null, "other words under the same empty tag are not answered", "the words decide");
            check(Asked(store, "Stay" + Empty) is null or "Stay" + Empty, "a line the file keeps as it is stays as it is (key = value: whatever answers, it shows the text unchanged)", Asked(store, "Stay" + Empty) ?? "miss");
        }

        private static void TheKeyIsStoredBare(Action<bool, string, string> check)
        {
            // TranslatorCore.AddToCache is the one door that creates a line: the residue is taken off the key AND the value there, before the line
            // is looked for — so the line a file already holds is not made a second time. Read off the source (it cannot be called without a game).
            string core = FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "TranslatorCore.cs"));
            if (core == null)
            {
                check(true, "TranslatorCore.cs is not beside this repository: AddToCache was not read", "UnityGameTranslator.Core/TranslatorCore.cs");
                return;
            }
            string source = System.IO.File.ReadAllText(core);
            int at = source.IndexOf("public static void AddToCache(", StringComparison.Ordinal);
            string body = at < 0 ? "" : source.Substring(at, Math.Min(2600, source.Length - at));
            int strip = body.IndexOf("TagResidue.Split(normalizedKey", StringComparison.Ordinal);
            int exists = body.IndexOf("store.ContainsKey(normalizedKey)", StringComparison.Ordinal);
            check(strip > 0 && exists > strip && body.Contains("normalizedValue = TagResidue.Core(normalizedValue)", StringComparison.Ordinal),
                "a line is stored under the bare words, the value bare too, before the file is asked whether it holds it", "AddToCache strips the key and the value, then looks");
        }
    }
}
