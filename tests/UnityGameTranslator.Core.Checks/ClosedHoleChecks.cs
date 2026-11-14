using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// A closed hole of a template (a slot over a list the game holds): it takes an ENTRY of its list, or several glued, never free
    /// text. Two things are held against a reference written another way, on random lists, templates and texts: the entries found
    /// at a place of a text (<see cref="ClosedSet"/>, kept sorted and narrowed by binary search), and the match a pattern with such
    /// holes gives (<see cref="TemplatePattern"/>, where the holes are tried one end after the other, shortest first, and the rest of
    /// the pattern decides).
    /// </summary>
    internal static class ClosedHoleChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            TheEntriesAtAPlace(check);
            AClosedHoleTakesAnEntryNeverFreeText(check);
        }

        private static readonly char[] Alphabet = { 'a', 'b', 'c' };

        private static string RandomText(Random random, int min, int max)
        {
            int n = random.Next(min, max + 1);
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++) sb.Append(Alphabet[random.Next(Alphabet.Length)]);
            return sb.ToString();
        }

        // ── the entries at a place ──────────────────────────────────────────────────────────

        private static void TheEntriesAtAPlace(Action<bool, string, string> check)
        {
            var random = new Random(20261114);
            int trials = 4000, differ = 0, hit = 0;
            string first = null;
            for (int t = 0; t < trials; t++)
            {
                var entries = new List<string>();
                int count = random.Next(0, 12);
                for (int i = 0; i < count; i++) entries.Add(RandomText(random, 1, 4));
                var set = new ClosedSet(entries);
                var held = new HashSet<string>(entries);
                // entries that come and go after it was made
                for (int i = 0; i < 4; i++)
                {
                    string e = RandomText(random, 1, 4);
                    if (random.Next(2) == 0) { set.Add(e); held.Add(e); } else { set.Remove(e); held.Remove(e); }
                }
                string text = RandomText(random, 0, 9);
                for (int at = 0; at <= text.Length; at++)
                {
                    var want = new List<int>();
                    for (int end = at + 1; end <= text.Length; end++) if (held.Contains(text.Substring(at, end - at))) want.Add(end);
                    var got = new List<int>();
                    set.EndsAt(text, at, got);
                    if (want.Count > 0) hit++;
                    if (!want.SequenceEqual(got)) { differ++; first = first ?? $"entries {{{string.Join(",", held)}}} on \"{text}\" at {at}: wanted [{string.Join(",", want)}], got [{string.Join(",", got)}]"; }

                    // several glued: every end a decomposition reaches
                    var reach = new SortedSet<int>();
                    void Walk(int from)
                    {
                        for (int end = from + 1; end <= text.Length; end++)
                            if (held.Contains(text.Substring(from, end - from)) && reach.Add(end)) Walk(end);
                    }
                    Walk(at);
                    var gotMany = new List<int>();
                    set.RepeatedEndsAt(text, at, gotMany);
                    if (!reach.SequenceEqual(gotMany)) { differ++; first = first ?? $"repeated: entries {{{string.Join(",", held)}}} on \"{text}\" at {at}: wanted [{string.Join(",", reach)}], got [{string.Join(",", gotMany)}]"; }
                }
                foreach (string e in held) if (!set.Contains(e)) { differ++; first = first ?? "Contains missed " + e; }
            }
            check(differ == 0 && hit > 1500,
                $"the entries at a place are the ones a plain scan finds, shortest first, one or several glued ({trials} random lists and texts, {hit} places with an entry)" + (differ == 0 ? "" : "; the first difference: " + first),
                "a closed hole takes its ends from here: one wrong end, a template answers a text it should not (or not a text it should)");
        }

        // ── the pattern ─────────────────────────────────────────────────────────────────────

        private enum Hole { Closed, Repeated, Free }

        /// <summary>
        /// The first match of `^lit hole lit hole … lit$`, by plain recursion: a closed hole tries each entry that stands there, shortest
        /// first (several glued for a repeated one, every end shortest first); a free hole one character more at a time on one line.
        /// </summary>
        private static int[] Reference(string text, string[] literals, Hole[] holes, List<string>[] lists, bool[] ok)
        {
            var starts = new int[holes.Length]; var ends = new int[holes.Length];
            bool Go(int literal, int pos)
            {
                if (pos + literals[literal].Length > text.Length || string.CompareOrdinal(text, pos, literals[literal], 0, literals[literal].Length) != 0) return false;
                int p = pos + literals[literal].Length;
                if (literal == holes.Length) return p == text.Length || (p == text.Length - 1 && text[p] == '\n');
                starts[literal] = p;
                var candidates = new SortedSet<int>();
                if (holes[literal] == Hole.Free)
                    for (int c = p + 1; c <= text.Length && text[c - 1] != '\n'; c++) candidates.Add(c);
                else
                {
                    if (!ok[p]) return false;
                    bool repeated = holes[literal] == Hole.Repeated;
                    var frontier = new Stack<int>(); frontier.Push(p);
                    var seen = new HashSet<int> { p };
                    while (frontier.Count > 0)
                    {
                        int from = frontier.Pop();
                        foreach (string entry in lists[literal])
                            if (from + entry.Length <= text.Length && string.CompareOrdinal(text, from, entry, 0, entry.Length) == 0)
                            {
                                int end = from + entry.Length;
                                if (!ok[end]) continue;
                                candidates.Add(end);
                                if (repeated && seen.Add(end)) frontier.Push(end);
                            }
                        if (!repeated) break;
                    }
                }
                foreach (int end in candidates)
                {
                    ends[literal] = end;
                    if (Go(literal + 1, end)) return true;
                }
                return false;
            }
            if (!Go(0, 0)) return null;
            var result = new int[holes.Length * 2];
            for (int i = 0; i < holes.Length; i++) { result[2 * i] = starts[i]; result[2 * i + 1] = ends[i]; }
            return result;
        }

        private static void AClosedHoleTakesAnEntryNeverFreeText(Action<bool, string, string> check)
        {
            var random = new Random(20261115);
            int trials = 6000, matched = 0, differ = 0, closedHoles = 0, repeatedHoles = 0, refused = 0;
            string first = null;
            string[] lits = { "", " ", "a", " b ", "-", "ab" };
            for (int t = 0; t < trials; t++)
            {
                int holeCount = random.Next(1, 4);
                var holes = new Hole[holeCount];
                var lists = new List<string>[holeCount];
                var sets = new List<ClosedSet>();
                var kinds = new List<TemplatePattern.HoleKind>();
                for (int h = 0; h < holeCount; h++)
                {
                    holes[h] = (Hole)random.Next(3);
                    if (holes[h] == Hole.Free) { kinds.Add(TemplatePattern.HoleKind.Line); sets.Add(null); continue; }
                    lists[h] = new List<string>();
                    int n = random.Next(1, 6);
                    for (int i = 0; i < n; i++) { string e = RandomText(random, 1, 3); if (!lists[h].Contains(e)) lists[h].Add(e); }
                    sets.Add(new ClosedSet(lists[h]));
                    kinds.Add(holes[h] == Hole.Closed ? TemplatePattern.HoleKind.Closed : TemplatePattern.HoleKind.ClosedRepeated);
                    if (holes[h] == Hole.Closed) closedHoles++; else repeatedHoles++;
                }
                var literals = new string[holeCount + 1];
                for (int i = 0; i <= holeCount; i++) literals[i] = lits[random.Next(lits.Length)];
                var items = literals.Select(l => (IList<TemplatePattern.Item>)(l.Length == 0 ? new List<TemplatePattern.Item>() : new List<TemplatePattern.Item> { TemplatePattern.Item.Of(l) })).ToList();
                var pattern = new TemplatePattern(items, kinds, sets);

                // a text made to fit (literals around entries, now and then a stranger) or at random
                string text;
                if (random.Next(3) > 0)
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i <= holeCount; i++)
                    {
                        sb.Append(literals[i]);
                        if (i == holeCount) break;
                        if (holes[i] == Hole.Free) sb.Append(RandomText(random, 1, 3));
                        else { int k = holes[i] == Hole.Repeated ? random.Next(1, 3) : 1; for (int j = 0; j < k; j++) sb.Append(random.Next(8) == 0 ? RandomText(random, 1, 2) : lists[i][random.Next(lists[i].Count)]); }
                    }
                    text = sb.ToString();
                }
                else text = string.Concat(Enumerable.Range(0, random.Next(0, 5)).Select(_ => random.Next(2) == 0 ? lits[random.Next(lits.Length)] : RandomText(random, 1, 3)));

                var ok = new bool[text.Length + 1];
                for (int i = 0; i < ok.Length; i++) ok[i] = random.Next(5) > 0;
                bool useAllow = random.Next(2) == 0;
                if (!useAllow) for (int i = 0; i < ok.Length; i++) ok[i] = true;
                if (useAllow) refused++;

                var want = Reference(text, literals, holes, lists, ok);
                var got = pattern.Find(text, allow: useAllow ? (Func<int, bool>)(at => ok[at]) : null);
                bool same = (want != null) == (got != null);
                if (same && want != null)
                {
                    matched++;
                    for (int i = 0; i < holeCount && same; i++) same = got.Start[i] == want[2 * i] && got.End[i] == want[2 * i + 1];
                }
                if (!same) { differ++; first = first ?? $"literals [{string.Join("|", literals)}] holes [{string.Join(",", holes)}] lists [{string.Join(" / ", lists.Select(l => l == null ? "-" : string.Join(",", l)))}] on \"{text}\" (allow {(useAllow ? string.Concat(ok.Select(x => x ? '1' : '0')) : "all")})"; }
            }
            check(differ == 0 && matched > 800 && closedHoles > 2000 && repeatedHoles > 2000 && refused > 2000,
                $"a pattern with closed holes finds the first match a plain recursion finds ({trials} random templates and texts: {matched} match, {closedHoles} closed holes, {repeatedHoles} repeated, {refused} with a place refused)" + (differ == 0 ? "" : $"; {differ} differ, the first: {first}"),
                "the spans of the holes decide what the answer is filled with: an entry cut where the whole-word rule refuses it is never taken, and the next one is tried");

            // an entry is the only thing a closed hole takes
            var animals = new ClosedSet(new[] { "cat", "dog" });
            var pet = new TemplatePattern(new List<IList<TemplatePattern.Item>>
            {
                new List<TemplatePattern.Item> { TemplatePattern.Item.Of("my ") }, new List<TemplatePattern.Item> { TemplatePattern.Item.Of(" sleeps") },
            }, new List<TemplatePattern.HoleKind> { TemplatePattern.HoleKind.Closed }, new List<ClosedSet> { animals });
            check(pet.Find("my cat sleeps") != null && pet.Find("my dog sleeps") != null && pet.Find("my car sleeps") == null && pet.Find("my  sleeps") == null,
                "a closed hole takes `cat` or `dog` and not `car`, nor nothing", "a hole of free text would take both of the last two");
            var pets = new TemplatePattern(new List<IList<TemplatePattern.Item>>
            {
                new List<TemplatePattern.Item> { TemplatePattern.Item.Of("my ") }, new List<TemplatePattern.Item> { TemplatePattern.Item.Of(" sleep") },
            }, new List<TemplatePattern.HoleKind> { TemplatePattern.HoleKind.ClosedRepeated }, new List<ClosedSet> { animals });
            var two = pets.Find("my catdog sleep");
            check(two != null && two.End[0] - two.Start[0] == 6 && pets.Find("my cat dog sleep") == null,
                "a repeated closed hole takes entries glued (`catdog`), not entries with something between them", "the join is the list's, written at the fill, never read from the text");
        }
    }
}
