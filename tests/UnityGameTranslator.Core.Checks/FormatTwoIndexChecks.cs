using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The index of what a file of the format 2 says (<see cref="FormatTwoIndex"/>): the game's lists, the templates over them with the
    /// socle's identifiers, the terms, and what a template takes of an entry. Files INVENTED here (no game's words), and the web site's
    /// showcase fixture when it is found (read only; the main folder holds it, not this repository).
    /// </summary>
    internal static class FormatTwoIndexChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            Lists(check);
            Templates(check);
            WhatAnEntryGives(check);
            WhatASlotsListSays(check);
            WhenTheFileIsWrong(check);
            TheGameTokens(check);
            ByEvent(check);
            TheShowcase(check);
        }

        private static JObject File2(Action<JObject> change = null)
        {
            var file = new JObject
            {
                ["_engine_version"] = 2,
                ["_uuid"] = "u-1",
                ["_lists"] = new JObject
                {
                    ["lists"] = new JObject
                    {
                        ["kinds"] = new JObject { ["values"] = new JArray("Sword", "Axe"), ["join"] = " and " },
                        ["tiers"] = new JObject { ["values"] = new JArray("Old", "New") },
                    },
                },
                ["Sword"] = new JObject
                {
                    ["v"] = "Epee", ["t"] = "V", ["term"] = true,
                    ["forms"] = new JObject { ["f1"] = "epees", ["f2"] = "d'epee" },
                    ["use"] = new JObject { ["tAAAAAAAAAAAA"] = "f1", ["tBBBBBBBBBBBB"] = new JObject { ["c0"] = "f1", ["c1"] = "f2" } },
                    ["class"] = new JObject { ["tBBBBBBBBBBBB"] = "c1" },
                },
                ["Axe"] = new JObject { ["v"] = "Hache", ["t"] = "A" },
                ["Old"] = new JObject { ["v"] = "Ancien", ["t"] = "A" },
                ["[!L*tiers] [!L*kinds*=tiers]"] = new JObject { ["v"] = "[!L*kinds*=tiers] [!L*tiers]", ["t"] = "A" },
                ["Press"] = new JObject { ["v"] = "Appuyer", ["t"] = "H" },
            };
            change?.Invoke(file);
            return file;
        }

        private static (FormatTwoIndex Index, LineSet Store) Read(JObject file)
        {
            var store = TranslationFileEntries.ReadAll(file).Entries;
            var index = new FormatTwoIndex(store, file["_lists"]);
            index.Rebuild();
            return (index, store);
        }

        private static void Lists(Action<bool, string, string> check)
        {
            var (index, _) = Read(File2());
            check(index.Lists.Count == 2 && index.Lists["kinds"].Values.Count == 2 && index.Lists["kinds"].Values[1] == "Axe",
                "the game's lists are read as the socle writes them: a name, its entries in the game's order",
                "`_lists.lists[name].values`, not the prototype's `row`/`forms`/`agree`");
            check(index.Lists["kinds"].Join == " and " && index.Lists["tiers"].Join == null,
                "and the join of repeated entries, or nothing when the list says none", "a text, never an object");
            check(index.Problems.Count == 0, "a file that says nothing wrong has nothing to be told about", string.Join(" / ", index.Problems));
            var (withSeen, _) = Read(File2(f => f["_lists"]["lists"]["kinds"]["seen"] = new JArray("Bow", "Axe")));
            check(withSeen.Lists["kinds"].Values.Count == 3 && withSeen.Lists["kinds"].Values[2] == "Bow" && withSeen.Problems.Count == 0,
                "a list's `seen` (entries found in the lines or while playing) is read after what the game imposes, each entry once",
                "spec/translation-file/lists.md § seen: an extraction never removes them, a slot reads both");
            var none =new FormatTwoIndex(new Dictionary<string, TranslationEntry>());
            none.Rebuild();
            check(none.Lists.Count == 0 && none.Templates.Count == 0 && none.Problems.Count == 0 && none.TermCount == 0,
                "a file with no lists and no lines reads as nothing, and says nothing", "a format 1 file asks no question of this index");
        }

        private static void Templates(Action<bool, string, string> check)
        {
            var (index, _) = Read(File2());
            check(index.Templates.Count == 1 && index.Templates[0].Slots.Count == 2, "a key with closed slots is a template, its slots in reading order", "[!L*tiers] [!L*kinds*=tiers]");
            var slots = index.Templates[0].Slots;
            check(slots[0].List == "tiers" && !slots[0].Repeated && slots[0].Agrees == null
                  && slots[1].List == "kinds" && slots[1].Repeated && slots[1].Agrees == "tiers",
                "each slot says its list, whether it repeats, and the slot it agrees with", "read by the socle's LineMarkers, not by a pattern of ours");
            check(index.Templates[0].Id == TemplateIds.Of("[!L*tiers] [!L*kinds*=tiers]") && index.TemplateOf("[!L*tiers] [!L*kinds*=tiers]") != null,
                "its identifier is the socle's", "an entry's `use` and `class` are keyed by it");
            check(index.TemplateOf("Sword") == null && index.TemplateOf("Press") == null, "a line with no closed slot is no template", "a term, an ordinary line");
        }

        private static void WhatAnEntryGives(Action<bool, string, string> check)
        {
            var (index, _) = Read(File2());
            check(index.TermCount == 1 && index.IsTerm("Sword") && !index.IsTerm("Axe") && !index.IsTerm("nothing"),
                "a term is a line that carries the mark, and nothing else is one", "an entry of a list is a line without it");
            check(index.FormText("Sword", "0") == "Epee" && index.FormText("Sword", "f2") == "d'epee" && index.FormText("Sword", "f9") == null && index.FormText("Axe", "f1") == null,
                "the written form of an entry: `0` is its own translation, a form id one it holds, an unknown id nothing", "never a guess");
            check(index.FormFor("Sword", "tAAAAAAAAAAAA", "kinds") == "epees", "a template that has a `use` takes that form of the entry", "one form id");
            check(index.FormFor("Sword", "tBBBBBBBBBBBB", "kinds", "c1") == "d'epee" && index.FormFor("Sword", "tBBBBBBBBBBBB", "kinds", "c0") == "epees",
                "a `use` per agreement class takes the form of the class asked", "the class of the other slot's entry");
            check(index.FormFor("Sword", "tBBBBBBBBBBBB", "kinds") == "Epee", "a `use` per class with no class asked reads the entry's own text", "nothing to choose with");
            check(index.FormFor("Sword", "tCCCCCCCCCCCC", "kinds") == "Epee" && index.FormFor("Axe", "tAAAAAAAAAAAA", "kinds") == "Hache",
                "an entry with no `use` for the template gives its own translation", "the rule of the contract");
            check(index.FormFor("Nobody", "tAAAAAAAAAAAA", "kinds") == null, "an entry that is no line of the file gives nothing", "the template then matches the entry as the game wrote it");
            check(index.ClassOf("Sword", "tBBBBBBBBBBBB") == "c1" && index.ClassOf("Sword", "tAAAAAAAAAAAA") == null && index.ClassOf("Axe", "tBBBBBBBBBBBB") == null,
                "the class an entry gives is read per template", "absent is none");
        }

        private static void WhatASlotsListSays(Action<bool, string, string> check)
        {
            // an entry read by two slots of one template, over two lists: the `use` of each list (T:LIST), and the template's own (T)
            var (index, _) = Read(File2(f =>
            {
                f["Sword"]["use"] = new JObject { ["tAAAAAAAAAAAA:kinds"] = "f2", ["tAAAAAAAAAAAA"] = "f1" };
            }));
            check(index.FormFor("Sword", "tAAAAAAAAAAAA", "kinds") == "d'epee", "a slot that reads a list takes the form its `T:LIST` names", "TemplateUses.For: the slot's own use first");
            check(index.FormFor("Sword", "tAAAAAAAAAAAA", "tiers") == "epees", "…and a slot over another list takes the template's `T`", "the use that holds for the whole template");
            check(index.FormFor("Sword", "tZZZZZZZZZZZZ", "kinds") == "Epee", "…and a template the entry says nothing about takes its own translation", "the rule of the contract");

            (index, _) = Read(File2(f => { f["_lists"]["lists"]["kinds"]["join_case"] = "lower-first"; f["_lists"]["lists"]["tiers"]["join_case"] = "sideways"; }));
            check(index.Lists["kinds"].JoinCase == "lower-first" && index.Lists["tiers"].JoinCase == null && index.Problems.Count == 1 && index.Problems[0].Contains("tiers"),
                "a list's `join_case` is read; one that is neither case is named and ignored", "ListJoin.IsCase");
            check(index.Joined("kinds", new[] { "Sword", "Axe" }) == "Sword and axe" && index.Joined("tiers", new[] { "Old", "New" }) == "OldNew" && index.Joined("none", new[] { "a" }) == "",
                "entries are joined as the list says: what stands between, the case of the ones after the first, the capital kept when it says nothing", "Common.ListJoin.Join, never a join written here");
        }

        private static void WhenTheFileIsWrong(Action<bool, string, string> check)
        {
            var (index, _) = Read(File2(f => f["_lists"]["lists"]["bad:name"] = new JObject { ["values"] = new JArray("x") }));
            check(index.Lists.Count == 2 && index.Problems.Count == 1 && index.Problems[0].Contains("bad:name"),
                "a list with a name no slot can write is named and left out; the others are read", "never repaired, never dropped silently");
            (index, _) = Read(File2(f => f["_lists"]["lists"]["empty"] = new JObject { ["join"] = ", " }));
            check(index.Lists.Count == 2 && index.Problems.Count == 1 && index.Problems[0].Contains("empty") && index.Problems[0].Contains("values"),
                "a list with no `values` is named and left out", "the rest of the file is still read");
            (index, _) = Read(File2(f => f["_lists"]["lists"]["numbers"] = new JObject { ["values"] = new JArray("a", 3) }));
            check(index.Lists.Count == 2 && index.Problems.Count == 1 && index.Problems[0].Contains("numbers"), "a list holding what is not a text is named and left out", "an entry is a text");
            (index, _) = Read(File2(f => f["_lists"] = new JObject { ["kinds"] = new JObject { ["values"] = new JArray("a") } }));
            check(index.Lists.Count == 0 && index.Problems.Count >= 1 && index.Problems[0].Contains("lists"),
                "a `_lists` with no `lists` object reads no list, and says so", "the shape the prototype used is not the contract's");
            (index, _) = Read(File2(f =>
            {
                f["_lists"]["lists"] = new JObject { ["kinds"] = new JObject { ["values"] = new JArray("Sword") } };
            }));
            check(index.Problems.Count == 1 && index.Problems[0].Contains("tiers") && index.Problems[0].StartsWith("Template ", StringComparison.Ordinal),
                "a template over a list the file does not hold is named: it matches nothing", "the writer's `slot-list-missing`, seen from the reader");
        }

        private static void TheGameTokens(Action<bool, string, string> check)
        {
            var (index, _) = Read(File2());
            check(index.Tokens.Count == 0, "a file with no `tokens` has no game token", "absent = none known");
            (index, _) = Read(File2(f => f["_lists"]["tokens"] = new JArray("#PlayerName#", "{p3}", "{p3}")));
            check(index.Tokens.Count == 2 && index.Tokens[0] == "#PlayerName#" && index.Tokens[1] == "{p3}" && index.Problems.Count == 0,
                "the game's tokens are read as the socle reads them, each once", "GameTokenList.Read");
            (index, _) = Read(File2(f => f["_lists"]["tokens"] = new JArray("#A#", "", "x[!v*0]", 5, "{b}")));
            check(index.Tokens.Count == 2 && index.Tokens[0] == "#A#" && index.Tokens[1] == "{b}" && index.Problems.Count == 3,
                "a token that is empty, holds a marker or is no text is named and left out; the others are read", "never repaired, never dropped silently");
            (index, _) = Read(File2(f => f["_lists"]["tokens"] = "#A#"));
            check(index.Tokens.Count == 0 && index.Problems.Count == 1 && index.Problems[0].Contains("tokens"), "a `tokens` that is no array reads none, and says so", "the lists are still read");
            check(index.Lists.Count == 2, "and the lists are read all the same", "one section, two readings");
        }

        private static void ByEvent(Action<bool, string, string> check)
        {
            var file = File2();
            var (index, store) = Read(file);
            store["[!L*kinds] of [!L*tiers]"] = new TranslationEntry { Value = "[!L*tiers] [!L*kinds]", Tag = "A" };
            check(index.Templates.Count == 1, "a line is not read before it is told", "events, not searches");
            index.Added("[!L*kinds] of [!L*tiers]");
            check(index.Templates.Count == 2 && index.TemplateOf("[!L*kinds] of [!L*tiers]") != null, "a template that arrives is read when it is told", "Added(key)");
            index.Added("[!L*kinds] of [!L*tiers]");
            check(index.Templates.Count == 2, "and told twice is read once", "no duplicate");
            store["Plain"] = new TranslationEntry { Value = "Simple", Tag = "A" };
            index.Added("Plain");
            check(index.Templates.Count == 2 && index.Problems.Count == 0, "a line that is no template changes nothing", "an ordinary arrival");
            store.Remove("[!L*kinds] of [!L*tiers]");
            index.Rebuild();
            check(index.Templates.Count == 1, "a file entered again is read from nothing", "Rebuild, as the display's indexes are");
        }

        private static void TheShowcase(Action<bool, string, string> check)
        {
            string path = Find(Path.Combine("website", "tests", "Fixtures", "format-two", "showcase.json"));
            if (path == null)
            {
                check(true, "the web site's showcase fixture is not beside this repository: only the invented files were read", "the main folder holds it, never this repository");
                return;
            }
            var file = JObject.Parse(File.ReadAllText(path));
            var (index, store) = Read(file);
            int terms = 0;
            foreach (var line in store.Values) if (line.Fields != null && line.Fields.Term) terms++;
            check(index.TermCount == terms && terms >= 4 && index.IsTerm("Star Coin") && !index.IsTerm("Not enough Star Coins!"),
                "the showcase's terms are the lines that carry the mark", $"{terms} of {store.Count} lines");
            check(index.FormText("Star Coin", "f1") == "pièces d'étoile" && index.FormText("Star Coin", "0") == "Pièce d'étoile",
                "and its forms are read", "f1 is the plural, 0 the entry's own");
            check(index.Problems.Count == 0 && index.Templates.Count == 0, "a file with links and no list has no template and nothing to say", "links are another reading (LinkReading)");
        }

        /// <summary>
        /// `format2 <file> --sweep`: the file read the way the mod reads it, then ASKED like the game would — every key as the game writes it, every
        /// key holding a number written with a number, every term's word, the file's lists read by the display — and what answered, rung by rung.
        /// Nothing is written.
        /// </summary>
        private static void Sweep(IDictionary<string, TranslationEntry> store, JObject file)
        {
            GC.Collect();
            long retained0 = GC.GetTotalMemory(true), alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var load = System.Diagnostics.Stopwatch.StartNew();
            // as the mod loads a file: the indexes made ONCE, with the file's lists when it has them (TranslatorCore.UseTheListsOfTheFile)
            var display = new DisplayMatch(store, file["_lists"]);
            double buildMs = load.Elapsed.TotalMilliseconds;
            double listsMs = 0;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            long retained = GC.GetTotalMemory(true) - retained0;
            Console.WriteLine($"load: the display of {store.Count} lines, with the file's lists, {buildMs:F0} ms; {allocated / 1024} KB allocated, {retained / 1024} KB retained");
            var lookups = System.Diagnostics.Stopwatch.StartNew();
            int exactKeys = 0, missedKeys = 0, numbered = 0, numberedHit = 0, terms = 0, termsHit = 0;
            var rungs = new Dictionary<string, int>();
            var missed = new List<string>();
            var slowest = new List<(double Ms, int Length, string Key)>();
            foreach (var kv in store)
            {
                var one = System.Diagnostics.Stopwatch.StartNew();
                var look = TextGate.Lookup(kv.Key, false, store, false, null, null, display);
                double took = one.Elapsed.TotalMilliseconds;
                if (took > 20) slowest.Add((took, kv.Key.Length, kv.Key.Substring(0, Math.Min(60, kv.Key.Length))));
                if (look.Outcome == GateOutcome.Miss) { missedKeys++; if (missed.Count < 6) missed.Add(kv.Key); }
                else exactKeys++;
                if (kv.Value.Fields != null && kv.Value.Fields.Term)
                {
                    terms++;
                    if (look.Outcome != GateOutcome.Miss) termsHit++;
                }
                if (kv.Key.Contains("[!v*"))
                {
                    numbered++;
                    // the game shows the number, not the slot
                    string shown = System.Text.RegularExpressions.Regex.Replace(kv.Key, @"\[!v\*\d+\]", "7");
                    var asked = TextGate.Lookup(shown, false, store, true, null, null, display);
                    string rung = asked.Outcome == GateOutcome.Miss ? "miss" : asked.Stage.ToString();
                    rungs[rung] = rungs.TryGetValue(rung, out int n) ? n + 1 : 1;
                    if (asked.Outcome != GateOutcome.Miss) numberedHit++;
                }
            }
            // the lines that hold a token of the game, as the game shows them once it filled each token: with a number, and with a name
            var tokens = file["_lists"]?["tokens"] as JArray;
            if (tokens != null && tokens.Count > 0)
            {
                int withToken = 0, byNumber = 0, byName = 0;
                var tokenTimer = System.Diagnostics.Stopwatch.StartNew();
                var unanswered = new List<string>();
                var unnamed = new List<string>();
                var slowTokens = new List<(double Ms, int Length, string Key)>();
                foreach (var kv in store)
                {
                    if (!tokens.Any(t => kv.Key.Contains((string)t))) continue;
                    withToken++;
                    string number = kv.Key, name = kv.Key;
                    foreach (string token in tokens.Select(t => (string)t).OrderByDescending(t => t.Length)) { number = number.Replace(token, "5"); name = name.Replace(token, "North Harbor"); }
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    if (TextGate.Lookup(number, false, store, true, null, null, display).Outcome != GateOutcome.Miss) byNumber++; else unanswered.Add(number);
                    double numberMs = timer.Elapsed.TotalMilliseconds; timer.Restart();
                    if (TextGate.Lookup(name, false, store, true, null, null, display).Outcome != GateOutcome.Miss) byName++; else unnamed.Add(name);
                    double nameMs = timer.Elapsed.TotalMilliseconds;
                    if (Math.Max(numberMs, nameMs) > 20) slowTokens.Add((Math.Max(numberMs, nameMs), number.Length, number.Substring(0, Math.Min(70, number.Length))));
                }
                Console.WriteLine($"tokens block: {tokenTimer.Elapsed.TotalMilliseconds:F0} ms for {withToken * 2} lookups");
                Console.WriteLine($"tokens: {withToken} lines hold one; shown with a number {byNumber} answer, shown with a name {byName} answer");
                foreach (var slow in slowTokens.OrderByDescending(x => x.Ms).Take(4)) Console.WriteLine($"  SLOW TOKEN LINE {slow.Ms:F0} ms, {slow.Length} chars: {slow.Key.Replace((char)10, (char)47)}");
                Console.WriteLine($"  slow token lines: {slowTokens.Count}");
                foreach (string line in unnamed.Take(70)) Console.WriteLine("  NOT ANSWERED WITH A NAME: " + (line.Length > 150 ? line.Substring(0, 150) + "…" : line).Replace((char)10, (char)47));
                foreach (string line in unanswered.Take(70)) Console.WriteLine("  NOT ANSWERED WITH A NUMBER: " + (line.Length > 150 ? line.Substring(0, 150) + "…" : line).Replace((char)10, (char)47));
            }
            foreach (var slow in slowest.OrderByDescending(x => x.Ms).Take(4)) Console.WriteLine($"  SLOW {slow.Ms:F0} ms, {slow.Length} chars: {slow.Key.Replace((char)10, (char)47)}");
            Console.WriteLine($"asked {store.Count} keys and {numbered} numbered texts in {lookups.Elapsed.TotalMilliseconds:F0} ms; the display holds {GC.GetTotalMemory(true) - retained0 + 0} bytes more than before it was made");
            Console.WriteLine($"sweep: {exactKeys} of {store.Count} keys answered as the game writes them ({missedKeys} not); {termsHit} of {terms} terms; {numberedHit} of {numbered} keys with a number answered with a number shown — by rung: {string.Join(", ", rungs.Select(r => r.Key + " " + r.Value))}");
            foreach (string key in missed) Console.WriteLine("  NOT ANSWERED: " + (key.Length > 90 ? key.Substring(0, 90) + "…" : key));
        }

        /// <summary>`format2 <file>`: the index of a real file, said — never written to.</summary>
        internal static int Report(string path, string[] args = null)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string text = System.IO.File.ReadAllText(path);
            GC.Collect();
            long before = GC.GetTotalMemory(true);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var file = JObject.Parse(text);
            double parseMs = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            long allocRead0 = GC.GetAllocatedBytesForCurrentThread();
            var store = TranslationFileEntries.ReadAll(file).Entries;
            long allocRead = GC.GetAllocatedBytesForCurrentThread() - allocRead0;
            double readMs = watch.Elapsed.TotalMilliseconds;
            long afterRead = GC.GetTotalMemory(true);
            watch.Restart();
            long allocIndex0 = GC.GetAllocatedBytesForCurrentThread();
            var index = new FormatTwoIndex(store, file["_lists"]);
            index.Rebuild();
            long allocIndex = GC.GetAllocatedBytesForCurrentThread() - allocIndex0;
            double indexMs = watch.Elapsed.TotalMilliseconds;
            long afterIndex = GC.GetTotalMemory(true);
            Console.WriteLine($"{store.Count} lines, format {store.Format}; {index.TermCount} terms; {index.Templates.Count} closed templates; {index.Lists.Count} lists ({index.Lists.Values.Sum(l => l.Values.Count)} entries); {index.Tokens.Count} game tokens; {index.Problems.Count} problem(s)");
            Console.WriteLine($"file {text.Length / 1024} KB: JSON parse {parseMs:F0} ms; lines read {readMs:F0} ms, {(afterRead - before) / 1024} KB retained (with the parsed document); the index {indexMs:F0} ms ({indexMs / readMs:P0} of the lines read), {(afterIndex - afterRead) / 1024} KB retained, {allocIndex / 1024} KB allocated against {allocRead / 1024} KB for the lines read ({(double)allocIndex / allocRead:P1})");
            int formAt = args == null ? -1 : Array.IndexOf(args, "--form");
            if (formAt > 0 && formAt + 3 < args.Length)
                Console.WriteLine($"form of \"{args[formAt + 1]}\" for template {args[formAt + 2]}, slot over \"{args[formAt + 3]}\"{(formAt + 4 < args.Length ? " class " + args[formAt + 4] : "")}: [{index.FormFor(args[formAt + 1], args[formAt + 2], args[formAt + 3], formAt + 4 < args.Length ? args[formAt + 4] : null)}]");
            if (args != null && Array.IndexOf(args, "--sweep") > 0) Sweep(store, file);
            foreach (string problem in index.Problems.Take(40)) Console.WriteLine("  PROBLEM " + problem);
            if (index.Problems.Count > 40) Console.WriteLine($"  … and {index.Problems.Count - 40} more");
            GC.KeepAlive(file); GC.KeepAlive(store);
            return index.Problems.Count == 0 ? 0 : 1;
        }

        internal static string Find(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, relative);
                if (System.IO.File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
