using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The search that finds a template in a text without the pattern engine (TemplatePattern): it finds the engine's own match,
    /// and what a population of templates costs a text that is not in the file.
    /// </summary>
    internal static class TemplatePatternChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            TheSearchIsTheEnginesMatch(check);
            WhatTheTemplatesCost(check);
            WhatTheAutomatonCosts(check);
        }

        private static readonly string[] Texts = { "", "a", "ab", " - ", "-", " ", ": ", "x ", "\n", "(", ")", "é" };
        private static readonly string[] Subjects = { "a", "ab", " - ", "-", " ", ": ", "[!v*0]", "[!v*12]", "[", "]", "\n", "<b>", "</b>", "<color=#fff>", "</color>", "<", ">", "x ", "(", ")" };

        // The pattern as the prototype's recipe wrote it, from the same description: the reference, no longer in the mod.
        private static string OldPattern(List<List<TemplatePattern.Item>> literals, List<TemplatePattern.HoleKind> holes, int cutHole, int cutLength)
        {
            var rx = new StringBuilder("^");
            int tag = 0;
            for (int i = 0; i <= holes.Count; i++)
            {
                foreach (var item in literals[i])
                {
                    if (item.Text != null) rx.Append(Regex.Escape(item.Text));
                    else rx.Append(item.Closing ? $"(?<tag{tag}></[^<>]*>)" : $"(?<tag{tag}><[^/<>][^<>]*>)");
                    if (item.Text == null) tag++;
                }
                if (i == holes.Count) break;
                if (i == cutHole) { rx.Append("([^\\n]{" + cutLength + "})"); continue; }
                switch (holes[i])
                {
                    case TemplatePattern.HoleKind.SlotOrLine: rx.Append(@"(\[!v\*[0-9]+\]|[^\n]+?)"); break;
                    case TemplatePattern.HoleKind.SlotOrAny: rx.Append(@"(\[!v\*[0-9]+\]|[\s\S]+?)"); break;
                    default: rx.Append(@"([^\n]+?)"); break;
                }
            }
            return rx.Append('$').ToString();
        }

        private static void TheSearchIsTheEnginesMatch(Action<bool, string, string> check)
        {
            var random = new Random(20261117);
            int trials = 6000, matched = 0, differ = 0, cuts = 0;
            string first = null;
            for (int t = 0; t < trials; t++)
            {
                int holeCount = random.Next(0, 4);
                var holes = new List<TemplatePattern.HoleKind>();
                var literals = new List<List<TemplatePattern.Item>>();
                for (int i = 0; i <= holeCount; i++)
                {
                    var lit = new List<TemplatePattern.Item>();
                    int parts = random.Next(0, 3);
                    for (int k = 0; k < parts; k++)
                    {
                        int pick = random.Next(5);
                        if (pick == 0) lit.Add(TemplatePattern.Item.Tag(false));
                        else if (pick == 1) lit.Add(TemplatePattern.Item.Tag(true));
                        else lit.Add(TemplatePattern.Item.Of(Texts[random.Next(Texts.Length)]));
                    }
                    literals.Add(lit);
                    if (i < holeCount) holes.Add((TemplatePattern.HoleKind)random.Next(3));
                }
                int cutHole = holeCount > 0 && random.Next(3) == 0 ? random.Next(holeCount) : -1;
                int cutLength = cutHole >= 0 ? random.Next(1, 5) : 0;   // lengths are tried from 1 (a hole takes one character at least)

                var sb = new StringBuilder();
                if (random.Next(2) == 0)
                {
                    // a text made to fit: the literals around pieces, tags shown as other tags of their kind
                    for (int i = 0; i <= holeCount; i++)
                    {
                        foreach (var item in literals[i])
                            sb.Append(item.Text ?? (item.Closing ? (random.Next(2) == 0 ? "</b>" : "</color>") : (random.Next(2) == 0 ? "<b>" : "<color=#fff>")));
                        if (i < holeCount) sb.Append(Subjects[random.Next(Subjects.Length)]).Append(random.Next(2) == 0 ? "" : Subjects[random.Next(Subjects.Length)]);
                    }
                    if (random.Next(5) == 0) sb.Append('\n');
                }
                else
                {
                    int n = random.Next(0, 9);
                    for (int k = 0; k < n; k++) sb.Append(Subjects[random.Next(Subjects.Length)]);
                }
                string text = sb.ToString();

                var pattern = new TemplatePattern(literals.Select(l => (IList<TemplatePattern.Item>)l).ToList(), holes);
                var m = new Regex(OldPattern(literals, holes, cutHole, cutLength)).Match(text);
                var f = pattern.Find(text, cutHole, cutLength);
                bool same = m.Success == (f != null);
                if (same && m.Success)
                {
                    matched++;
                    if (cutHole >= 0) cuts++;
                    for (int i = 0; i < holeCount && same; i++)
                        same = m.Groups[i + 1].Index == f.Start[i] && m.Groups[i + 1].Index + m.Groups[i + 1].Length == f.End[i];
                    for (int k = 0; k < pattern.TagCount && same; k++) same = m.Groups["tag" + k].Value == f.Tags[k];
                }
                if (!same) { differ++; first = first ?? OldPattern(literals, holes, cutHole, cutLength).Replace("\n", "\\n") + " ON " + text.Replace("\n", "\\n"); }
            }
            check(differ == 0 && matched > 800 && cuts > 40,
                $"the search finds the engine's own match on {trials} random templates and texts ({matched} match, {cuts} of them with a hole cut)" + (differ == 0 ? "" : $"; {differ} differ, the first: {first}"),
                "the same spans of the holes, the same tags as shown: or the answers of the token rung would move");
        }

        // What a population of templates costs, built and kept, and what they cost a text that is not in the file: the question
        // is asked of the templates of a game (a key with a slot is one: 8 000 in the largest file seen, 4 400 in a file of 11 000
        // lines), at 427, 5 000 and 20 000 — with anchors that are rarely in a text (long, three words) and with anchors that
        // often are (one word). Three ways to find the templates to try: every anchor (the prototype's), and the templates whose
        // anchor BEGINS with a pair of characters the text holds (an index by the anchor's first two characters, no script named).
        private static void WhatTheTemplatesCost(Action<bool, string, string> check)
        {
            var random = new Random(8);
            const int vocabulary = 3000;
            // words of letters, so that pairs of characters tell words apart as they do in a language
            var words = new string[vocabulary];
            for (int k = 0; k < vocabulary; k++)
            {
                var w = new char[3 + random.Next(5)];
                for (int c = 0; c < w.Length; c++) w[c] = (char)('a' + random.Next(26));
                words[k] = new string(w);
            }
            string Word(int k) => words[k];
            var report = new StringBuilder();
            foreach (bool shortAnchors in new[] { false, true })
            foreach (int count in new[] { 427, 5000, 20000 })
            {
                GC.Collect();
                long before = GC.GetTotalMemory(true);
                long allocated0 = GC.GetAllocatedBytesForCurrentThread();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var patterns = new List<TemplatePattern>(count);
                var anchors = new List<string>(count);
                for (int i = 0; i < count; i++)
                {
                    // « word [!v*0] word word »: the key a game's format writes; the longest literal is the anchor
                    string lead = Word(random.Next(vocabulary)) + " ";
                    string tail = shortAnchors ? " " + Word(random.Next(vocabulary)) : " " + Word(random.Next(vocabulary)) + " " + Word(random.Next(vocabulary));
                    patterns.Add(new TemplatePattern(
                        new List<IList<TemplatePattern.Item>> { new[] { TemplatePattern.Item.Of(lead) }, new[] { TemplatePattern.Item.Of(tail) } },
                        new List<TemplatePattern.HoleKind> { TemplatePattern.HoleKind.SlotOrLine }));
                    anchors.Add(tail.Length >= lead.Length ? tail : lead);
                }
                double buildMs = watch.Elapsed.TotalMilliseconds;
                long builtMb = (GC.GetAllocatedBytesForCurrentThread() - allocated0) / 1048576;
                GC.Collect();
                double retainedKb = (GC.GetTotalMemory(true) - before) / 1024.0;
                GC.KeepAlive(patterns);

                // the index by the first two characters of the anchor
                var byPair = new Dictionary<int, List<int>>();
                watch.Restart();
                for (int i = 0; i < count; i++)
                {
                    int pair = (anchors[i][0] << 16) | anchors[i][1];
                    if (!byPair.TryGetValue(pair, out var list)) byPair[pair] = list = new List<int>();
                    list.Add(i);
                }
                double indexMs = watch.Elapsed.TotalMilliseconds;

                string Text() => string.Join(" ", Enumerable.Range(0, 30).Select(_ => Word(random.Next(vocabulary))));
                var texts = Enumerable.Range(0, 200).Select(_ => Text()).ToList();

                int linearTried = 0;
                watch.Restart();
                foreach (string text in texts)
                    for (int i = 0; i < count; i++)
                        if (text.IndexOf(anchors[i], StringComparison.Ordinal) >= 0) { linearTried++; patterns[i].Find(text); }
                double linearMs = watch.Elapsed.TotalMilliseconds / texts.Count;

                int pairTried = 0;
                var seen = new HashSet<int>();
                watch.Restart();
                foreach (string text in texts)
                {
                    seen.Clear();
                    for (int c = 0; c + 1 < text.Length; c++)
                        if (byPair.TryGetValue((text[c] << 16) | text[c + 1], out var list))
                            foreach (int i in list)
                                if (seen.Add(i) && text.IndexOf(anchors[i], StringComparison.Ordinal) >= 0) { pairTried++; patterns[i].Find(text); }
                }
                double pairMs = watch.Elapsed.TotalMilliseconds / texts.Count;
                // all the anchors in one pass
                watch.Restart();
                var automaton = new AnchorAutomaton();
                for (int i = 0; i < count; i++) automaton.Add(anchors[i], i);
                automaton.Build();
                double automatonBuildMs = watch.Elapsed.TotalMilliseconds;
                GC.Collect();
                double automatonKb = (GC.GetTotalMemory(true) - before) / 1024.0 - retainedKb;
                int oneTried = 0;
                var found = new HashSet<int>();
                watch.Restart();
                foreach (string text in texts)
                {
                    found.Clear();
                    automaton.Candidates(text, found);
                    foreach (int i in found) { oneTried++; patterns[i].Find(text); }
                }
                double oneMs = watch.Elapsed.TotalMilliseconds / texts.Count;
                GC.KeepAlive(automaton);
                report.Append($"[{(shortAnchors ? "one-word" : "three-word")} anchors] {count}: built {buildMs:F0} ms, {builtMb} MB, {retainedKb:F0} KB retained; a text not in the file: every anchor {linearMs:F2} ms ({linearTried / texts.Count} tried), by first pair {pairMs:F2} ms ({pairTried / texts.Count} tried, index {indexMs:F1} ms), ONE PASS over the text {oneMs:F3} ms ({oneTried / texts.Count} tried; built {automatonBuildMs:F0} ms, ~{automatonKb:F0} KB); ");
            }
            check(true, "MEASURED templates of « word [!v*0] word… »: " + report,
                "the prototype's way (every template whose anchor is in the text is tried) against an index by the anchor's first two characters, before any is wired");
        }

        // The automaton of the anchors, alone: what it costs to build and to KEEP (allocated while building, and what stays: a table entry, two links and the ends of a node,
        // about 60 bytes — the heap's own count of what is retained is too coarse at this size and went negative), for the anchors of three kinds of text — words of Latin letters, words of
        // two to four characters from a script of three thousand, and anchors of ONE character — at 20 000 templates; and what a
        // text costs. ⚠ The memory KEPT is an ESTIMATE (a node is a table entry, two links and the ends: about 60 bytes), not a
        // measure: the heap's own count of what is retained (GC.GetTotalMemory) came out negative and nil at this size. What is
        // held is the whole index's allocation against a file read (DisplayMatchChecks.WhatItCosts). Then the templates that ARRIVE after the file was entered: read beside the automaton in a list, whose cost per
        // text is measured against the automaton's to say how many arrivals make the list as dear.
        private static void WhatTheAutomatonCosts(Action<bool, string, string> check)
        {
            var random = new Random(3);
            const int count = 20000;
            var report = new StringBuilder();
            foreach (string kind in new[] { "letters", "ideographs", "one character" })
            {
                var anchors = new List<string>(count);
                for (int i = 0; i < count; i++)
                {
                    var sb = new StringBuilder();
                    int length = kind == "one character" ? 1 : 2 + random.Next(kind == "letters" ? 10 : 3);
                    for (int c = 0; c < length; c++) sb.Append(kind == "letters" ? (char)('a' + random.Next(26)) : (char)(0x4E00 + random.Next(3000)));
                    anchors.Add(sb.ToString());
                }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                long allocated0 = GC.GetAllocatedBytesForCurrentThread();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var automaton = new AnchorAutomaton();
                for (int i = 0; i < count; i++) automaton.Add(anchors[i], i);
                automaton.Build();
                double buildMs = watch.Elapsed.TotalMilliseconds;
                long builtAllocatedKb = (GC.GetAllocatedBytesForCurrentThread() - allocated0) / 1024;
                // a text of about 200 characters of the same kind
                string Text() { var sb = new StringBuilder(); for (int c = 0; c < 200; c++) sb.Append(kind == "letters" ? (char)('a' + random.Next(26)) : (char)(0x4E00 + random.Next(3000))); return sb.ToString(); }
                var texts = Enumerable.Range(0, 300).Select(_ => Text()).ToList();
                var seen = new HashSet<int>();
                watch.Restart();
                int candidates = 0;
                foreach (string text in texts) { seen.Clear(); automaton.Candidates(text, seen); candidates += seen.Count; }
                double textMs = watch.Elapsed.TotalMilliseconds / texts.Count;
                watch.Restart();
                int linear = 0;
                foreach (string text in texts) for (int i = 0; i < count; i++) if (text.IndexOf(anchors[i], StringComparison.Ordinal) >= 0) linear++;
                double linearMs = watch.Elapsed.TotalMilliseconds / texts.Count;
                report.Append($"[{kind}] {count} anchors: built {buildMs:F0} ms, {automaton.Nodes} nodes, {builtAllocatedKb} KB allocated, about {automaton.Nodes * 60 / 1024} KB kept (60 bytes a node: its table entry, two links, the ends); a text of 200 characters {textMs:F3} ms ({candidates / texts.Count} candidates; every anchor in turn {linearMs:F2} ms, {linear / texts.Count}); ");
            }

            // the arrivals: how many anchors read one after the other cost a text as much as the automaton does
            {
                var anchors = new List<string>();
                for (int i = 0; i < 20000; i++) anchors.Add("w" + random.Next(1000000).ToString(System.Globalization.CultureInfo.InvariantCulture) + " x");
                var automaton = new AnchorAutomaton();
                for (int i = 0; i < anchors.Count; i++) automaton.Add(anchors[i], i);
                automaton.Build();
                string text = string.Join(" ", Enumerable.Range(0, 30).Select(_ => "w" + random.Next(1000000).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                var seen = new HashSet<int>();
                const int rounds = 2000;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int r = 0; r < rounds; r++) { seen.Clear(); automaton.Candidates(text, seen); }
                double passMs = watch.Elapsed.TotalMilliseconds / rounds;
                watch.Restart();
                int hits = 0;
                for (int r = 0; r < rounds; r++) for (int i = 0; i < 1000; i++) if (text.IndexOf(anchors[i], StringComparison.Ordinal) >= 0) hits++;
                double perAnchorMs = watch.Elapsed.TotalMilliseconds / rounds / 1000;
                watch.Restart();
                var rebuilt = new AnchorAutomaton();
                for (int i = 0; i < anchors.Count; i++) rebuilt.Add(anchors[i], i);
                rebuilt.Build();
                double rebuildMs = watch.Elapsed.TotalMilliseconds;
                report.Append($"ARRIVALS: one pass of the automaton over a text {passMs:F4} ms; one waiting anchor looked for {perAnchorMs * 1000000:F0} ns, so {passMs / perAnchorMs:F0} waiting templates cost a text what the automaton does; made again from 20 000 anchors {rebuildMs:F0} ms ({hits}).");
            }
            check(true, "MEASURED the automaton of the anchors: " + report, "built with the file, kept; read once a text; the templates that arrive wait beside it until the scene changes");
        }

    }
}
