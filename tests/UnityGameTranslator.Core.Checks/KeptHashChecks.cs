using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The content hash kept between two questions: computed once while nothing it reads has
    /// changed, and again at every change — a hash kept too long is "up to date" said over
    /// unpublished changes.
    /// </summary>
    internal static class KeptHashChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            var lines = new Dictionary<string, string> { ["Play"] = "Jouer" };
            var ancestor = new Dictionary<string, string>();
            int computed = 0;
            string Compute() { computed++; return "h" + computed; }

            var kept = new KeptHash();
            string first = kept.Of(lines, lines.Count, ancestor, "u1", Compute);
            string again = kept.Of(lines, lines.Count, ancestor, "u1", Compute);
            check(first == "h1" && again == "h1" && computed == 1,
                "asked twice with nothing changed, the hash is computed once",
                "the corner overlay asks twice a second: each answer walked every line");

            lines["Play"] = "Lancer";
            kept.Changed();
            check(kept.Of(lines, lines.Count, ancestor, "u1", Compute) == "h2" && computed == 2,
                "a line edited in place, and said, is hashed again",
                "the same object, the same count: only the door that edited it knows");

            lines["Quit"] = "Quitter";
            check(kept.Of(lines, lines.Count, ancestor, "u1", Compute) == "h3",
                "a line added is hashed again even when no door said it",
                "the number of lines is read at every question");

            var reloaded = new Dictionary<string, string>(lines);
            check(kept.Of(reloaded, reloaded.Count, ancestor, "u1", Compute) == "h4",
                "another object holding the lines is hashed again",
                "a download or a merge reloads the file into new objects");

            check(kept.Of(reloaded, reloaded.Count, new Dictionary<string, string>(), "u1", Compute) == "h5",
                "another ancestor is hashed again", "the verdict compares against it");

            check(kept.Of(reloaded, reloaded.Count, ancestor, "u2", Compute) == "h6",
                "another lineage is hashed again", "the lineage is part of the hashed content");

            int before = computed;
            var failing = new KeptHash();
            bool nullTwice = failing.Of(lines, lines.Count, ancestor, "u1", () => { computed++; return null; }) == null
                             && failing.Of(lines, lines.Count, ancestor, "u1", () => { computed++; return null; }) == null;
            check(nullTwice && computed == before + 2,
                "a hash that could not be computed is not kept",
                "the next question has to try again, not be told nothing for good");

            // A change made WHILE the hash is computed: the kept hash must not cover it.
            var racing = new KeptHash();
            int runs = 0;
            racing.Of(lines, lines.Count, ancestor, "u1", () => { runs++; racing.Changed(); return "during"; });
            racing.Of(lines, lines.Count, ancestor, "u1", () => { runs++; return "after"; });
            check(runs == 2,
                "a change made while the hash was being computed is hashed at the next question",
                "the worker adds lines while the main thread asks");
        }
    }
}
