using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The entries of one list the game holds (<c>_lists.lists[name].values</c>), asked for what stands at a place of a text: where
    /// each of them ends there, shortest first. What a closed slot (<c>[!L*name]</c>) of a template is matched against — never
    /// free text.
    ///
    /// Kept as the entries sorted, asked by narrowing the range one character at a time (a binary search for the text's character
    /// at that depth): no allocation per question, nothing per entry beyond the entry itself — a game's lists hold some 15 000
    /// entries, a node per character would hold ten times that. An entry that arrives later is put in its place.
    ///
    /// Pure by contract (linked by Core.Checks). Not thread-safe: its owner holds its own lock.
    /// </summary>
    internal sealed class ClosedSet
    {
        private readonly List<string> _sorted = new List<string>();
        private int _longest;
        private int _shortest = int.MaxValue;
        private readonly HashSet<char> _first = new HashSet<char>();
        private readonly HashSet<char> _last = new HashSet<char>();

        public int Count => _sorted.Count;
        /// <summary>The length of the longest entry: what a closed slot can hold at most (once, not repeated).</summary>
        public int Longest => _longest;
        /// <summary>The length of the shortest entry (int.MaxValue when there is none); like <see cref="Longest"/>, not raised when an entry goes.</summary>
        public int Shortest => _shortest;
        /// <summary>Whether an entry begins (ends) with this character: what a text must show at its edges to be a run of entries (a superset when entries went).</summary>
        public bool BeginsWith(char c) => _first.Contains(c);
        public bool EndsWith(char c) => _last.Contains(c);

        public ClosedSet() { }

        public ClosedSet(IEnumerable<string> entries)
        {
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (string entry in entries)
                if (!string.IsNullOrEmpty(entry) && distinct.Add(entry)) { _sorted.Add(entry); Measure(entry); }
            _sorted.Sort(StringComparer.Ordinal);
        }

        /// <summary>Whether this entry is held.</summary>
        public bool Contains(string entry) => !string.IsNullOrEmpty(entry) && _sorted.BinarySearch(entry, StringComparer.Ordinal) >= 0;

        /// <summary>Puts an entry in; false when it was already there or is empty.</summary>
        public bool Add(string entry)
        {
            if (string.IsNullOrEmpty(entry)) return false;
            int at = _sorted.BinarySearch(entry, StringComparer.Ordinal);
            if (at >= 0) return false;
            _sorted.Insert(~at, entry);
            Measure(entry);
            return true;
        }

        private void Measure(string entry)
        {
            if (entry.Length > _longest) _longest = entry.Length;
            if (entry.Length < _shortest) _shortest = entry.Length;
            _first.Add(entry[0]); _last.Add(entry[entry.Length - 1]);
        }

        /// <summary>Takes an entry out; false when it was not there. The longest length is not lowered (a bound too wide asks a little more, never less).</summary>
        public bool Remove(string entry)
        {
            if (string.IsNullOrEmpty(entry)) return false;
            int at = _sorted.BinarySearch(entry, StringComparer.Ordinal);
            if (at < 0) return false;
            _sorted.RemoveAt(at);
            return true;
        }

        /// <summary>
        /// Where each entry that stands at <paramref name="at"/> of the text ends (the index after its last character), shortest
        /// first, added to <paramref name="ends"/>. The text is never copied.
        /// </summary>
        public void EndsAt(string text, int at, List<int> ends)
        {
            int lo = 0, hi = _sorted.Count;
            for (int depth = 0; at + depth < text.Length && lo < hi; depth++)
            {
                // the entry that is exactly the prefix already read sorts first: it ended one character ago
                while (lo < hi && _sorted[lo].Length == depth) lo++;
                if (lo >= hi) return;
                char c = text[at + depth];
                int from = lo, to = hi;
                // first entry whose character at this depth is not below c
                while (from < to) { int mid = (from + to) >> 1; if (_sorted[mid][depth] < c) from = mid + 1; else to = mid; }
                int start = from;
                to = hi;
                // first entry whose character at this depth is above c
                while (from < to) { int mid = (from + to) >> 1; if (_sorted[mid][depth] <= c) from = mid + 1; else to = mid; }
                lo = start; hi = from;
                if (lo < hi && _sorted[lo].Length == depth + 1) ends.Add(at + depth + 1);
            }
        }

        /// <summary>
        /// The entries that make up <c>text[start..end]</c>, glued — the first way found, shortest entries first, each beginning and ending
        /// where <paramref name="allow"/> says a text may be cut; null when no way exists. (The way <see cref="RepeatedEndsAt"/> reached the end by.)
        /// </summary>
        public List<string> Decompose(string text, int start, int end, Func<int, bool> allow = null)
        {
            var failed = new HashSet<int>();
            var ends = new List<int>();
            var made = new List<string>();
            bool Go(int at)
            {
                if (at == end) return true;
                if (failed.Contains(at)) return false;
                var here = new List<int>();
                EndsAt(text, at, here);
                foreach (int to in here)
                {
                    if (to > end) break;
                    if (allow != null && !allow(to)) continue;
                    made.Add(text.Substring(at, to - at));
                    if (Go(to)) return true;
                    made.RemoveAt(made.Count - 1);
                }
                failed.Add(at);
                return false;
            }
            return (allow == null || allow(start)) && Go(start) ? made : null;
        }

        /// <summary>
        /// Where one entry or several of them glued, one after the other, can end from <paramref name="at"/> (the slot of a list
        /// ending with `*`), shortest first — the same order a hole of free text takes its ends in. Each entry of them must begin and
        /// end where <paramref name="allow"/> says a text may be cut (the whole-word rule is the entries': an entry is one whole word,
        /// the ones between two of them too).
        /// </summary>
        public void RepeatedEndsAt(string text, int at, List<int> ends, Func<int, bool> allow = null)
        {
            var reached = new SortedSet<int> { at };
            var seen = new HashSet<int> { at };
            var step = new List<int>();
            while (reached.Count > 0)
            {
                int from = reached.Min;
                reached.Remove(from);
                step.Clear();
                EndsAt(text, from, step);
                foreach (int end in step) if ((allow == null || allow(end)) && seen.Add(end)) { reached.Add(end); ends.Add(end); }
            }
            ends.Sort();
        }
    }
}
