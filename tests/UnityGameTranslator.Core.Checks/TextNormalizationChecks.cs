using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// What a text looks like once the decoration is set aside.
    ///
    /// ⚠ **The stake is a cache key and a contract with a model.** Every one of these answers ends
    /// up either as the key a translation is stored under — two spellings of the same sentence are
    /// two entries, and the second is paid for again — or as something a model is asked to give
    /// back untouched. A placeholder that comes back broken is a line the game refuses; a number
    /// pulled out of a hex colour is a colour the game no longer understands.
    ///
    /// ⚠ These answers are written from the rule as stated, not read back from the code. The code
    /// moved out of TranslatorCore on 2026-09-08 and moving it is exactly when a silent change
    /// would slip in.
    /// </summary>
    internal static class TextNormalizationChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            LineEndings(check);
            Numbers(check);
            TheKeyIsTheSocles(check);
            WhatTheKeyCosts(check);
            TagAndNumberSlots(check);
            Letters(check);
            ReadbackForm(check);
            Probes(check);
        }

        /// <summary>
        /// The two things the mod now says out loud at startup, because nobody had ever looked.
        /// Neither decides anything; both exist to turn a suspicion into a line in a log.
        /// </summary>
        private static void Probes(Action<bool, string, string> check)
        {
            // ── Is a game's alphabet hidden in a private area ─────────────────
            check(TextNormalization.IsPrivateUseOnly("\uE000\uE001\uE002"),
                "a text of nothing but private code points is one",
                "such a game shows nothing translated, and until now nothing said why");

            check(TextNormalization.IsPrivateUseOnly("\uE000 \uE001  \uE002"),
                "spacing rides along with them",
                "a line of icons separated by spaces is still a line of icons");

            // 🔴 The case that keeps this from crying wolf. Icon fonts are ordinary and common:
            // a button pictogram typed inside a sentence is not a game hiding its alphabet.
            check(!TextNormalization.IsPrivateUseOnly("Press \uE010 to jump"),
                "a pictogram inside a sentence is not",
                "that text carries letters and is translated normally — counting it would make every game look afflicted");

            check(!TextNormalization.IsPrivateUseOnly("Play") && !TextNormalization.IsPrivateUseOnly("123")
                  && !TextNormalization.IsPrivateUseOnly("") && !TextNormalization.IsPrivateUseOnly("   "),
                "and neither is a word, a number, nothing, or blanks",
                "only the presence of a private code point AND the absence of anything else is a signal");

            // ── The mod's own character tables, not the runtime's ─────────────
            //
            // A game's runtime may carry Unicode 6, or a corlib trimmed to half its size: the mod's
            // generated tables answer instead (UnicodeInfo). Their answers, against the standard's.
            var categories = new (int cp, System.Globalization.UnicodeCategory category)[]
            {
                ('A', System.Globalization.UnicodeCategory.UppercaseLetter), ('7', System.Globalization.UnicodeCategory.DecimalDigitNumber),
                (0x4E2D, System.Globalization.UnicodeCategory.OtherLetter), (0x0627, System.Globalization.UnicodeCategory.OtherLetter),
                (0x093F, System.Globalization.UnicodeCategory.SpacingCombiningMark), (0x0E49, System.Globalization.UnicodeCategory.NonSpacingMark),
                (0xE000, System.Globalization.UnicodeCategory.PrivateUse), (0x20000, System.Globalization.UnicodeCategory.OtherLetter),
                (0x0378, System.Globalization.UnicodeCategory.OtherNotAssigned),
            };
            var misread = new List<string>();
            foreach (var probe in categories)
                if (TextShaping.UnicodeInfo.CategoryOf(probe.cp) != probe.category) misread.Add($"U+{probe.cp:X4} read as {TextShaping.UnicodeInfo.CategoryOf(probe.cp)}");
            check(misread.Count == 0, "the mod's tables classify characters as Unicode does", string.Join(", ", misread));
            check(TextShaping.UnicodeInfo.IsWhiteSpace('\t') && TextShaping.UnicodeInfo.IsWhiteSpace(0x3000) && !TextShaping.UnicodeInfo.IsWhiteSpace('x')
                  && TextShaping.UnicodeInfo.IsDigit(0x0967) && TextShaping.UnicodeInfo.IsLetter(0x1E900),
                "space, digit and letter are Unicode's properties", "a tab is a space though a control; a Devanagari digit is a digit; an Adlam letter a letter");
        }

        private static void LineEndings(Action<bool, string, string> check)
        {
            check(TextNormalization.NormalizeLineEndings("a\r\nb") == "a\nb",
                "a Windows line ending becomes one newline",
                "the same sentence written on two systems has to be one key, not two");

            check(TextNormalization.NormalizeLineEndings("a\rb") == "a\nb",
                "and so does an old Mac one", "same reason, one platform further back");

            // 🔴 The order inside the method is the whole rule: \r first would leave \n\n behind.
            check(TextNormalization.NormalizeLineEndings("a\r\n\r\nb") == "a\n\nb",
                "two Windows breaks become two, never four",
                "replacing \\r before \\r\\n doubles every paragraph break in the file");

            check(TextNormalization.NormalizeLineEndings("") == ""
                  && TextNormalization.NormalizeLineEndings(null) == null,
                "nothing in, nothing out", "a text that is not there is not an error");
        }

        // The façade says what the socle says, on the 3 000 vectors it holds (produced by the mod's own function before the
        // function became a façade): the key, the numbers, and the text with its slots filled back.
        private static void TheKeyIsTheSocles(Action<bool, string, string> check)
        {
            string path = null;
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null && path == null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "common", "corpus", "data", "key-vectors.json");
                if (File.Exists(candidate)) path = candidate;
            }
            check(path != null, "the socle's key vectors are found", "this check reads them; without them, it proves nothing");
            if (path == null) return;

            int held = 0, differ = 0;
            string first = null;
            foreach (JArray row in (JArray)JObject.Parse(File.ReadAllText(path))["rows"])
            {
                string input = (string)row[0];
                string key = TextNormalization.ExtractNumbersToPlaceholders(TextNormalization.NormalizeLineEndings(input), out var numbers);
                var expected = ((JArray)row[2]).ToObject<List<string>>();
                string restored = TextNormalization.RestoreNumbersFromPlaceholders(key, numbers);
                bool same = key == (string)row[1] && string.Join("", numbers) == string.Join("", expected)
                            && key.Trim() == (string)row[3] && restored == (string)row[4];
                if (same) held++; else { differ++; first = first ?? input; }
            }
            check(differ == 0 && held >= 3000,
                $"the key a text gets, its numbers and its restored text are the socle's on {held} vectors" + (differ == 0 ? "" : $" ({differ} differ, the first: {first})"),
                "one rule written once; the mod's function is a façade over it");
        }

        // The key of a text is made on the path of EVERY text of every frame: this is what that costs, measured here so the
        // next change to it is compared with a number of this process, not with a feeling.
        private static void WhatTheKeyCosts(Action<bool, string, string> check)
        {
            var random = new Random(5);
            var texts = new List<string>();
            for (int i = 0; i < 20000; i++)
                texts.Add(i % 4 == 0 ? "Level " + random.Next(100) + " of " + random.Next(100) + ", " + random.Next(1000) + " gold"
                        : i % 4 == 1 ? "<color=#FF0000>Warning</color> " + random.Next(10) + "%"
                        : "Press the button to continue number " + (i % 7 == 0 ? "" : "none ") + "w" + i);
            int slots = 0;
            for (int pass = 0; pass < 2; pass++)   // the first pass warms the code; the second is the one reported
            {
                GC.Collect();
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                slots = 0;
                foreach (string text in texts)
                {
                    string key = TextNormalization.ExtractNumbersToPlaceholders(text, out var numbers);
                    slots += numbers.Count + key.Length % 2;
                }
                watch.Stop();
                if (pass == 1)
                    check(slots > 0,
                        $"MEASURED on {texts.Count} texts (a quarter with three numbers, a quarter with a coloured word and a percentage, the rest with none): {watch.Elapsed.TotalMilliseconds:F1} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1024} KB allocated",
                        "the key of a text, on the path of every text of every frame");
            }
        }

        private static void Numbers(Action<bool, string, string> check)
        {
            string one = TextNormalization.ExtractNumbersToPlaceholders("You have 3 apples", out var got);
            check(one == "You have [!v*0] apples" && got.Count == 1 && got[0] == "3",
                "a number leaves a slot behind",
                "the model never sees it, so it cannot change it — and one sentence with any number is one cache entry");

            check(TextNormalization.RestoreNumbersFromPlaceholders(one, got) == "You have 3 apples",
                "and the slot takes it back", "the round trip is the point; either half alone loses the line");

            string decimals = TextNormalization.ExtractNumbersToPlaceholders("3.5 and 3,5 and 50%", out var many);
            check(decimals == "[!v*0] and [!v*1] and [!v*2]" && many.Count == 3
                  && many[0] == "3.5" && many[1] == "3,5" && many[2] == "50%",
                "a decimal point, a decimal comma and a percent stay with their number",
                "splitting one of them makes two slots out of one value, and the sentence comes back wrong");

            // 🔴 The case a naive number pattern gets wrong every time.
            string colour = TextNormalization.ExtractNumbersToPlaceholders("<color=#FF0000>red</color>", out var none);
            check(colour == "<color=#FF0000>red</color>" && none.Count == 0,
                "the digits of a hex colour are not a number",
                "pulled out, the colour comes back as a slot and the game renders nothing");

            string already = TextNormalization.ExtractNumbersToPlaceholders("a [!v*0] b", out var again);
            check(already == "a [!v*0] b" && again.Count == 0,
                "the index of a slot is not a number either",
                "a second pass would nest slots and neither could be put back");

            // ⚠ The cast is not decoration: with two overloads, a bare null names neither, and the
            // compiler says so. Anything calling this with a null it does not type will not build.
            check(TextNormalization.RestoreNumbersFromPlaceholders("nothing here", new List<string>()) == "nothing here"
                  && TextNormalization.RestoreNumbersFromPlaceholders("nothing here", (List<string>)null) == "nothing here",
                "restoring nothing changes nothing", "a text with no slot is already finished");

            var byIndex = new Dictionary<int, string> { { 1, "seven" } };
            check(TextNormalization.RestoreNumbersFromPlaceholders("[!v*0] [!v*1]", byIndex) == "[!v*0] seven",
                "the dictionary form fills the slot it names and leaves the others",
                "it is fed by live values read one at a time, so it is normal for it to hold a gap");
        }

        // Lifting and restoring markup moved to the socle (Markup, 2026-09-23), with its cases. What
        // stays here is where the two kinds of slot meet — numbers are still this file's.
        private static void TagAndNumberSlots(Action<bool, string, string> check)
        {
            // ⚠ Two families of slot, two spellings, in the order a line goes through them: the
            // numbers when it is keyed, the tags only when it is sent (Backends.Prepare).
            string keyed = TextNormalization.ExtractNumbersToPlaceholders("<b>3</b>", out var n2);
            string both = UnityGameTranslator.Common.Markup.Extract(keyed, out var t2);
            check(both == "[!t*0][!v*0][!t*1]" && t2.Count == 2 && n2.Count == 1,
                "a number inside a tag gets its own kind of slot",
                "one spelling for both would make the two restorations fight over the same index");
        }

        private static void Letters(Action<bool, string, string> check)
        {
            check(TextNormalization.IsNumericOrSymbol("123") && TextNormalization.IsNumericOrSymbol(" 3.5 % "),
                "digits and symbols carry no language",
                "asking a model to translate them spends a call to get the same thing back");

            check(!TextNormalization.IsNumericOrSymbol("Play"),
                "a Latin word does", "the ordinary case, and the one everything else is measured against");

            check(!TextNormalization.IsNumericOrSymbol("遊ぶ") && !TextNormalization.IsNumericOrSymbol("한국"),
                "and so do Japanese and Korean", "the games that most need translating are these ones");

            check(!TextNormalization.IsNumericOrSymbol("Привет") && !TextNormalization.IsNumericOrSymbol("مرحبا")
                  && !TextNormalization.IsNumericOrSymbol("नमस्ते") && !TextNormalization.IsNumericOrSymbol("สวัสดी"),
                "Cyrillic, Arabic, Devanagari and Thai too",
                "four of the scripts an earlier version also listed by hand, as a belt against a runtime that misclassifies");

            // ⚠ **These pass on a healthy runtime whichever way the question is asked** — measured
            // 2026-09-08, and worth saying plainly: the earlier version answered correctly for all
            // of them too, because the categories it fell back on do know them. What they pin is
            // that no script needs naming for this to work, so nobody has to notice the next one.
            check(!TextNormalization.IsNumericOrSymbol("שלום") && !TextNormalization.IsNumericOrSymbol("Παίξε")
                  && !TextNormalization.IsNumericOrSymbol("Խաղալ") && !TextNormalization.IsNumericOrSymbol("თამაში"),
                "Hebrew, Greek, Armenian and Georgian are words",
                "none of the four was in the hand-written belt; if the belt were ever needed, they are what it did not cover");

            check(!TextNormalization.IsNumericOrSymbol("খেলা") && !TextNormalization.IsNumericOrSymbol("விளையாட")
                  && !TextNormalization.IsNumericOrSymbol("ಆಟ") && !TextNormalization.IsNumericOrSymbol("കളി"),
                "and so are Bengali, Tamil, Kannada and Malayalam",
                "the belt held Devanagari and none of its neighbours — one alphabet of India out of a dozen");

            check(!TextNormalization.IsNumericOrSymbol("ຫຼິ້ນ") && !TextNormalization.IsNumericOrSymbol("លេង")
                  && !TextNormalization.IsNumericOrSymbol("ကစား") && !TextNormalization.IsNumericOrSymbol("ጫወታ"),
                "and Lao, Khmer, Burmese and Ethiopic",
                "it held Thai and none of its neighbours either, for no reason anybody wrote down");

            // 🔴 **The one answer that actually changed, and the reason the question is now asked
            // the other way round.** Measured on 2026-09-08: the earlier version answered "nothing
            // to translate" here, and that is where its shape gave way — anything it could not
            // recognise fell towards silence. What cannot be classified must fall towards spending
            // a call instead, because one wasted call is visible and a skipped sentence is not.
            check(!TextNormalization.IsNumericOrSymbol("͸"),
                "a codepoint the runtime cannot classify counts as a letter",
                "a stripped Unicode table then costs calls instead of leaving a game untranslated with nothing said");

            check(TextNormalization.IsNumericOrSymbol("😀🎮"),
                "an emoji is a symbol, not a word",
                "judged by code point, so a surrogate pair is read whole rather than as two halves of nothing");

            // 🔴 **The second answer that changed, and it is a gain.** Measured 2026-09-08: read
            // by UTF-16 unit, a letter outside the basic plane is two surrogates and neither is a
            // letter, so the earlier version answered "nothing to translate" — for CJK extension B
            // among others, which is rare Han that real games do carry.
            check(!TextNormalization.IsNumericOrSymbol("𠀀𠀁") && !TextNormalization.IsNumericOrSymbol("𐌰𐌱"),
                "a letter outside the basic plane is still a letter",
                "rare Han and every archaic script used to read as symbols, because each was judged as two halves of nothing");

            // ⚠ **Four families that changed the other way, and they are the same decision, not a
            // loss.** Measured 2026-09-08: the earlier version translated these because its script
            // ranges happened to swallow the digit and punctuation blocks that sit beside those
            // letters. A digit is a digit and a full stop is a full stop, whatever the script —
            // which is exactly what asking by category rather than by block buys.
            check(TextNormalization.IsNumericOrSymbol("٣٤") && TextNormalization.IsNumericOrSymbol("०१"),
                "Arabic-Indic and Devanagari digits are digits",
                "Western digits were always ignored here; these were translated only by accident of a block");

            check(TextNormalization.IsNumericOrSymbol("।") && TextNormalization.IsNumericOrSymbol("。、"),
                "and a danda or an ideographic comma is punctuation",
                "the same accident, on the punctuation that sits in those blocks");

            check(TextNormalization.IsNumericOrSymbol("〇"),
                "and the ideographic zero is a number",
                "alone it is a digit; inside a date it travels with the characters around it, which are letters");

            check(TextNormalization.IsNaturalIdentity("[!v*0] / [!v*1]"),
                "a line of nothing but slots is the same in every language",
                "translated to itself it looks like a failed call; it is not one, and must not be retried");

            check(TextNormalization.IsNaturalIdentity("<b>100%</b>"),
                "and so is one of nothing but markup and digits", "the tags are stripped before the question is asked");

            check(!TextNormalization.IsNaturalIdentity("<[!v*0] Speed x[!v*1]\nOverload>[!v*2]"),
                "but a sheet's `<` and, lines later, `>` are signs, not a tag hiding the words between them",
                "read as one tag, the words were stripped and the sheet judged to hold none: nothing would be asked for it");

            check(!TextNormalization.IsNaturalIdentity("Level [!v*0]"),
                "one word is enough to make it a sentence",
                "otherwise a real line would be dropped for carrying a number");

            // 🔴 Where the two answers to "is there a letter" actually diverge, frozen so the
            // divergence is a fact rather than an impression. A private-use codepoint is one of
            // OUR shaped glyphs: NormalizeForReadbackMatch counts it as a letter (that is what
            // lets a shaped word be recognised coming back), and this one does not — it is in no
            // range listed and char.IsLetter says no. A word rendered ENTIRELY as ligatures would
            // therefore be refused at every door into translation, before the readback path ever
            // sees it. Undecided on purpose: changing it changes what four guards let through.
            check(TextNormalization.IsNumericOrSymbol("\uE000\uE001"),
                "a text of nothing but shaped glyphs reads as symbols here",
                "while the readback form counts the same codepoints as letters — the one place the two disagree");


            // ⚠ **A known limitation, pinned so it is a decision rather than a surprise.** A game
            // whose font maps its whole alphabet into the private-use area — some do, with custom
            // encodings — shows text this reads as symbols throughout, so nothing of it is ever
            // translated. Unchanged by the move to categories: the seven ranges did not cover that
            // area either. Telling our own glyphs from a game's needs more than a codepoint.
            check(TextNormalization.NormalizeForReadbackMatch("\uE000\uE001") != null,
                "and the readback form gives it one",
                "a conjunct IS letters, which is what makes a shaped word recognisable when the game hands it back");
        }

        private static void ReadbackForm(Action<bool, string, string> check)
        {
            // What the form is FOR: recognising a text the game has just shown us back, after it
            // has been decorated, renumbered or re-wrapped on the way.
            check(TextNormalization.NormalizeForReadbackMatch("<b>Hello</b>") == "hello",
                "markup drops out of the readback form",
                "the game hands back its own decoration and the text underneath has to be recognisable");

            check(TextNormalization.NormalizeForReadbackMatch("Level 3") == "level #"
                  && TextNormalization.NormalizeForReadbackMatch("Level [!v*0]") == "level #",
                "a number and the slot it came from collapse onto the same token",
                "the game re-injects the value, so the two forms are one sentence — that is the whole reason the form exists");

            check(TextNormalization.NormalizeForReadbackMatch("Hello   world") == "hello world",
                "runs of whitespace become one", "a re-wrapped line is the same line");

            check(TextNormalization.NormalizeForReadbackMatch("{Hello} [world]") == "hello world",
                "braces and brackets are decoration", "games add and remove them around the same words");

            check(TextNormalization.NormalizeForReadbackMatch("3") == null
                  && TextNormalization.NormalizeForReadbackMatch("x2") == null,
                "a short numeric or symbolic text has no readback form",
                "they all collapse onto each other, and matching on that would swap two unrelated lines");

            // 🔴 What IsLetter alone gets wrong, and what it cost: a vowel sign is not a letter to
            // it, so कि and บ้าน counted one letter, fell under the threshold, were never indexed,
            // went to the AI, and their own translation came back in as a Hindi→Hindi key.
            check(TextNormalization.NormalizeForReadbackMatch("कि से") != null,
                "a combining vowel sign counts as part of its word",
                "counted out, every short Indic or Thai text falls below the threshold and is never recognised");

            check(TextNormalization.NormalizeForReadbackMatch("บ้าน") != null,
                "and so does a Thai tone mark", "same rule, same family of loss");
        }
    }
}
