using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The ways a game shows a line of the file that the file does not write: the indexes are made by EVENTS
    /// (a file, a replaced cache, a line that arrives), and the case is Unicode's, the pinned version's.
    /// </summary>
    internal static class DisplayMatchChecks
    {
        private static TranslationEntry Line(string value, string tag = "A") => new TranslationEntry { Value = value, Tag = tag };

        public static void Run(Action<bool, string, string> check)
        {
            WhenTheIndexLearns(check);
            WhatCaseIs(check);
            WhatIsNotAnswered(check);
            TheBeginningOfALongerText(check);
            WhatACounterKeeps(check);
            TheDigitIsTheTablesNotTheRuntimes(check);
            TheScansAreTheOldPatterns(check);
            ATemplateAnswersWhereverItIsHeld(check);
            TheIndexIsNotMadeAgainForEachLine(check);
            WhatKeepingUnknownWordsCosts(check);
            WhenAKeptLineReadsBetterWhole(check);
            WhenAnOpenHoleKeepsAName(check);
            WhatAnOpenHoleCosts(check);
            ASlotThatIsAnEntryOfAList(check);
            ASlotsAloneNeedNoText(check);
            WhatClosedSlotsCost(check);
            WhatTemplatesAsPiecesCost(check);
            WhatTheHoledRungCosts(check);
            TheSearchIsTheEnginesMatch(check);
            TheExpansionReadingIsTheEngines(check);
            TheDoorsTellTheIndex(check);
            WhatItCosts(check);
        }

        private static void WhenTheIndexLearns(Action<bool, string, string> check)
        {
            var store = new Dictionary<string, TranslationEntry> { ["Bedroom"] = Line("Chambre") };
            var display = new DisplayMatch(store);
            check(display.ByCase("BEDROOM") == "CHAMBRE", "a line the file held at the start is answered by case", "the indexes are made with the store");

            store["Kitchen"] = Line("Cuisine");
            check(display.ByCase("KITCHEN") == null, "a line that arrived and was NOT told is not yet known to the index",
                "no count, no search: an index moves on an event, and the doors that add a line say so (the check below holds them to it)");
            display.Added("Kitchen");
            check(display.ByCase("KITCHEN") == "CUISINE", "told, it is answered", "the event is what moves the index");

            store.Clear();
            store["Garden"] = Line("Jardin");
            display.Rebuild();
            check(display.ByCase("BEDROOM") == null && display.ByCase("GARDEN") == "JARDIN",
                "a store replaced as a whole is indexed again, what is gone is gone", "a merge's result put in the cache");

            store["Garden"] = Line("Verger");
            check(display.ByCase("GARDEN") == "VERGER", "a line whose words change under the same key needs no event",
                "the index holds keys; the translation is read from the store at the lookup");
            store["Garden"] = Line("", "H");
            check(display.ByCase("GARDEN") == null, "a line emptied is no longer answered", "a capture waiting for a translation answers nothing");
            store["Garden"] = Line("Garden", "S");
            check(display.ByCase("GARDEN") == null, "a line the game must keep as it is is not answered", "tag S");
        }

        private static void WhatCaseIs(Action<bool, string, string> check)
        {
            // The mapping is the pinned Unicode's, unconditional: no language's rule, no runtime's.
            var store = new Dictionary<string, TranslationEntry>
            {
                ["Straße"] = Line("Rue"),
                ["Ελλάδα"] = Line("Grèce"),
                ["Мир"] = Line("Monde"),
                ["\U00010428x"] = Line("Deseret"),
            };
            var display = new DisplayMatch(store);
            check(display.ByCase("STRASSE") == "RUE", "a capital sharp s is two letters, found as the key writes it in small ones", "full uppercase mapping (SpecialCasing, unconditional)");
            check(display.ByCase("ΕΛΛΆΔΑ") == "GRÈCE", "Greek in capitals finds its key", "no list of scripts: the table says");
            check(display.ByCase("МИР") == "MONDE", "Cyrillic too", "the same table");
            check(display.ByCase("\U00010400X") == "DESERET", "a letter outside the first plane is read as one, never cut", "a half of a surrogate pair is a broken string");

            var caseless = new Dictionary<string, TranslationEntry> { ["星の硬貨"] = Line("Pièce") };
            var none = new DisplayMatch(caseless);
            check(none.ByCase("星の硬貨") == null, "a script with no case has no case variant", "nothing indexed, nothing answered");
            check(none.ByCase(null) == null && none.ByCase("") == null, "no text, no answer", "nothing thrown");
        }

        private static void WhatIsNotAnswered(Action<bool, string, string> check)
        {
            var store = new Dictionary<string, TranslationEntry> { ["Bedroom"] = Line("Bedroom") };
            var display = new DisplayMatch(store);
            check(display.ByCase("BEDROOM") == null, "a line equal to its own key is no translation to put in another case", "the file says « no change »");
            var whole = new DisplayMatch(new Dictionary<string, TranslationEntry> { ["Strength"] = Line("Force"), ["Agility"] = Line("Agilité") });
            check(whole.Composed("Strength", out _) == null && whole.Composed("Strength Agility", out int pieces) == "Force Agilité" && pieces == 2,
                "a line that is ONE entry is the ladder's, not the composition's; two entries are two pieces", "the rung answers what no rung above knew");
            check(display.ByLineBreak("a\nb") == null && display.ByLineBreak("ab") == null,
                "a text with no break, or with breaks nobody knows, answers nothing", "");
        }

        private static void TheBeginningOfALongerText(Action<bool, string, string> check)
        {
            var store = new Dictionary<string, TranslationEntry>
            {
                ["Sun Room"] = Line("Salle du Soleil"),
                ["Sun"] = Line("Soleil"),
                ["Moon"] = Line("", "H"),
                ["Zebra"] = Line("Zèbre"),
            };
            var display = new DisplayMatch(store);
            check(display.BeginsLonger("Sun") && display.BeginsLonger("Su") && display.BeginsLonger("S") && display.BeginsLonger("Moo"),
                "a text that begins a longer key of the file is the beginning of a text — translated or not",
                "a longer text the file knows IS what may be being typed (a capture with nothing in it too)");
            check(!display.BeginsLonger("Sun Room") && !display.BeginsLonger("Zebra") && !display.BeginsLonger("Sunny") && !display.BeginsLonger("sun") && !display.BeginsLonger("SUN") && !display.BeginsLonger(""),
                "a whole key, a text that begins nothing, another case, no text: not a beginning",
                "ordinal: the rung for case is another question, and a whole text is a text");
            store["Sunrise"] = Line("Lever");
            check(!display.BeginsLonger("Sunrise") && display.BeginsLonger("Sunr") == false, "a line that arrives and is not told is not yet known", "an event moves the index");
            display.Added("Sunrise");
            check(display.BeginsLonger("Sunr") && display.BeginsLonger("Sunris") && !display.BeginsLonger("Sunrise"),
                "told, it is — the order is kept with the new key in it", "the keys that begin alike are neighbours, one by one as they come");
            store.Clear();
            store["Aa"] = Line("x"); store["Ab"] = Line("y"); store["Abc"] = Line("z");
            display.Rebuild();
            check(display.BeginsLonger("A") && display.BeginsLonger("Ab") && !display.BeginsLonger("Abc") && !display.BeginsLonger("Sun"),
                "a store replaced as a whole is read again, in order, once", "what is gone is gone");
        }

        private static void WhatItCosts(Action<bool, string, string> check)
        {
            // A file of 100 000 lines built here (no real text): short phrases of invented words, and a text of about
            // 2 000 characters the game assembles from them. Composed runs on a text nothing else recognised, so on the
            // path of every new text a scene shows.
            const int lines = 100000;   // words, and a third as many two-word phrases beside them
            var store = new Dictionary<string, TranslationEntry>(lines);
            var random = new Random(11);
            string Word(int k) => "w" + k.ToString(System.Globalization.CultureInfo.InvariantCulture);
            for (int i = 0; i < lines; i++)
            {
                store[Word(i)] = Line("t" + i);
                if (i % 3 == 0) store[Word(i) + " " + Word(random.Next(lines))] = Line("p" + i);
            }
            var keys = new List<string>(store.Keys);

            // RETAINED, not allocated: what stays in memory once the garbage is gone.
            long heldBefore = GC.GetTotalMemory(true);
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var display = new DisplayMatch(store);
            double indexMs = watch.Elapsed.TotalMilliseconds;
            long indexMb = (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / 1048576;
            long retainedMb = (GC.GetTotalMemory(true) - heldBefore) / 1048576;
            GC.KeepAlive(display);

            string Text(int pieces, bool withUnknown)
            {
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < pieces; i++)
                {
                    if (i > 0) sb.Append(i % 7 == 0 ? "\n" : " | ");
                    sb.Append(withUnknown && i == pieces / 2 ? "zzzunknown" : Word(random.Next(lines)));
                }
                return sb.ToString();
            }
            double Time(string text, out long bytes, out bool answered)
            {
                GC.Collect();
                long b0 = GC.GetAllocatedBytesForCurrentThread();
                var w = System.Diagnostics.Stopwatch.StartNew();
                answered = display.Composed(text, out _) != null;
                w.Stop();
                bytes = GC.GetAllocatedBytesForCurrentThread() - b0;
                return w.Elapsed.TotalMilliseconds;
            }

            // Three sizes, a text every piece of which is known and the same with ONE unknown word at its very END —
            // the worst case for the cut, which has walked the whole text before it fails.
            var report = new System.Text.StringBuilder();
            bool allRight = true;
            double worstMs = 0;
            foreach (int chars in new[] { 200, 2000, 20000 })
            {
                int pieces = chars / 8;
                string known = Text(pieces, false), unknownAtEnd = Text(pieces, false) + " | zzzunknown";
                double knownMs = Time(known, out long knownBytes, out bool knownAnswered);
                double againMs = Time(known, out _, out _);
                double lateMs = Time(unknownAtEnd, out long lateBytes, out bool lateAnswered);
                allRight &= knownAnswered && !lateAnswered;
                worstMs = Math.Max(worstMs, Math.Max(knownMs, lateMs));
                report.Append($"{known.Length} chars: known {knownMs:F1} ms / {knownBytes / 1024} KB, again {againMs:F3} ms, unknown at the end {lateMs:F1} ms / {lateBytes / 1024} KB; ");
            }

            // a line added: its key enters the indexes and the kept cuts are forgotten
            store["w999999 w999998"] = Line("added");
            var w2 = System.Diagnostics.Stopwatch.StartNew();
            display.Added("w999999 w999998");
            double addMs = w2.Elapsed.TotalMilliseconds;

            check(allRight,
                $"MEASURED on {lines} synthetic lines: {report}the indexes of the whole file made once in {indexMs:F0} ms, {indexMb} MB allocated and {retainedMb} MB RETAINED; one line added {addMs:F3} ms",
                "Composed answers only when every piece is known; its cost grows with the text, once per text and per change of the file, then it is read from a table");

            // 🔴 The indexes are all made AT LOAD (nothing at the first use: a spike in the game is worse than the same cost
            // in a load), so they are held to the cost of the load itself: what reading THE SAME FILE costs, measured here
            // in the same process — never a number of milliseconds of one machine. Written 2026-11-14 on the lead's ruling
            // (analyse/smart-suivi-mod.md « Chargement »): the aim is half of what reading the file costs, in time and in what
            // they allocate. Allocation is steady (about a quarter); the time is not — measured at 0.47 to 0.53 of the read on
            // the same code on this machine, which is noise, so the time is held at three quarters. ⚠ **It is the ALLOCATION ceiling
            // (half of the read's) that holds the rule**: a time ceiling relaxed at every brush holds nothing, so this one does not
            // move again without the lead (2026-11-14).
            var json = new JObject();
            TranslationFileEntries.WriteInto(json, store);
            string fileText = json.ToString(Newtonsoft.Json.Formatting.None);
            GC.Collect();
            // The quickest of three of each: one run of either is at the mercy of the machine, the quickest is what the code costs.
            double readMs = double.MaxValue, remadeMs = indexMs;
            long readMb = 0;
            for (int run = 0; run < 3; run++)
            {
                long readAllocated0 = GC.GetAllocatedBytesForCurrentThread();
                var readWatch = System.Diagnostics.Stopwatch.StartNew();
                var reread = TranslationFileEntries.ReadAll(JObject.Parse(fileText));
                readMs = Math.Min(readMs, readWatch.Elapsed.TotalMilliseconds);
                readMb = (GC.GetAllocatedBytesForCurrentThread() - readAllocated0) / 1048576;
                GC.KeepAlive(reread);
                var remake = System.Diagnostics.Stopwatch.StartNew();
                display.Rebuild();
                remadeMs = Math.Min(remadeMs, remake.Elapsed.TotalMilliseconds);
            }
            indexMs = remadeMs;
            check(indexMs * 4 <= readMs * 3 && indexMb * 2 <= readMb,
                $"the indexes cost less than reading the same file — at most three quarters of its time, half of its allocation: {indexMs:F0} ms and {indexMb} MB against {readMs:F0} ms and {readMb} MB",
                "built at load, so the load pays them — and a load already blocks the game's main thread; this ceiling is what keeps the next rung from doubling it unnoticed");

            // The same file with a tenth of its lines carrying tags and a number slot (rich text: most of what the case, markup,
            // composition and redress rungs index with more work). A line with tags costs several times a plain one to index.
            // Held to the same half as the plain file (2026-11-14, on the lead's ruling: the ratchet that stood here at 0.64 was not
            // the end state). Measured 88 MB against 201 (0.44) once the case, markup and composition rungs stopped building a
            // pattern and a map for each key and lifted a key's tags once instead of three times. The time is not held here.
            for (int i = 0; i < lines; i += 10)
                store["<b>" + Word(i) + "</b> [!v*0] <i>" + Word(random.Next(lines)) + "</i>"] = Line("<b>t" + i + "</b> [!v*0] <i>u" + i + "</i>");
            var tagged = new JObject();
            TranslationFileEntries.WriteInto(tagged, store);
            string taggedText = tagged.ToString(Newtonsoft.Json.Formatting.None);
            long taggedReadMb = 0;
            for (int run = 0; run < 2; run++)
            {
                long r0 = GC.GetAllocatedBytesForCurrentThread();
                GC.KeepAlive(TranslationFileEntries.ReadAll(JObject.Parse(taggedText)));
                taggedReadMb = (GC.GetAllocatedBytesForCurrentThread() - r0) / 1048576;
            }
            GC.Collect();
            long t0 = GC.GetAllocatedBytesForCurrentThread();
            var taggedDisplay = new DisplayMatch(store);
            long taggedMb = (GC.GetAllocatedBytesForCurrentThread() - t0) / 1048576;
            GC.KeepAlive(taggedDisplay);
            check(taggedMb * 2 <= taggedReadMb,
                $"with a tenth of the lines carrying tags and a slot, the indexes allocate at most half of what the read does: {taggedMb} MB against {taggedReadMb} MB",
                "rich text costs the indexes several times a plain line: the rungs that read it do so without a pattern and lift a key's tags once");
        }

        // The redress rung with holes builds one pattern per key it tries, once, and keeps it. A game whose lines share a first
        // word (a hundred thousand lines: « Gain … », « Deal … ») makes a text try every key that begins so — measured here with
        // 3 000 keys that all begin alike, on the first text that tries them all, then on another one.
        private static void WhatTheHoledRungCosts(Action<bool, string, string> check)
        {
            const int same = 3000;
            var store = new Dictionary<string, TranslationEntry>();
            for (int i = 0; i < 50000; i++) store["w" + i] = Line("t" + i);
            for (int i = 0; i < same; i++)
                store["Gain [!v*0] <b>w" + i + "</b> now"] = Line("Gagner [!v*0] <b>w" + i + "</b> maintenant");
            var display = new DisplayMatch(store);
            GC.Collect();
            long held0 = GC.GetTotalMemory(true);
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string first = display.ByRedressHoles("Gain <color=#FFFFFF>[!v*0]</color> zz yy");
            double firstMs = watch.Elapsed.TotalMilliseconds;
            long firstKb = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / 1024;
            GC.Collect();
            long retainedKb = (GC.GetTotalMemory(true) - held0) / 1024;
            watch.Restart();
            string second = display.ByRedressHoles("Gain <color=#FFFFFF>[!v*0]</color> qq rr");
            double secondMs = watch.Elapsed.TotalMilliseconds;
            check(first == null && second == null,
                $"MEASURED: a text that tries {same} keys beginning alike — first time {firstMs:F0} ms and {firstKb} KB allocated, {retainedKb} KB RETAINED by their patterns; another such text {secondMs:F1} ms",
                "one pattern per key tried, built once and kept: what a first text of a scene costs in a file whose lines begin alike");

            // …and the other cost of a pattern: backtracking. A key with six holes and short literals (` - `), against a text of
            // a hundred and fifty characters made of such literals that ends otherwise: the pattern tries every way to cut it.
            var hard = new Dictionary<string, TranslationEntry>
            {
                ["Log [!v*0] - [!v*1] - [!v*2] - [!v*3] - [!v*4] - [!v*5] - <b>end</b>"] = Line("Journal [!v*0] - [!v*1] - [!v*2] - [!v*3] - [!v*4] - [!v*5] - <b>fin</b>"),
            };
            var hardDisplay = new DisplayMatch(hard);
            string text = "Log " + string.Join(" - ", Enumerable.Repeat("ab", 40)) + " - <color=#FFFFFF>stop</color>";
            watch.Restart();
            string hardAnswer = hardDisplay.ByRedressHoles(text);
            double hardMs = watch.Elapsed.TotalMilliseconds;
            check(hardAnswer == null,
                $"MEASURED: six holes between short literals against a text of {text.Length} characters that does not end right: {hardMs:F1} ms",
                "the pattern engine backtracks over every way of cutting the text at each hole");
        }

        // The search that replaced the pattern engine for the redress-with-holes rung finds the engine's own match: the same
        // spans, or both find none — on patterns and texts drawn at random from a small alphabet of the things that make a pattern
        // ambiguous (short literals met many times, slots, brackets, asterisks, line breaks). The engine is built here from the
        // recipe the rung used before: that is the reference, and it is not in the mod any more.
        private static void TheSearchIsTheEnginesMatch(Action<bool, string, string> check)
        {
            var random = new Random(20261114);
            string[] literals = { "", " - ", "-", " ", "a", "ab", "[", "]", "*", "x ", "\n" };
            string[] pieces = { "a", "ab", " - ", "-", " ", "[", "]", "*", "[!v*0]", "[!v*12]", "word", "*word*", "x ", "\n", "b" };
            int trials = 4000, matched = 0, differ = 0;
            string first = null;
            for (int t = 0; t < trials; t++)
            {
                int holes = random.Next(0, 4);
                var lits = new List<string>(); var kinds = new List<RedressPattern.HoleKind>(); var words = new List<string>();
                var rx = new System.Text.StringBuilder("^");
                for (int i = 0; i < holes; i++)
                {
                    string lit = literals[random.Next(literals.Length)];
                    lits.Add(lit); rx.Append(Regex.Escape(lit));
                    var kind = (RedressPattern.HoleKind)random.Next(3);
                    kinds.Add(kind); words.Add(kind == RedressPattern.HoleKind.Keyword ? "word" : null);
                    const string value = @"\[!v\*[0-9]+\]|[^\n]+?";
                    string n = i.ToString();
                    if (kind == RedressPattern.HoleKind.Keyword) rx.Append("(?<v" + n + ">(?<s" + n + ">\\*?)word\\k<s" + n + ">)");
                    else if (kind == RedressPattern.HoleKind.Bracketed) rx.Append("(?:\\[(?<v" + n + ">" + value + ")\\]|(?<c" + n + ">" + value + "))");
                    else rx.Append("(?<v" + n + ">" + value + ")");
                }
                string last = literals[random.Next(literals.Length)];
                lits.Add(last); rx.Append(Regex.Escape(last)).Append('$');
                var engine = new Regex(rx.ToString());
                var search = new RedressPattern(lits, kinds, words);

                var text = new System.Text.StringBuilder();
                int length = random.Next(0, 9);
                for (int k = 0; k < length; k++) text.Append(pieces[random.Next(pieces.Length)]);
                string subject = text.ToString();
                // half of the texts are made to fit: the pattern's own literals around pieces
                if (random.Next(2) == 0)
                {
                    text.Clear();
                    for (int i = 0; i < holes; i++) text.Append(lits[i]).Append(pieces[random.Next(pieces.Length)]);
                    text.Append(last);
                    subject = text.ToString();
                }

                var m = engine.Match(subject);
                var f = search.Find(subject);
                bool same = m.Success == (f != null);
                if (same && m.Success)
                {
                    matched++;
                    for (int i = 0; i < holes && same; i++)
                    {
                        var kept = m.Groups["v" + i];
                        var g = kept.Success ? kept : m.Groups["c" + i];
                        same = g.Index == f.Start[i] && g.Index + g.Length == f.End[i] && (kind(kinds[i]) != 2 || m.Groups["s" + i].Value == f.Stars[i])
                               && (kinds[i] != RedressPattern.HoleKind.Bracketed || f.Taken[i] == !kept.Success);
                    }
                }
                if (!same) { differ++; first = first ?? "pattern " + rx + " text " + subject.Replace("\n", "\\n"); }
            }
            check(differ == 0 && matched > 300,
                $"the search finds the engine's own match on {trials} random patterns and texts ({matched} of them match)" + (differ == 0 ? "" : $"; {differ} differ, the first: {first}"),
                "the same spans, the same shown asterisks, the same brackets taken: or the answers of the rung would move");
        }

        private static int kind(RedressPattern.HoleKind k) => k == RedressPattern.HoleKind.Keyword ? 2 : (int)k;

        // The reading of a shown line against a key (ExpansionPattern) finds what the pattern the rung used to build for each key
        // found: the same lead, tags, asterisks, values and trail, or none — on keys and shown lines drawn at random from the
        // pieces that make it ambiguous (tags, asterisks, signs, percents, slots, spaces). The pattern is built here from the
        // old recipe: it is the reference, and it is not in the mod any more.
        private static void TheExpansionReadingIsTheEngines(Action<bool, string, string> check)
        {
            var random = new Random(20261115);
            string[] literals = { "", " ", ": ", "a", "ab", " - ", "(", ")", ".", "x " };
            string[] dresses = { "", "<b>", "<color=#FFFFFF>", "<b><i>", "</b>" };
            string[] words = { "w", "ab", "x y" };
            var part = new System.Text.RegularExpressions.Regex(@"\*([^*{}\[\]\n]+)\*|\{(\[!v\*(\d+)\])\}|(\[!v\*(\d+)\])");
            int trials = 4000, matched = 0, differ = 0;
            string first = null;
            for (int t = 0; t < trials; t++)
            {
                // a key: literals and tokens
                var key = new System.Text.StringBuilder();
                int parts = random.Next(0, 4);
                for (int i = 0; i < parts; i++)
                {
                    key.Append(literals[random.Next(literals.Length)]);
                    int kind = random.Next(3);
                    if (kind == 0) key.Append('*').Append(words[random.Next(words.Length)]).Append('*');
                    else if (kind == 1) key.Append("{[!v*" + random.Next(0, 3) + "]}");
                    else key.Append("[!v*" + random.Next(0, 3) + "]");
                }
                key.Append(literals[random.Next(literals.Length)]);
                string body = key.ToString().Trim();

                // the old pattern, from the old recipe
                var words2 = new List<string>(); var pattern = new System.Text.StringBuilder("^(\\s*)");
                int at = 0, groups = 1;
                foreach (System.Text.RegularExpressions.Match m in part.Matches(body))
                {
                    pattern.Append(Regex.Escape(body.Substring(at, m.Index - at)));
                    if (m.Groups[1].Success)
                    {
                        pattern.Append("((?:<[^<>]*>)*)(\\*?)").Append(Regex.Escape(m.Groups[1].Value)).Append("\\").Append(groups + 2).Append("((?:<[^<>]*>)*)");
                        groups += 3;
                    }
                    else
                    {
                        pattern.Append("(-?(?:<[^<>]*>)*)(\\[!v\\*\\d+\\])((?:<[^<>]*>)*%?)");
                        groups += 3;
                    }
                    at = m.Index + m.Length;
                }
                pattern.Append(Regex.Escape(body.Substring(at))).Append("(\\s*)$");
                var engine = new Regex(pattern.ToString(), RegexOptions.Singleline);
                var search = new ExpansionPattern(body);

                // a shown line: the key's own literals, its tokens dressed or not, sometimes spoiled
                var shown = new System.Text.StringBuilder();
                if (random.Next(4) == 0) shown.Append(' ');
                at = 0;
                var tokens = part.Matches(body);
                foreach (System.Text.RegularExpressions.Match m in tokens)
                {
                    shown.Append(body, at, m.Index - at);
                    if (m.Groups[1].Success)
                    {
                        string star = random.Next(2) == 0 ? "*" : "";
                        shown.Append(dresses[random.Next(dresses.Length)]).Append(star).Append(random.Next(8) == 0 ? "zz" : m.Groups[1].Value).Append(star).Append(dresses[random.Next(dresses.Length)]);
                    }
                    else
                    {
                        shown.Append(random.Next(3) == 0 ? "-" : "").Append(dresses[random.Next(dresses.Length)]).Append("[!v*" + random.Next(0, 3) + "]").Append(dresses[random.Next(dresses.Length)]).Append(random.Next(3) == 0 ? "%" : "");
                    }
                    at = m.Index + m.Length;
                }
                shown.Append(body, at, body.Length - at);
                if (random.Next(4) == 0) shown.Append(" \n");
                string subject = shown.ToString();

                var match = engine.Match(subject);
                var found = search.Find(subject);
                bool same = match.Success == (found != null);
                if (same && match.Success)
                {
                    matched++;
                    int g = 2; int index = 0;
                    same = match.Groups[1].Value == found.Lead && match.Groups[match.Groups.Count - 1].Value == found.Trail;
                    foreach (System.Text.RegularExpressions.Match m in tokens)
                    {
                        if (m.Groups[1].Success)
                        {
                            same &= match.Groups[g].Value == found.Before[index] && match.Groups[g + 1].Value == found.Star[index] && match.Groups[g + 2].Value == found.After[index];
                        }
                        else
                        {
                            same &= match.Groups[g].Value + match.Groups[g + 1].Value + match.Groups[g + 2].Value == found.Value[index];
                        }
                        g += 3; index++;
                    }
                }
                if (!same) { differ++; first = first ?? "key " + body + " shown " + subject.Replace("\n", "\\n"); }
            }
            check(differ == 0 && matched > 400,
                $"the reading of a shown line against a key finds the pattern engine's own parts on {trials} random keys and lines ({matched} of them match)" + (differ == 0 ? "" : $"; {differ} differ, the first: {first}"),
                "the same dress, asterisks, values, sign and percent: or the answers of the rung would move");
        }

        // A slot of the mod is `[!v*` and digits and `]`, the digits ASCII: the mod writes nothing else. The pattern that reads it
        // used the runtime's `\d`, which takes the digits of every script (and a parse of such a digit throws): the answer
        // depended on the game's runtime. A text that spells a slot with another script's digits is text, in every game.
        private static void TheDigitIsTheTablesNotTheRuntimes(Action<bool, string, string> check)
        {
            string arabicThree = ((char)0x0663).ToString();
            var store = new Dictionary<string, TranslationEntry>
            {
                ["Item [!v*" + arabicThree + "]"] = Line("Objet [!v*" + arabicThree + "]"),
                ["Item [!v*3]"] = Line("Objet [!v*3]"),
                ["Gold"] = Line("Or"),
            };
            var display = new DisplayMatch(store);
            string answered = null; bool threw = false;
            try { answered = display.Composed("Gold | Item [!v*" + arabicThree + "]", out _); }
            catch (Exception) { threw = true; }
            check(!threw, "a slot spelled with another script's digits is read without a failure", "the runtime's digit class took it for a slot of ours and a parse of it threw");
            check(DisplayMatch.IsSlotText("[!v*3]") && !DisplayMatch.IsSlotText("[!v*" + arabicThree + "]"),
                "a slot is ASCII digits between `[!v*` and `]`: the same in every game", "one reading of the digit, the mod's");
            check(DisplayMatch.IsSlotElementEnd("<U>[!v*3]|[!v*4]</U>") && !DisplayMatch.IsSlotElementEnd("<U>[!v*" + arabicThree + "]</U>"),
                "an element made of slots is made of ASCII-digit slots", "the same reading in the redress rung");
        }

        // The scans that took the place of four patterns (the spans a re-casing keeps, the inside of a text wrapped in tags, the
        // lifted tags, the flat text without its map) read what the patterns read, on strings drawn at random from the characters
        // that make them ambiguous. The patterns are written here as they were: the reference, no longer in the mod.
        private static void TheScansAreTheOldPatterns(Action<bool, string, string> check)
        {
            var random = new Random(20261116);
            string[] pieces = { "<", ">", "<b>", "</b>", "<>", "<a=1>", "[", "]", "[!", "[!v*0]", "[!t*12]", "[!t*]", "[!STR*3]", "ab", "A", " ", "\n", "*", "x<y", "z>w", "é" };
            var notCased = new System.Text.RegularExpressions.Regex(@"<[^<>]*>|\[![^\]]*\]");
            var wrapped = new System.Text.RegularExpressions.Regex(@"^(?:<[^<>]+>)+([^<>]*?)(?:<[^<>]+>)+$");
            var lifted = new System.Text.RegularExpressions.Regex(@"\[!t\*\d+\]");
            int trials = 20000, differ = 0;
            string first = null;
            for (int t = 0; t < trials; t++)
            {
                var sb = new System.Text.StringBuilder();
                int n = random.Next(0, 9);
                for (int k = 0; k < n; k++) sb.Append(pieces[random.Next(pieces.Length)]);
                string s = sb.ToString();

                // the spans kept as written
                var oldSpans = new List<(int, int)>();
                foreach (System.Text.RegularExpressions.Match m in notCased.Matches(s)) oldSpans.Add((m.Index, m.Index + m.Length));
                var newSpans = new List<(int, int)>();
                for (int at = 0; DisplayMatch.NextKept(s, at, out int a, out int b); at = b) newSpans.Add((a, b));
                bool same = oldSpans.SequenceEqual(newSpans);

                // the inside of a text wrapped whole
                var wm = wrapped.Match(s);
                string oldInside = wm.Success && wm.Groups[1].Length > 0 ? wm.Groups[1].Value : null;
                same &= oldInside == DisplayMatch.Inside(s);

                // the lifted tags marked
                same &= lifted.Replace(s, "") == DisplayMatch.MarkLiftedTags(s);

                // the flat text, with its map or without
                same &= DisplayMatch.Flatten(s) == DisplayMatch.Flatten(s, out var map) && map.Length == DisplayMatch.Flatten(s, out _).Length + 1;

                if (!same) { differ++; first = first ?? s.Replace("\n", "\\n"); }
            }
            check(differ == 0,
                $"the four scans read what the four patterns read, on {trials} random strings" + (differ == 0 ? "" : $"; {differ} differ, the first: {first}"),
                "the spans kept by the re-casing, the inside of a wrapped text, the lifted tags, the flat text: or the answers of a rung would move");
        }

        // A template is looked for through the automaton of the anchors, or, when it arrived after the file was entered, in the
        // short list read beside it: no text may answer differently by which holds its key. The same file entered whole, entered
        // half and half with the rest arriving line by line, and entered half and half then folded by a scene change.
        private static void ATemplateAnswersWhereverItIsHeld(Action<bool, string, string> check)
        {
            var random = new Random(41);
            var keys = new List<string>();
            var entries = new Dictionary<string, TranslationEntry>();
            for (int i = 0; i < 400; i++) entries["k" + i] = Line("K" + i);
            for (int i = 0; i < 600; i++)
            {
                string key = (i % 3 == 0 ? "pre" + i + " [!v*0] post" + i : i % 3 == 1 ? "[!v*0] of the year " + i : "Mode " + i + ": [!v*0]");
                keys.Add(key);
                entries[key] = Line(key.Replace("[!v*0]", "[!v*0]").Replace("pre", "avant").Replace("post", "apres").Replace("Mode", "Mode "));
            }
            var texts = new List<string>();
            for (int n = 0; n < 1500; n++)
            {
                string word = random.Next(4) == 0 ? "zz" + random.Next(50) : "k" + random.Next(400);
                int i = random.Next(600);
                texts.Add(i % 3 == 0 ? "pre" + i + " " + word + " post" + i : i % 3 == 1 ? word + " of the year " + i : "Mode " + i + ": " + word);
            }
            List<string> Answers(DisplayMatch display) => texts.Select(t => display.ByToken(t)).ToList();

            var whole = new Dictionary<string, TranslationEntry>(entries);
            var expected = Answers(new DisplayMatch(whole));

            // half of the template keys at the load, the rest arriving one at a time
            var half = new Dictionary<string, TranslationEntry>();
            foreach (var kv in entries) if (!keys.Contains(kv.Key) || keys.IndexOf(kv.Key) % 2 == 0) half[kv.Key] = kv.Value;
            var late = new DisplayMatch(half);
            foreach (var key in keys.Where((k, n) => n % 2 == 1)) { half[key] = entries[key]; late.Added(key); }
            var beside = Answers(late);
            late.SceneChanged();
            var folded = Answers(late);
            // …and the same by the other event: the worker emptying its queue
            var otherStore = new Dictionary<string, TranslationEntry>(half.Where(kv => !keys.Contains(kv.Key) || keys.IndexOf(kv.Key) % 2 == 0).ToDictionary(kv => kv.Key, kv => kv.Value));
            var other = new DisplayMatch(otherStore);
            foreach (var key in keys.Where((k, n) => n % 2 == 1)) { otherStore[key] = entries[key]; other.Added(key); }
            int waiting = other.TemplatesWaiting;
            Answers(other);            // texts are read, so the two costs are known: the list of 300 against a pass
            other.Settle();
            var settled = Answers(other);

            int answered = expected.Count(a => a != null);
            check(waiting > 100 && other.TemplatesWaiting == 0 && expected.SequenceEqual(settled),
                $"the worker emptying its queue folds the {waiting} waiting templates in, and the answers are the same", "the second event that rebuilds the index of the anchors");
            check(expected.SequenceEqual(beside) && expected.SequenceEqual(folded) && answered > 300 && late.TemplatesWaiting == 0,
                $"the same {texts.Count} texts get the same answers from the file entered whole, from half of it with the rest arrived (read beside the automaton), and once a scene change folded them in ({answered} answered; {keys.Count / 2} arrived)",
                "no text may answer differently by where its template's key is held");
            // the arrivals were really beside it
            var probe = new DisplayMatch(new Dictionary<string, TranslationEntry>(entries.Where(kv => !keys.Contains(kv.Key))));
            check(probe.TemplateCount == 0, "a file with no key holding a slot has no template", "the index is empty, not a table of every key");
        }

        // A model that answers a line in half a second empties the translation worker's queue after EVERY line: the automaton must
        // not be made again each time for the one template that line brought (22 MB of garbage a line, to save what the list read in
        // 20 ns). It is made again only when the waiting ones cost a text more than a pass does, by what was measured.
        private static void TheIndexIsNotMadeAgainForEachLine(Action<bool, string, string> check)
        {
            var random = new Random(5);
            var store = new Dictionary<string, TranslationEntry>();
            for (int i = 0; i < 3000; i++) store["lead" + i + " [!v*0] tail" + i] = Line("t" + i);
            store["word"] = Line("mot");
            var display = new DisplayMatch(store);
            int arrivals = 1000, answered = 0;
            for (int n = 0; n < arrivals; n++)
            {
                string key = "late" + n + " [!v*0] end" + n;
                store[key] = Line("l" + n);
                display.Added(key);
                // the lines the game shows meanwhile
                for (int t = 0; t < 3; t++) display.ByToken("something else " + random.Next(100000) + " entirely");
                if (display.ByToken("late" + n + " word end" + n) != null) answered++;
                display.Settle();
            }
            check(answered > 900 && display.TemplateFolds >= 1 && display.TemplateFolds * 5 < arrivals,
                $"{arrivals} templates arrived one by one, the queue emptied after each: the automaton was made again {display.TemplateFolds} times, not {arrivals} (and every one answered the moment it came: {answered})",
                "made again only when the waiting list costs a text more than a pass, by the costs measured as they are used");
        }

        // Keeping a word no entry knows is not always better than leaving the line whole: a name among known words is, a phrase
        // two thirds unknown with a translated word in the middle is not. The criterion is ONE pure function with two candidates
        // (KeptWords) — a proposition, the user decides; these are its rows, with invented words.
        private static void WhenAKeptLineReadsBetterWhole(Action<bool, string, string> check)
        {
            KeptWords.Item Word(int content, bool blank = false) { return new KeptWords.Item { Content = content, HasBlank = blank }; }
            var none = new List<KeptWords.Item>();
            var name = new List<KeptWords.Item> { Word(3) };
            var phrase = new List<KeptWords.Item> { Word(19, true) };
            check(KeptWords.Accepts(KeptWords.Candidate.UnknownNotAboveKnown, 11, name), "(a) a short name among known words is kept", "3 unknown against 11 known");
            check(!KeptWords.Accepts(KeptWords.Candidate.UnknownNotAboveKnown, 4, phrase), "(a) a line mostly unknown is left whole", "19 unknown against 4 known");
            check(KeptWords.Accepts(KeptWords.Candidate.UnknownNotAboveKnown, 19, phrase), "(a) as much unknown as known is kept", "the line is `no more unknown than known`");
            check(KeptWords.Accepts(KeptWords.Candidate.UnknownNotAboveKnown, 0, none) && KeptWords.Accepts(KeptWords.Candidate.NoBlankInAKeptItem, 0, none), "a line that keeps nothing is always shown", "nothing was kept");
            check(KeptWords.Accepts(KeptWords.Candidate.NoBlankInAKeptItem, 1, name), "(b) a word with no blank in it is kept, however little is known around it", "the other candidate");
            check(!KeptWords.Accepts(KeptWords.Candidate.NoBlankInAKeptItem, 99, phrase), "(b) an item holding a blank is a phrase fragment: the line is left whole", "however much is known");

            var store = new Dictionary<string, TranslationEntry> { ["good morning"] = Line("bonjour"), ["good"] = Line("bon") };
            var display = new DisplayMatch(store);
            check(display.Keeping("Zed, good morning", out var kept) == "Zed, bonjour" && kept.Count == 1 && kept[0] == "Zed",
                "the index keeps a short name among known words", "Keeping asks the criterion in force");
            check(display.Keeping("Zorvakian Krendlemar, good", out kept) == null && kept.Count == 0,
                "and leaves a line mostly unknown whole: no answer, no kept word", "the router then sends it all the same (corpus case keep/a-line-mostly-unknown-stays-whole-and-is-queued)");
            display.KeptCriterion = KeptWords.Candidate.Everything;
            check(display.Keeping("Zorvakian Krendlemar, good", out kept) is string shown && shown.EndsWith("bon", StringComparison.Ordinal) && kept.Count == 1,
                "the criterion is read at the moment of asking: changed, the answer kept for the text is forgotten", "one line switches it, and the memory follows");
            // a slot never keeps the START of a word: `Ta` before `b` is the beginning of `Tab`. Judged with every line shown, so the
            // criterion cannot be what refuses it
            var oneLetter = new DisplayMatch(new Dictionary<string, TranslationEntry> { ["[!v*0]b"] = Line("[!v*0] bis"), ["[!v*0] item"] = Line("[!v*0] objet") });
            oneLetter.KeptCriterion = KeptWords.Candidate.Everything;
            string tab = oneLetter.Keeping("Tab", out var keptTab);
            check(tab == null, "a slot does not keep the start of a word (`Ta` of `Tab`)", $"the template's one letter would cut the word in two (got [{tab}])");
            string zed = oneLetter.Keeping("Zed item", out keptTab);
            check(zed == "Zed objet" && keptTab.Count == 1 && keptTab[0] == "Zed", "…and keeps a word that is one (`Zed` of `Zed item`)", $"the same rule, the other side of it (got [{zed}])");
            check(KeptWords.Active != KeptWords.Candidate.Everything, "and the one in force is never `everything`", "that candidate exists to measure with");
        }

        // BENCH switch `OpenHolesKeep` (off in the game): an OPEN hole `[!T*N]` of a template keeps ONE whole word no entry knows, as a hole of a
        // number does, so a short sentence template answers the whole line with the names as the game wrote them — only where nothing
        // translates. Invented words; every guard seen red by taking it away.
        private static void WhenAnOpenHoleKeepsAName(Action<bool, string, string> check)
        {
            var store = new Dictionary<string, TranslationEntry>
            {
                ["[!T*0] gave [!T*1] a gift."] = Line("[!T*0] a offert un cadeau à [!T*1]."),
                ["[!T*0]bcdefgh"] = Line("[!T*0] fait"),
            };
            DisplayMatch Made(bool on) { var d = new DisplayMatch(store); d.OpenHolesKeep = on; return d; }

            string Kept(DisplayMatch d, string text) { string r = d.Keeping(text, out _); return r; }
            check(Kept(Made(true), "Zed gave Maren a gift.") == "Zed a offert un cadeau à Maren.", "an open hole keeps a name no entry knows, one whole word", "two names the file has never met: the sentence answers");
            check(Kept(Made(false), "Zed gave Maren a gift.") == null, "…and does not with the switch off, which is the game", "nothing changes where nobody asked");
            check(Kept(Made(true), "Zed gave a gift.") == null, "an empty hole is not a name", "a hole takes at least a character");
            check(Kept(Made(true), "Zed Rex gave Maren a gift.") == null, "two words in a hole are refused (the open hole keeps ONE word)", "never a half-sentence taken for a name");
            check(Kept(Made(true), "Zed<b>x</b> gave Maren a gift.") == null, "a value with markup among its letters is no word and is refused", "one word is content with no sign in it");
            check(Kept(Made(true), "<b>Zed</b> gave <i>Maren</i> a gift.") == "<b>Zed</b> a offert un cadeau à <i>Maren</i>.", "…a name the game wrapped whole in its tag is kept, the tag with it", "Inside(valeur)");
            check(Kept(Made(true), "Tabcdefgh") == null, "the start of a word is never a name (`Ta` before `bcdefgh`)", "UAX #14: no break between `a` and `b`");
            check(Made(true).ByToken("Zed gave Maren a gift.") == null, "the ladder's rung does not keep: with a translation, the line goes to it", "kept is null there, as for a number hole");
        }

        // Closed slots alone (`[!L*a][!L*b]`): no fixed text to find them by, so none of the anchors does — they answer a whole text that is a run
        // of entries, and are looked for only in a text that could be one. Invented words (Han characters, whose entries touch).
        private static void ASlotsAloneNeedNoText(Action<bool, string, string> check)
        {
            var file = new JObject
            {
                ["_engine_version"] = 2,
                ["_uuid"] = "u-1",
                ["_lists"] = new JObject
                {
                    ["lists"] = new JObject
                    {
                        ["things"] = new JObject { ["values"] = new JArray("剑", "斧"), ["join"] = " and " },
                        ["marks"] = new JObject { ["values"] = new JArray("旧", "新") },
                    },
                },
                ["剑"] = new JObject { ["v"] = "Sword", ["t"] = "A" },
                ["斧"] = new JObject { ["v"] = "Axe", ["t"] = "A" },
                ["旧"] = new JObject { ["v"] = "Old", ["t"] = "A" },
                ["新"] = new JObject { ["v"] = "New", ["t"] = "A" },
                ["[!L*things][!L*marks]"] = new JObject { ["v"] = "[!L*marks] [!L*things]", ["t"] = "A" },
                ["[!L*marks*]"] = new JObject { ["v"] = "marks: [!L*marks*]", ["t"] = "A" },
            };
            var store = TranslationFileEntries.ReadAll(file).Entries;
            var display = new DisplayMatch(store);
            check(display.ByToken("剑旧") == null, "closed slots alone answer nothing while the display reads no list", "as a key with a closed slot always did");
            display.UseFormatTwo(file["_lists"]);
            check(display.TemplateCount == 2 && display.ByToken("剑旧") == "Old Sword" && display.ByToken("斧新") == "New Axe", "a key of closed slots alone answers a text that is one entry of each, filled in the translation's order", "no anchor: asked because the text could be entries");
            check(display.ByToken("旧剑") == null && display.ByToken("剑") == null && display.ByToken("剑旧新") == null && display.ByToken("剑旧x") == null, "…and nothing that is not exactly that: the other order, one entry, a third, a stranger", "an entry of its list in each slot, nothing between, nothing after");
            check(display.ByToken("旧新旧") == "marks: Old and New and Old" || display.ByToken("旧新旧") == "marks: OldNewOld", "a slot of entries glued takes a run of them, joined as its list joins them (none: glued)", "the list `marks` says no join");
            check(display.ByToken("旧旧x") == null && display.ByToken("abc") == null, "a text with a stranger in it, or none of the entries, is not the template's", "the first and last characters rule most texts out before any search");
            check(display.ByToken("斧") == null, "an entry alone is the exact rung's, not a template's: `斧` is no `[!L*things][!L*marks]`", "one entry cannot fill two slots");
        }

        // A closed slot (`[!L*list]`) of a template: an ENTRY of a list the game holds, never free text — what the line shows in its place is
        // the form the template takes of that entry (its `use`, its own translation otherwise), the forms of a class when the slot agrees
        // with another, entries glued joined as their list says. Everything here is invented (no game's words).
        private static void ASlotThatIsAnEntryOfAList(Action<bool, string, string> check)
        {
            const string found = "You found a [!L*kinds].";
            const string wholeWord = "[!L*kinds]s sleep";
            const string glued = "得到[!L*glyphs*]";
            const string tiered = "Found: [!L*kinds] [!L*tiers].";
            string foundId = UnityGameTranslator.Common.TemplateIds.Of(found), tieredId = UnityGameTranslator.Common.TemplateIds.Of(tiered);
            var file = new JObject
            {
                ["_engine_version"] = 2,
                ["_uuid"] = "u-1",
                ["_lists"] = new JObject
                {
                    ["lists"] = new JObject
                    {
                        ["kinds"] = new JObject { ["values"] = new JArray("Sword", "Axe", "Spear") },
                        ["tiers"] = new JObject { ["values"] = new JArray("Old", "New") },
                        ["glyphs"] = new JObject { ["values"] = new JArray("剑", "斧"), ["join"] = " and " },
                    },
                },
                ["Sword"] = new JObject
                {
                    ["v"] = "Epee", ["t"] = "A", ["forms"] = new JObject { ["f1"] = "epees" },
                    ["use"] = new JObject { [foundId] = "f1" }, ["class"] = new JObject { [tieredId] = "c1" },
                },
                ["Axe"] = new JObject { ["v"] = "Hache", ["t"] = "A", ["class"] = new JObject { [tieredId] = "c0" } },
                ["Old"] = new JObject
                {
                    ["v"] = "Ancien", ["t"] = "A", ["forms"] = new JObject { ["f1"] = "ancienne", ["f2"] = "ancien" },
                    ["use"] = new JObject { [tieredId] = new JObject { ["c0"] = "f1", ["c1"] = "f2" } },
                },
                ["剑"] = new JObject { ["v"] = "Sword", ["t"] = "A" },
                ["斧"] = new JObject { ["v"] = "Axe", ["t"] = "A" },
                [found] = new JObject { ["v"] = "Vous avez trouve [!L*kinds].", ["t"] = "A" },
                [wholeWord] = new JObject { ["v"] = "[!L*kinds] dort", ["t"] = "A" },
                [glued] = new JObject { ["v"] = "Obtenu [!L*glyphs*]", ["t"] = "A" },
                [tiered] = new JObject { ["v"] = "Trouve : [!L*kinds] [!L*tiers=kinds].", ["t"] = "A" },
                ["Lost [!L*nowhere]"] = new JObject { ["v"] = "Perdu [!L*nowhere]", ["t"] = "A" },
            };
            var store = TranslationFileEntries.ReadAll(file).Entries;
            var display = new DisplayMatch(store);
            check(display.ByToken("You found a Axe.") == null, "with no list read (a file of the format 1) a key with a closed slot answers nothing", "as it never could: the slot has no entries");
            display.UseFormatTwo(file["_lists"]);

            check(display.ByToken("You found a Axe.") == "Vous avez trouve Hache.", "a closed slot takes an entry of its list and shows the entry's own translation", "an entry whose `use` says nothing for this template");
            check(display.ByToken("You found a Sword.") == "Vous avez trouve epees.", "…or the form its `use` names for this template", "`use[template id] = f1`");
            check(display.ByToken("You found a Stick.") == null, "a text that is no entry of the list is not the slot's", "a closed slot never takes free text");
            check(display.ByToken("You found a Spear.") == null, "an entry of the list that is no line of the file cannot fill the slot", "nobody translated it");
            store["Spear"] = Line("Lance");
            display.Added("Spear");
            check(display.ByToken("You found a Spear.") == "Vous avez trouve Lance.", "…until its line arrives", "an entry that arrives later is taken from then on");
            check(display.ByToken("Axes sleep") == null && display.ByToken("Axe sleep") == null, "an entry is one whole word: `Axe` cut out of `Axes` is not taken", "UAX #14: no break between `e` and `s`");
            check(display.ByToken("得到剑斧") == "Obtenu Sword and Axe" && display.ByToken("得到剑") == "Obtenu Sword", "a slot over a list, repeated, takes entries glued and shows them as their list joins them", "`join` of the list: the language's own, written in the file");
            check(display.ByToken("Found: Axe Old.") == "Trouve : Hache ancienne." && display.ByToken("Found: Sword Old.") == "Trouve : Epee ancien.",
                "a slot that agrees with another takes the form of the class the other's entry gives", "`class[template id]` of the entry in the slot it agrees with, `use` by class");
            // an accord with an OPEN slot (`=T0`): the class of the text that stands there, a line of the file
            const string withOpen = "得[!L*kinds][!T*0]";
            string openId = UnityGameTranslator.Common.TemplateIds.Of(withOpen);
            var openFile = new JObject
            {
                ["_engine_version"] = 2, ["_uuid"] = "u-2",
                ["_lists"] = new JObject { ["lists"] = new JObject { ["kinds"] = new JObject { ["values"] = new JArray("剑") } } },
                ["剑"] = new JObject
                {
                    ["v"] = "Epee", ["t"] = "A", ["forms"] = new JObject { ["f1"] = "epee", ["f2"] = "epees" },
                    ["use"] = new JObject { [openId] = new JObject { ["c0"] = "f1", ["c1"] = "f2" } },
                },
                ["旧"] = new JObject { ["v"] = "Vieille", ["t"] = "A", ["class"] = new JObject { [openId] = "c1" } },
                ["新"] = new JObject { ["v"] = "Neuve", ["t"] = "A" },
                [withOpen] = new JObject { ["v"] = "[!T*0] [!L*kinds=T0]", ["t"] = "A" },
            };
            var openStore = TranslationFileEntries.ReadAll(openFile).Entries;
            var openDisplay = new DisplayMatch(openStore);
            openDisplay.UseFormatTwo(openFile["_lists"]);
            check(openDisplay.ByToken("得剑旧") == "Vieille epees" && openDisplay.ByToken("得剑新") == "Neuve Epee",
                "a slot that agrees with an open slot takes the form of the class the text standing there gives (`=T0`)", "`class[template id]` of the line in the open slot; a line that gives none leaves the entry its own translation");
            check(display.ByToken("Lost Axe") == null, "a slot over a list the file does not hold matches nothing", "the problem is the file's, said by FormatTwoIndex.Problems");
            check(display.ByToken("You found a Axe.") == "Vous avez trouve Hache." && display.FormatTwo.Lists.Count == 3, "the display holds what the file said of its lists", "read once, with every index");
        }

        // What closed slots cost, the WORST case: two lists of short entries (400 of one character, 435 of two — an entry stands almost anywhere in
        // a text of that script), 322 templates of every shape (the slot after a fixed text, before one, both sides, two slots touching, entries
        // glued), 20 anchors that the text holds over and over, and texts of 200, 2 000 and 20 000 characters made of nothing but entries and
        // anchors. Through the ladder's rung (ByToken), the composition (Composed) and the one that keeps unknown words (Keeping): time and
        // bytes, once each.
        private static void WhatClosedSlotsCost(Action<bool, string, string> check)
        {
            var random = new Random(41);
            string Han(int i) => ((char)(0x4E00 + i)).ToString();
            var one = new List<string>(); var two = new List<string>();
            for (int i = 0; i < 400; i++) one.Add(Han(i));
            for (int i = 0; i < 435; i++) two.Add(Han(400 + i % 200) + Han(600 + i / 2));
            var file = new JObject { ["_engine_version"] = 2, ["_uuid"] = "u", ["_lists"] = new JObject { ["lists"] = new JObject {
                ["one"] = new JObject { ["values"] = new JArray(one) }, ["two"] = new JObject { ["values"] = new JArray(two), ["join"] = "" } } } };
            foreach (string e in one.Concat(two)) file[e] = new JObject { ["v"] = "t" + e, ["t"] = "A" };
            string[] anchors = Enumerable.Range(0, 20).Select(i => Han(900 + i) + Han(950 + i)).ToArray();
            int templates = 0;
            for (int a = 0; a < 20; a++)
                foreach (string shape in new[] { "{0}[!L*one]", "[!L*two]{0}", "[!L*one]{0}[!L*two]", "{0}[!L*one][!L*two]", "{0}[!L*one*]", "[!L*two*]{0}", "{0}[!L*two]!", "<b>[!L*one]</b>{0}" })
                    for (int copy = 0; copy < 2 && templates < 322; copy++)
                    {
                        string key = string.Format(shape, anchors[a]) + (copy == 0 ? "" : Han(1000 + a));
                        if (file[key] != null) continue;
                        file[key] = new JObject { ["v"] = string.Format(shape, "x" + a), ["t"] = "A" };
                        templates++;
                    }
            // and the templates that are closed slots alone, no text to find them by: asked of every text that could be entries
            int alone = 0;
            foreach (string shape in new[] { "[!L*one][!L*two]", "[!L*two][!L*one]", "[!L*one][!L*one]", "[!L*two][!L*two]", "[!L*one*]", "[!L*two*]", "[!L*one][!L*two*]", "[!L*two*][!L*one]", "[!L*one*][!L*two*]", "[!L*one][!L*one][!L*one]" })
                foreach (string suffix in new[] { "", "" })
                    if (file[shape] == null) { file[shape] = new JObject { ["v"] = shape.Replace("one", "two"), ["t"] = "A" }; alone++; }
            var store = TranslationFileEntries.ReadAll(file).Entries;
            var display = new DisplayMatch(store);
            display.UseFormatTwo(file["_lists"]);
            var compose = typeof(DisplayMatch).GetMethod("Compose", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var report = new System.Text.StringBuilder();
            long worstKb = 0;
            // a text asked once beforehand, so that compiling is not counted as the cost of a search
            display.Keeping(string.Concat(Enumerable.Range(0, 60).Select(q => anchors[q % 20] + one[q])), out _);
            foreach (int chars in new[] { 200, 2000, 20000 })
            {
                var sb = new System.Text.StringBuilder();
                while (sb.Length < chars)
                {
                    sb.Append(anchors[random.Next(20)]);
                    for (int k = random.Next(1, 5); k > 0; k--) sb.Append(random.Next(2) == 0 ? one[random.Next(400)] : two[random.Next(435)]);
                }
                string text = sb.ToString();
                // the same length of entries and nothing else: every anchorless template may hold it
                var bare = new System.Text.StringBuilder();
                while (bare.Length < chars) bare.Append(one[random.Next(400)]);   // one list's entries only: `[!L*one*]` holds all of it, every other shape fails late
                foreach (string way in new[] { "ByToken", "Composed", "Keeping", "bare ByToken", "bare Keeping" })
                {
                    string asked = (way.StartsWith("bare") ? bare.ToString() : text) + Han(1500 + way.Length);
                    GC.Collect();
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    if (way.EndsWith("ByToken")) display.ByToken(asked);
                    else if (way == "Composed") display.Composed(asked, out _);
                    else display.Keeping(asked, out _);
                    double ms = watch.Elapsed.TotalMilliseconds;
                    long kb = (GC.GetAllocatedBytesForCurrentThread() - a0) / 1024;
                    worstKb = Math.Max(worstKb, kb);
                    report.Append($"[{way} {text.Length}] {ms:F0} ms {kb / 1024} MB; ");
                }
            }
            check(true, $"MEASURED closed slots, worst case ({templates} templates with a text, {alone} without, {display.FormatTwo.Templates.Count} closed): " + report, "entries of one and two characters stand almost anywhere in the text, and the anchors stand over and over");
            check(worstKb < 1000 * 1024, $"a text of 20 000 characters of entries allocates under {1000} MB through the rung, the composition and the keeping one (worst {worstKb / 1024} MB)", "it was 66 GB and 43 s before a closed slot was bounded by its longest entry and glued entries were left out of the pieces");
        }

        // What an OPEN hole costs (the bench switch off, then ON): 50 000 words and 5 000 templates `[!T*0] anchorN [!T*1]` (an open hole at
        // both ends: the shape that tries the most spans), then texts of 200, 2 000 and 20 000 characters that hold the anchors over and over,
        // the same text asked once, through Keeping. Two files: one where words of the text are unknown to it, and one where the anchors are
        // words of the file too, so that every hole of every template is a text the file can translate to the last character.
        private static void WhatAnOpenHoleCosts(Action<bool, string, string> check)
        {
            var report = new System.Text.StringBuilder();
            double worstOn = 0, worstOff = 0;
            long worstUnknownKb = 0, worstKnownKb = 0;
            foreach (bool anchorsKnown in new[] { false, true })
            {
                var store = new Dictionary<string, TranslationEntry>();
                for (int i = 0; i < 50000; i++) store["w" + i] = Line("t" + i);
                for (int i = 0; i < 5000; i++) store["[!T*0] anchor" + i + " [!T*1]"] = Line("[!T*0] a" + i + " [!T*1]");
                if (anchorsKnown) for (int i = 0; i < 20; i++) store["anchor" + i] = Line("ancre" + i);
                foreach (bool on in new[] { false, true })
                {
                    var display = new DisplayMatch(store);
                    display.OpenHolesKeep = on;
                    display.Rebuild();
                    var random = new Random(31);
                    // a text asked once before, so that the first call's compiling is not counted as the cost of the cut
                    display.Keeping(string.Join(" ", Enumerable.Range(0, 300).Select(q => (q % 2 == 0 && !anchorsKnown ? "zq" : "w") + q + " anchor" + (q % 20))), out _);
                    foreach (int chars in new[] { 200, 2000, 20000 })
                    {
                        var sb = new System.Text.StringBuilder();
                        while (sb.Length < chars)
                            sb.Append(!anchorsKnown && random.Next(2) == 0 ? "zq" + random.Next(100000) : "w" + random.Next(50000)).Append(" anchor").Append(random.Next(20)).Append(' ');
                        string text = sb.ToString();
                        GC.Collect();
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        display.Keeping(text, out _);
                        double ms = watch.Elapsed.TotalMilliseconds;
                        long kb = (GC.GetAllocatedBytesForCurrentThread() - a0) / 1024;
                        if (on) worstOn = Math.Max(worstOn, ms); else worstOff = Math.Max(worstOff, ms);
                        if (anchorsKnown) worstKnownKb = Math.Max(worstKnownKb, kb); else worstUnknownKb = Math.Max(worstUnknownKb, kb);
                        report.Append($"[{(anchorsKnown ? "known" : "unknown")} {(on ? "ON" : "off")} {text.Length} chars] {ms:F0} ms {kb / 1024} MB; ");
                    }
                }
            }
            check(true, $"MEASURED an open hole, switch off then on (worst {worstOff:F0} ms off, {worstOn:F0} ms on): " + report, "templates with an open hole at both ends, the shape that tries the most spans");
            // Bytes, not milliseconds: the same on every machine. Before: 506 MB and 610 MB at 20 000 characters, the text with words the
            // file lacks; the ceilings are what the cut costs now, held where they are.
            check(worstUnknownKb < 320 * 1024, $"a text of 20 000 characters with words the file lacks allocates under 320 MB through an open hole (worst {worstUnknownKb / 1024} MB)", "every span a template may take asks its holes, and a hole that is a text is cut itself");
            check(worstKnownKb < 64 * 1024, $"a text of 20 000 characters of words the file knows allocates under 64 MB through an open hole (worst {worstKnownKb / 1024} MB)", "a span whose first or last hole cannot be a text of the file is not tried");
        }

        // What the composition costs once a TEMPLATE is a piece of a line (a key with holes, tried on every span of a line from an edge to an
        // edge): a file of 50 000 words and 20 000 templates of every shape — fixed text first, last, both, holes at both edges — and
        // texts of 200, 2 000 and 20 000 characters that hold the anchors of several of them over and over. Time and bytes, the same
        // text asked once, the ladder's composition and the one that keeps unknown words.
        private static void WhatTemplatesAsPiecesCost(Action<bool, string, string> check)
        {
            var random = new Random(23);
            var store = new Dictionary<string, TranslationEntry>();
            for (int i = 0; i < 50000; i++) store["w" + i] = Line("t" + i);
            for (int i = 0; i < 5000; i++) store["anchor" + i + " [!v*0]"] = Line("a" + i + " [!v*0]");
            for (int i = 0; i < 5000; i++) store["[!v*0] anchor" + i] = Line("[!v*0] b" + i);
            for (int i = 0; i < 5000; i++) store["[!v*0] anchor" + i + " [!v*1]"] = Line("[!v*0] c" + i + " [!v*1]");
            for (int i = 0; i < 5000; i++) store["x" + i + "<b>[!v*0]</b>y" + i] = Line("[!v*0]");
            store["[!v*0] foo [!v*1]"] = Line("[!v*0] bar [!v*1]");
            store["[!v*0] foo"] = Line("[!v*0] bar");
            var display = new DisplayMatch(store);
            display.Rebuild();
            var compose = typeof(DisplayMatch).GetMethod("Compose", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            string Text(string kind, int chars)
            {
                var sb = new System.Text.StringBuilder();
                while (sb.Length < chars)
                    switch (kind)
                    {
                        case "the anchor over and over": sb.Append("w").Append(random.Next(50000)).Append(" foo "); break;
                        case "several anchors": sb.Append(random.Next(3) == 0 ? "zq" : "w").Append(random.Next(50000)).Append(" anchor").Append(random.Next(20)).Append(' '); break;
                        default: sb.Append("w").Append(random.Next(50000)).Append(' ').Append("zq").Append(random.Next(100)).Append(' '); break;
                    }
                return sb.ToString();
            }
            var report = new System.Text.StringBuilder();
            double worst = 0;
            foreach (string kind in new[] { "the anchor over and over", "several anchors", "no anchor at all" })
                foreach (int chars in new[] { 200, 2000, 20000 })
                    foreach (bool keeping in new[] { false, true })
                    {
                        string text = Text(kind, chars);
                        GC.Collect();
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        object[] args = { text, keeping, 0, null, false };
                        compose.Invoke(display, args);
                        double ms = watch.Elapsed.TotalMilliseconds;
                        long kb = (GC.GetAllocatedBytesForCurrentThread() - a0) / 1024;
                        worst = Math.Max(worst, ms);
                        report.Append($"[{kind}, {text.Length} chars{(keeping ? ", keeping" : "")}] {ms:F1} ms {kb} KB; ");
                    }
            check(true, $"MEASURED the composition with templates as pieces (worst {worst:F0} ms): " + report, "a template tried on every span of a line, from an edge to an edge");
            check(worst < 500, $"no shape of 20 000 characters takes half a second with templates as pieces ({worst:F0} ms at worst)", "24 s at 2 000 characters before a span was bounded by what a hole can hold; a loose ceiling, noise-proof");
        }

        // What the composition costs when it may KEEP a word no entry knows (Compose with unknownWords: the cut of a text into known
        // pieces and words shown as they are) — the path a prototype froze on for 27 s and for 688 s. A file of 50 000 lines of
        // single words and pairs, then texts of 200, 2 000 and 20 000 characters of the shapes that are hard for a cut: words with a
        // fifth of them unknown, no glue at all (one run of letters), all glue (blanks and punctuation), a hundred lines, a script
        // without blanks. Time and bytes, the same text asked once.
        private static void WhatKeepingUnknownWordsCosts(Action<bool, string, string> check)
        {
            var random = new Random(17);
            var store = new Dictionary<string, TranslationEntry>();
            for (int i = 0; i < 50000; i++) store["w" + i] = Line("t" + i);
            for (int i = 0; i < 5000; i++) store["w" + i + " w" + (i + 1)] = Line("p" + i);
            var display = new DisplayMatch(store);
            var compose = typeof(DisplayMatch).GetMethod("Compose", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            string Kind(string kind, int chars)
            {
                var sb = new System.Text.StringBuilder();
                switch (kind)
                {
                    case "words, a fifth unknown": while (sb.Length < chars) sb.Append(random.Next(5) == 0 ? "zq" + random.Next(100000) : "w" + random.Next(50000)).Append(' '); break;
                    case "no glue at all": while (sb.Length < chars) sb.Append((char)('a' + random.Next(26))); break;
                    case "all glue": while (sb.Length < chars) sb.Append(random.Next(3) == 0 ? ". " : " , "); break;
                    case "a hundred lines": for (int l = 0; l < 100; l++) { for (int w = 0; w < Math.Max(1, chars / 100 / 6); w++) sb.Append(random.Next(5) == 0 ? "zq" + random.Next(1000) : "w" + random.Next(50000)).Append(' '); sb.Append((char)10); } break;
                    default: while (sb.Length < chars) sb.Append((char)(0x4E00 + random.Next(3000))); break;   // a script without blanks, no entry knows it
                }
                return sb.ToString();
            }
            var report = new System.Text.StringBuilder();
            double worst = 0;
            foreach (string kind in new[] { "words, a fifth unknown", "no glue at all", "all glue", "a hundred lines", "a script without blanks" })
                foreach (int chars in new[] { 200, 2000, 20000 })
                {
                    string text = Kind(kind, chars);
                    GC.Collect();
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    object[] args = { text, true, 0, null, false };
                    string answer = (string)compose.Invoke(display, args);
                    double ms = watch.Elapsed.TotalMilliseconds;
                    long kb = (GC.GetAllocatedBytesForCurrentThread() - a0) / 1024;
                    worst = Math.Max(worst, ms);
                    report.Append($"[{kind}, {text.Length} chars] {ms:F1} ms {kb} KB; ");
                }
            check(true, $"MEASURED the composition keeping unknown words (worst {worst:F0} ms): " + report, "the cut of a text into known pieces and words kept as shown, on the shapes that froze a prototype");
        }

        // A text that holds a number the game changes every second (a clock, hit points, gold) is a different text at each value.
        // The cut kept for it is under its SHAPE — the numbers lifted into slots, the key's own form — so a thousand values are
        // one entry; and the line the game writes again with the same number is still answered from what was kept.
        private static void WhatACounterKeeps(Action<bool, string, string> check)
        {
            var store = new Dictionary<string, TranslationEntry> { ["Gold"] = Line("Or"), ["Time"] = Line("Temps") };
            var display = new DisplayMatch(store);
            for (int value = 1000; value < 2000; value++) display.Composed("Gold " + value + " | Time " + (value % 60), out _);
            check(display.CutsKept <= 1,
                $"a thousand values of a counter are one kept cut, not a thousand ({display.CutsKept} kept)",
                "a text with a number is a new text at each value, and none of them is asked again");
            string first = display.Composed("Gold 1999 | Time 19", out _);
            string again = display.Composed("Gold 1999 | Time 19", out _);
            string fresh = new DisplayMatch(store).Composed("Gold 1999 | Time 19", out _);
            check(again == first && first == fresh && display.CutsKept <= 1,
                "and the value of the moment is answered again as it was, the answer a fresh index gives",
                "the shape holds the last text asked, with its answer");
        }

        private static void TheDoorsTellTheIndex(Action<bool, string, string> check)
        {
            string core = FindCore();
            if (core == null) { check(false, "the Core's source is found", "this check reads it"); return; }
            string source = File.ReadAllText(Path.Combine(core, "TranslatorCore.cs")).Replace("\r\n", "\n");
            check(Regex.IsMatch(source, @"DisplayMatch\.For\(TranslationCache\)\.Added\("),
                "a line that arrives (the editor, a retranslation, a new translation) is told to the index",
                "TranslatorCore is not linked here: its source is read — the index moves on an event, never on a count");
            // a cache replaced whole (a merge, a download) is indexed again — through the one door that also hands the display the file's lists
            check(Regex.IsMatch(source, @"UseTheListsOfTheFile\(rebuild: true\)") && Regex.IsMatch(source, @"else display\.Rebuild\(\);"),
                "a cache replaced whole is indexed again", "a merge, a download");
            // a file just loaded has its indexes made ONCE, with its lists when it has them
            check(Regex.IsMatch(source, @"UseTheListsOfTheFile\(rebuild: false\)") && Regex.IsMatch(source, @"DisplayMatch\.For\(TranslationCache, lists\)"),
                "a file just loaded has its indexes made once, with the lists of its file", "no second build for a file of the format 2");
        }

        private static string FindCore()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "UnityGameTranslator.Core");
                if (Directory.Exists(Path.Combine(candidate, "UI"))) return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
