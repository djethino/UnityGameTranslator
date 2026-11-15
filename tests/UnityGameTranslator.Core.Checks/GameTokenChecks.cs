using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The game's own tokens (<c>_lists.tokens</c>, spec/translation-file/tokens.md): a text the game fills before it shows it —
    /// <c>Bring [amount] survivors here.</c> is shown <c>Bring 5 survivors here.</c> — is found again by its key, the token being a hole. The lines are
    /// the structure of a real file of a pass (its texts, with other words), the cases the 92 lines with a token of it asked.
    /// </summary>
    internal static class GameTokenChecks
    {
        private static TranslationEntry Line(string value) => new TranslationEntry { Value = value, Tag = "A" };

        private static Dictionary<string, TranslationEntry> File() => new Dictionary<string, TranslationEntry>
        {
            ["Bring [amount] survivors here."] = Line("Ramenez ici [amount] survivants."),
            ["Bring <b><color=black>[amount] survivors</color></b> here."] = Line("Ramenez ici <b><color=black>[amount] survivants</color></b>."),
            ["Can you deliver [amount] [cargoType]?"] = Line("Pouvez-vous livrer [amount] [cargoType] ?"),
            ["Welcome to [airport]!"] = Line("Bienvenue à [airport] !"),
            ["Reward: [reward]"] = Line("Récompense : [reward]"),
            ["medicine"] = Line("médicament"),
            ["fuel"] = Line("carburant"),
        };

        private static JToken Tokens(params string[] tokens) => new JObject { ["lists"] = new JObject(), ["tokens"] = new JArray(tokens) };

        private static string Asked(DisplayMatch display, IDictionary<string, TranslationEntry> store, string shown)
        {
            var look = TextGate.Lookup(shown, false, store, true, null, null, display);
            return look.Outcome == GateOutcome.Hit ? look.Value : null;
        }

        public static void Run(Action<bool, string, string> check)
        {
            var store = File();
            var display = new DisplayMatch(store, Tokens("[airport]", "[amount]", "[cargoType]", "[reward]"));

            check(Asked(display, store, "Bring 5 survivors here.") == "Ramenez ici 5 survivants.",
                "a token the game filled with a number is found again by its key", Asked(display, store, "Bring 5 survivors here."));
            check(Asked(display, store, "Bring <b><color=black>5 survivors</color></b> here.") == "Ramenez ici <b><color=black>5 survivants</color></b>.",
                "…also when the key's own tags wrap it", Asked(display, store, "Bring <b><color=black>5 survivors</color></b> here."));
            check(Asked(display, store, "Can you deliver 5 medicine?") == "Pouvez-vous livrer 5 médicament ?",
                "a token filled with a word the file translates elsewhere says it in the translation", Asked(display, store, "Can you deliver 5 medicine?"));
            check(Asked(display, store, "Welcome to North Harbor!") == "Bienvenue à North Harbor !",
                "a token filled with a text no line holds is kept as the game showed it", Asked(display, store, "Welcome to North Harbor!"));
            check(Asked(display, store, "Reward: 250") == "Récompense : 250", "a token at the end of a key", Asked(display, store, "Reward: 250"));

            // two tokens side by side, as the game's own lines write them (`Deliver [amount][cargoType]`): a number and then a name the file translates
            var side = new Dictionary<string, TranslationEntry>
            {
                ["Deliver [amount][cargoType]"] = Line("Livrer [amount][cargoType]"),
                ["Deliver [cargoType][amount]"] = Line("Livrer [cargoType][amount]"),
                ["Deliver[amount][cargoType]"] = Line("Livrer [amount] [cargoType]"),
                ["Wood"] = Line("Bois"), ["Fuel"] = Line("Carburant"),
            };
            var sideDisplay = new DisplayMatch(side, Tokens("[amount]", "[cargoType]"));
            string[] shownSide = { "Deliver 5Wood", "Deliver 5 Wood", "Deliver Wood5", "Deliver Wood 5", "Deliver5Wood", "Deliver5 Wood", "Deliver 12Fuel" };
            check(Asked(sideDisplay, side, "Deliver 5 Wood") == "Livrer 5 Bois",
                "two tokens side by side: a number then a name the file translates answers with one space", Asked(sideDisplay, side, "Deliver 5 Wood"));
            // whatever the game shows there, an answer never carries a half-made slot nor a doubled space (the key written with the tokens glued and a translation
            // that spaces them offered a lone space as the first token's value, and a cut that began inside a number slot)
            var damaged = shownSide.Select(t => t + " => " + Asked(sideDisplay, side, t)).Where(x => x.Contains("[!") || x.Contains("  ")).ToList();
            check(damaged.Count == 0, "…and no answer holds a half-made slot or a doubled space", string.Join(" | ", damaged));
            foreach (string only in new[] { "Deliver [amount][cargoType]", "Deliver [cargoType][amount]", "Deliver[amount][cargoType]" })
            {
                var one = new Dictionary<string, TranslationEntry> { [only] = side[only], ["Wood"] = side["Wood"], ["Fuel"] = side["Fuel"] };
                var oneDisplay = new DisplayMatch(one, Tokens("[amount]", "[cargoType]"));
                var bad = shownSide.Select(t => t + " => " + Asked(oneDisplay, one, t)).Where(x => x.Contains("[!") || x.Contains("  ")).ToList();
                check(bad.Count == 0, "…each of the three keys alone: " + only, string.Join(" | ", bad));
            }

            // what a token never takes
            check(Asked(display, store, "Bring 5 survivors") == null && Asked(display, store, "Welcome to") == null,
                "a text that is not the key's sentence is not answered (the token takes a value, never a missing half)", "Miss");
            check(Asked(display, store, "Welcome to <color=red>North</color> Harbor!") == null,
                "a token never takes the line's own markup with text around it", "Miss");
            check(Asked(display, store, "Welcome to Nor\nth!") == null, "…nor a text over two lines", "Miss");

            // the key with no token declared, and a file of the format 1: exactly what they answered before
            var noTokens = new DisplayMatch(File(), Tokens());
            var plainStore = File();
            var plain = new DisplayMatch(plainStore);
            check(Asked(noTokens, store, "Bring 5 survivors here.") == null && Asked(plain, plainStore, "Bring 5 survivors here.") == null
                  && Asked(plain, plainStore, "Welcome to North Harbor!") == null,
                "a file that names no token, and a file of the format 1, answer what they always answered: nothing", "the token is a hole only where the file says so");
            check(Asked(plain, plainStore, "Welcome to [airport]!") == "Bienvenue à [airport] !" && Asked(plain, plainStore, "medicine") == "médicament",
                "…and the exact text of a key still answers by its own rung", "the game that shows the token itself");

            // a longer token is read whole, never its beginning
            var longer = new Dictionary<string, TranslationEntry> { ["Left: [amount] and [amountLeft]"] = Line("Reste : [amount] et [amountLeft]") };
            var tokenOrder = new DisplayMatch(longer, Tokens("[amount]", "[amountLeft]"));
            check(Asked(tokenOrder, longer, "Left: 3 and 7") == "Reste : 3 et 7", "the longest token is read first: `[amountLeft]` is never `[amount]` and a rest", Asked(tokenOrder, longer, "Left: 3 and 7"));

            // two tokens side by side, their values glued with no place to cut between them: nothing answers, and nothing is searched for
            // length by length — every length of one of them was 3 s of a line of 600 characters (BYTES, the same on every machine)
            string paragraph = string.Concat(Enumerable.Repeat("The ship hums and the lights flicker while the crew waits quietly. ", 5));
            string adjacent = string.Concat(Enumerable.Range(0, 6).Select(n => paragraph + "[amount][cargoType]" + " end " + n + ". "));
            var long1 = new Dictionary<string, TranslationEntry> { [adjacent] = Line("Le vaisseau " + adjacent.Length) };
            var longDisplay = new DisplayMatch(long1, Tokens("[amount]", "[cargoType]"));
            string glued = adjacent.Replace("[amount]", "North Harbor").Replace("[cargoType]", "Quiet Bay");
            GC.Collect();
            long before = GC.GetAllocatedBytesForCurrentThread();
            var gluedLook = TextGate.Lookup(glued, false, long1, true, null, null, longDisplay);
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            check(gluedLook.Outcome == GateOutcome.Miss && used < 8 * 1024 * 1024,
                "two tokens side by side whose values glue are not searched length by length", $"{used / 1024} KB allocated, a line of {glued.Length} characters");

            // the duplicate the AI would have made: the form the game shows is answered, so the router no longer queues it
            check(TextGate.Lookup("Bring 5 survivors here.", false, store, true, null, null, display).Outcome == GateOutcome.Hit
                  && TextGate.Lookup("Bring 5 survivors here.", false, plainStore, true, null, null, plain).Outcome == GateOutcome.Miss,
                "the form the game shows is answered by the template, so it is never sent to the AI as a text of its own", "Hit with the token declared, Miss without");
        }
    }
}
