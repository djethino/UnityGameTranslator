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
    /// BENCH, not a check: what the mod would SHOW for each line an optimisation takes out, read with the optimised file, against what that line shows today
    /// (`retired <optimised file> <file before> <retired.json>`). The optimisation promises a removed line is reproduced word for word by a template: this is the
    /// mod's own display (TextGate.Lookup over DisplayMatch, format 2 lists read) saying whether it is. Files only; numbers are put back as 7 on both sides.
    /// </summary>
    internal static class RetiredCheck
    {
        public static int Run(string optimisedPath, string beforePath, string retiredPath)
        {
            var optimised = JObject.Parse(File.ReadAllText(optimisedPath));
            var before = JObject.Parse(File.ReadAllText(beforePath));
            var retired = JArray.Parse(File.ReadAllText(retiredPath)).Select(t => (string)t).ToList();

            var store = TranslationFileEntries.ReadAll(optimised).Entries;
            new LinkIndex(Casing.UpperFirst, Casing.LowerFirst).Rebuild(store);   // what the mod does when a file loads: sentences citing a term get their shown text
            var display = DisplayMatch.For(store, optimised["_lists"]);
            display.Settle();
            var old = TranslationFileEntries.ReadAll(before).Entries;

            string Shown(string withSlots) => System.Text.RegularExpressions.Regex.Replace(withSlots ?? "", @"\[!v\*\d+\]", "7");

            int same = 0, differs = 0, missed = 0, still = 0;
            var samples = new List<string>();
            foreach (string key in retired)
            {
                if (store.ContainsKey(key)) { still++; continue; }
                if (!old.TryGetValue(key, out var was)) continue;
                var look = TextGate.Lookup(Shown(key), false, store, true, null, null, display);
                if (look.Outcome != GateOutcome.Hit) { missed++; samples.Add($"NOT SHOWN  {key}\n             was « {Shown(was.Value)} »  ({look.Outcome})"); continue; }
                if (look.Value == Shown(was.Value)) same++;
                else { differs++; samples.Add($"DIFFERS    {key}\n             was « {Shown(was.Value)} »\n             now « {look.Value} »  (stage {look.Stage})"); }
            }
            Console.WriteLine($"{retired.Count} lines taken out: {same} shown word for word, {differs} shown otherwise, {missed} no longer translated, {still} still lines of the file");

            // the lines that stay: what the player reads (a sentence citing a term shows its resolved text) against what it read before
            int keptSame = 0, keptOther = 0;
            var keptSamples = new List<string>();
            foreach (var pair in store)
            {
                if (!old.TryGetValue(pair.Key, out var was) || pair.Key.Contains("[!T*")) continue;
                if (pair.Value.ShownOrValue == was.Value) { keptSame++; continue; }
                keptOther++;
                keptSamples.Add($"KEPT, NOW  {pair.Key}\n             was « {was.Value} »\n             now « {pair.Value.ShownOrValue} »");
            }
            Console.WriteLine($"lines that stay: {keptSame} read as before, {keptOther} read otherwise (the checks' rewrites among them)");
            foreach (var s in keptSamples) Console.WriteLine("  " + s);
            foreach (var s in samples) Console.WriteLine("  " + s);
            return differs + missed == 0 ? 0 : 1;
        }
    }
}
