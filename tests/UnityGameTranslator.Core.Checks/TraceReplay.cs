using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// `dotnet run -- replay &lt;text-trace-….jsonl&gt; [max-diffs]` — plays a trace recorded in a game
    /// (Engine/TextTrace) through the router, write by write, and says where it answers differently
    /// from what the mod did while recording.
    ///
    /// 🔴 **Why**: the router was moved out of the engine; a recorded game is the one witness of
    /// what the code did BEFORE, on real sequences nobody would have thought to write as cases. A
    /// difference is either a deliberate fix or a regression, and the list says which lines to read.
    ///
    /// ⚠ What a trace cannot carry is left out on purpose, and each is a known source of
    /// differences, not a defect of the replay: a translation that came back while no component
    /// was waiting for it (no `arrive` line), the game's variables and number patterns, and our own
    /// writes, which are in the trace as the writes they became.
    ///
    /// ⚠ Traces hold the game's own text: they are read from where they were recorded, never
    /// copied into this repository.
    /// </summary>
    internal static class TraceReplay
    {
        /// <summary>Bench: which lines may be a piece of another — null: every one; "terms": declared terms only; "declared": a declared term or an entry of a list of the game (<c>--pieces</c>).</summary>
        public static string PiecesRule;
        /// <summary>Bench: an open hole keeps a name no entry knows (<c>--open-holes</c>).</summary>
        public static bool OpenHoles;
        /// <summary>BENCH: the file's `_lists` are read by the display (closed slots answer); off in the game until the decision is taken.</summary>
        public static bool Lists;
        /// <summary>Bench: where to write the last answer given for each text the game wrote (<c>--answers</c>).</summary>
        public static string AnswersOut;

        public static int Run(string tracePath, int maxDiffs, int debugFrame, int sweepEvery, string keepOut = null)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var host = new ReplayHost { RightToLeft = false, WritesThrough = false, DebugFrame = debugFrame, KeepsUnknownWords = keepOut != null };
            var router = new TextRouter(host);
            host.Router = router;
            // `--open-holes` (bench): an open hole of a template may keep one whole word no entry knows, when nothing translates
            if (OpenHoles) host.GameDisplay.OpenHolesKeep = true;
            var answered = new Dictionary<string, string>(StringComparer.Ordinal);

            var boxes = new Dictionary<long, ReplayBox>();
            ReplayBox BoxOf(long cid)
            {
                if (!boxes.TryGetValue(cid, out var b)) boxes[cid] = b = new ReplayBox { Id = cid };
                return b;
            }

            int writes = 0, diffs = 0, shown = 0, heldDiffs = 0;
            var cutsAt = new List<string>();
            // For each line sent for translation, the write that sent it and what the component
            // held just before — what to read when a word goes out alone.
            var causes = new Dictionary<string, string>();
            int lastFrame = int.MinValue;
            string folder = Path.GetDirectoryName(Path.GetFullPath(tracePath));

            // 🔴 Answers go in at the START of the frame they were recorded in: the worker stores
            // an answer before the main thread's writes of that frame, while the trace records the
            // arrival after them. Replayed in trace order, the game read back a translation the
            // replay did not have yet, and the router saw its own output as new text.
            var answers = new SortedDictionary<int, List<(string o, string tr)>>();
            foreach (string line in File.ReadLines(tracePath))
            {
                if (line.IndexOf("\"k\":\"arrive\"", StringComparison.Ordinal) < 0) continue;
                var a = JObject.Parse(line);
                int af = (int)a["f"];
                if (!answers.TryGetValue(af, out var list)) answers[af] = list = new List<(string, string)>();
                list.Add(((string)a["o"], (string)a["tr"]));
            }
            void AnswersUpTo(int frame)
            {
                while (answers.Count > 0)
                {
                    var first = answers.Keys.First();
                    if (first > frame) break;
                    // Stored only: what the mod then wrote with it is in the trace as the writes
                    // it became, and replaying those is replaying the application.
                    foreach (var (o2, tr2) in answers[first]) host.Add(o2, tr2);
                    answers.Remove(first);
                }
            }

            foreach (string line in File.ReadLines(tracePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var o = JObject.Parse(line);
                string k = (string)o["k"];

                if (k == "start")
                {
                    string copy = (string)o["translations"];
                    if (copy != null)
                    {
                        var file = JObject.Parse(File.ReadAllText(Path.Combine(folder, copy)));
                        if (PiecesRule != null)
                        {
                            var entries = new HashSet<string>(StringComparer.Ordinal);
                            if ((PiecesRule == "declared" || PiecesRule == "declared-alone" || PiecesRule == "declared-kept") && file["_lists"]?["lists"] is JObject lists)
                                foreach (var list in lists.Properties())
                                    if (list.Value["values"] is JArray values) foreach (var v in values) entries.Add((string)v);
                            bool termsOnly = PiecesRule == "terms";
                            Func<string, TranslationEntry, bool> declared = (key, line) => (line.Fields != null && line.Fields.Term) || (!termsOnly && entries.Contains(key));
                            // `terms` and `declared`: a line outside the rule is no piece AT ALL (the strict reading); `declared-alone`: it is still
                            // answered when it is the only piece of its text, and no piece beside another
                            if (PiecesRule == "declared-alone" || PiecesRule == "declared-kept") { host.GameDisplay.AloneRule = declared; host.GameDisplay.AloneRuleOnlyKeeping = PiecesRule == "declared-kept"; }
                            else host.GameDisplay.PieceRule = declared;
                        }
                        foreach (var kv in TranslationFileEntries.ReadAll(file).Entries)
                            host.AddEntry(kv.Key, kv.Value);
                        host.FileLoaded();
                        if (Lists && file["_lists"] != null) host.GameDisplay.UseFormatTwo(file["_lists"]);
                        Console.WriteLine($"file: {host.GameStore.Count} entries from {copy}{(Lists && file["_lists"] != null ? ", " + host.GameDisplay.FormatTwo.Lists.Count + " lists, " + host.GameDisplay.FormatTwo.Templates.Count + " closed templates" : "")}");
                    }
                    continue;
                }

                int f = o["f"] != null ? (int)o["f"] : lastFrame;
                host.Frame = f;
                if (o["t"] != null) host.Now = (float)(double)o["t"];

                // The stabiliser runs once a frame in the game.
                if (f != lastFrame)
                {
                    AnswersUpTo(f);
                    int before = host.Queued.Count;
                    router.ProcessStabilizedTypewriting();
                    router.SettleTokenTexts();
                    for (int i = before; i < host.Queued.Count; i++)
                        causes[host.Queued[i].Text] = $"f={f} the stabiliser sent what it had held";

                    // `--sweep N`: the scene sweep, every N frames — it reads each component back
                    // and asks the lookup directly, as TranslatorScanner does. A trace does not
                    // record it (it is not a game write), and it reaches paths the setter never does.
                    if (sweepEvery > 0 && f / sweepEvery != lastFrame / sweepEvery)
                    {
                        int beforeSweep = host.Queued.Count;
                        foreach (var box in boxes.Values)
                        {
                            if (string.IsNullOrEmpty(box.Shown)) continue;
                            string swept = router.Translate(box.Shown, box);
                            if (swept != box.Shown) host.GameWrites(box, swept);
                        }
                        for (int i = beforeSweep; i < host.Queued.Count; i++)
                            causes[host.Queued[i].Text] = $"f={f} the sweep sent what a component showed";
                    }
                    lastFrame = f;
                }

                switch (k)
                {
                    case "write":
                    {
                        writes++;
                        if (writes % 5000 == 0) cutsAt.Add($"{writes}: {host.GameDisplay.CutsKept}");
                        var box = BoxOf((long)o["c"]);
                        string recorded = (string)o["out"];
                        // What the component really held, when the trace says (recorded since
                        // 2026-09-26): the game's truth wins over what the replay rebuilt, and each
                        // disagreement is counted — it is a place where the router's picture of
                        // the screen is wrong.
                        string held = (string)o["held"];
                        // ⚠ A component the replay has not seen written yet holds whatever the game
                        // put there before recording began: not a disagreement.
                        if (o["held"] != null && held != box.Shown && !string.IsNullOrEmpty(box.Shown))
                        {
                            heldDiffs++;
                            if (heldDiffs <= 5)
                                Console.WriteLine($"--- held #{heldDiffs} at f={f} comp={box.Id}: replay [{Clip(box.Shown)}] game [{Clip(held)}]");
                        }
                        if (o["held"] != null) box.Shown = held;
                        int queuedBefore = host.Queued.Count;
                        string previous = box.Shown;
                        string replayed = host.GameWrites(box, (string)o["in"]);
                        answered[(string)o["in"]] = replayed;
                        if (f == debugFrame)
                            Console.WriteLine($"  WRITE comp={box.Id} [{Clip((string)o["in"])}] -> [{Clip(replayed)}]");
                        for (int i = queuedBefore; i < host.Queued.Count; i++)
                            causes[host.Queued[i].Text] = $"f={f} after [{Clip(previous)}] came [{Clip((string)o["in"])}]";
                        if (replayed != recorded)
                        {
                            diffs++;
                            if (diffs <= maxDiffs)
                            {
                                Console.WriteLine($"--- diff #{diffs} at f={f} t={(double)o["t"]:F2} comp={box.Id}");
                                Console.WriteLine($"  in       [{Clip((string)o["in"])}]");
                                Console.WriteLine($"  recorded [{Clip(recorded)}]");
                                Console.WriteLine($"  replayed [{Clip(replayed)}]");
                            }
                        }
                        break;
                    }
                    case "shown":
                        shown++;
                        host.Presented(BoxOf((long)o["c"]), (string)o["logical"], (string)o["shown"]);
                        break;
                    // "arrive": stored at the start of its frame (AnswersUpTo, above).
                }
            }

            // A word sent alone: one or two words ending with the space that separated it from
            // the next — the mark of a layout pass cut into pieces.
            bool IsWordPart(string t) => t.EndsWith(" ") && t.Trim().Split(' ').Length <= 2
                                         && System.Text.RegularExpressions.Regex.IsMatch(t, "[A-Za-z]");
            int words = 0;
            foreach (var q in host.Queued) if (IsWordPart(q.Text)) words++;
            Console.WriteLine($"{host.Queued.Count} line(s) sent for translation, {words} of them words sent alone");
            int listed = 0;
            // REPLAY_LIST=1: every line sent, however many.
            bool listAll = Environment.GetEnvironmentVariable("REPLAY_LIST") != null;
            foreach (var q in host.Queued)
                if ((IsWordPart(q.Text) || host.Queued.Count <= 60 || listAll) && (listAll || listed++ < 60))
                {
                    Console.WriteLine($"  {(IsWordPart(q.Text) ? "sent alone" : "sent")}: [{Clip(q.Text)}] comp={q.Box?.Id}");
                    if (causes.TryGetValue(q.Text, out string cause)) Console.WriteLine($"    {cause}");
                    else Console.WriteLine("    (sent by the stabiliser, from a text held since)");
                }
            Console.WriteLine($"{host.LayoutPasses.Count} layout pass(es) recognised");
            foreach (string whole in host.LayoutPasses.GetRange(0, Math.Min(5, host.LayoutPasses.Count)))
                Console.WriteLine($"  laid out: [{Clip(whole)}]");
            {
                // What the kept cuts of Composed hold at the end of the session, and what that costs once forgotten.
                int kept = host.GameDisplay.CutsKept;
                long held = GC.GetTotalMemory(true);
                host.GameDisplay.SceneChanged();
                long freed = held - GC.GetTotalMemory(true);
                Console.WriteLine($"kept cuts: {kept} at the end, {freed / 1024} KB retained; growth by writes: {string.Join(", ", cutsAt)}");
            }
            if (keepOut != null) KeepReport(host, keepOut);
            if (AnswersOut != null)
            {
                var all = new JObject();
                foreach (var kv in answered) all[kv.Key] = kv.Value;
                File.WriteAllText(AnswersOut, all.ToString());
                Console.WriteLine($"{answered.Count} distinct text(s) the game wrote, answered -> {AnswersOut}");
            }
            Console.WriteLine($"{writes} writes replayed, {shown} presented forms, {diffs} answered differently, {heldDiffs} held a text the replay did not expect");
            return diffs == 0 ? 0 : 1;
        }

        /// <summary>
        /// `--keep <out.json>`: as with the backend off. Every text the router sent is composed with its unknown words kept, and each
        /// line that keeps a word is judged by each candidate criterion (KeptWords): kept (shown composed) or refused (left whole
        /// in the game's language, still queued). The lines are written to the file; the counts and the lines the two candidates
        /// judge differently are printed. A PROPOSITION to the user, not a decision.
        /// </summary>
        private static void KeepReport(ReplayHost host, string keepOut)
        {
            var display = host.GameDisplay;
            var lines = new JArray();
            int a = 0, b = 0, cc = 0, all = 0, both = 0, onlyA = 0, onlyB = 0, neither = 0;
            var differing = new List<string>();
            foreach (string text in host.Sent.OrderBy(t => t, StringComparer.Ordinal))
            {
                display.KeptCriterion = KeptWords.Candidate.Everything;
                string shown = TextGate.ComposeKeeping(text, host.GameStore, host.NormalizeNumbers, null, display, out var kept);
                if (shown == null || kept.Count == 0) continue;
                display.KeptCriterion = KeptWords.Candidate.UnknownNotAboveKnown;
                bool keepA = TextGate.ComposeKeeping(text, host.GameStore, host.NormalizeNumbers, null, display, out _) != null;
                display.KeptCriterion = KeptWords.Candidate.NoBlankInAKeptItem;
                bool keepB = TextGate.ComposeKeeping(text, host.GameStore, host.NormalizeNumbers, null, display, out _) != null;
                display.KeptCriterion = KeptWords.Candidate.UnknownNotAboveKnownOursKnown;
                bool keepC = TextGate.ComposeKeeping(text, host.GameStore, host.NormalizeNumbers, null, display, out _, host.Router.IsOursWord) != null;
                all++; if (keepA) a++; if (keepB) b++; if (keepC) cc++;
                if (keepA && keepB) both++; else if (keepA) onlyA++; else if (keepB) onlyB++; else neither++;
                lines.Add(new JObject { ["text"] = text, ["shown"] = shown, ["kept"] = new JArray(kept), ["unknownNotAboveKnown"] = keepA, ["noBlankInAKeptItem"] = keepB, ["oursKnown"] = keepC });
                if (keepA != keepB) differing.Add($"  {(keepA ? "(a) keeps, (b) refuses" : "(b) keeps, (a) refuses")}: [{Clip(text)}] -> [{Clip(shown)}] kept: {string.Join(" | ", kept.Select(Clip))}");
            }
            display.KeptCriterion = KeptWords.Active;
            File.WriteAllText(keepOut, lines.ToString());
            Console.WriteLine($"--keep: {all} line(s) keep a word; (a) unknown content <= known content keeps {a}, refuses {all - a}; (b) no blank in a kept item keeps {b}, refuses {all - b}; (c) as (a) with our own words known keeps {cc}, refuses {all - cc}; both keep {both}, only (a) {onlyA}, only (b) {onlyB}, neither {neither} -> {keepOut}");
            foreach (string d in differing) Console.WriteLine(d);
        }

        private static string Clip(string s)
        {
            if (s == null) return "null";
            s = s.Replace("\r", "\\r").Replace("\n", "\\n");
            return s.Length <= 160 ? s : s.Substring(0, 80) + " … " + s.Substring(s.Length - 70);
        }
    }
}
