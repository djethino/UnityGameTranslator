using System;
using System.Collections.Generic;
using System.Text;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>A stretch of the clear text that comes from a term, and the colour it is shown in (<c>#RRGGBB</c>).</summary>
    internal struct PreviewPassage
    {
        public int Start;
        public int Length;
        public string Color;
    }

    /// <summary>
    /// The clear text of a sentence (its links replaced by the words they read: <see cref="LinkEditing"/>) written for a label that
    /// interprets rich text, the passages of its terms in colour.
    ///
    /// 🔴 **The game's own markup is REMOVED here, not shown and not interpreted.** A file's text is shown by the mod with rich text
    /// off, so that the game's markup stays characters; colouring a term needs rich text on, and then every `&lt;color&gt;` and `&lt;b&gt;` the game wrote would
    /// be drawn as the game draws it — a coloured name in the middle of a sentence would fight the colour of the term. The preview
    /// is what the sentence SAYS, the field under it holds the characters. (Escaping the `&lt;` instead depends on the font having the
    /// character used for it: to be proven in a game, never assumed.) What is a tag is the socle's rule (<see cref="Markup.TagEnd"/>): a
    /// sign that closes nothing (`Light&lt;12`) stays a character.
    ///
    /// Positions are UTF-16 units of the clear text, the units the socle's passages are given in. Pure by contract (linked by Core.Checks).
    /// </summary>
    internal static class PassagePreview
    {
        /// <exception cref="ArgumentException">A passage out of the text, empty, overlapping another, or with a colour that is not <c>#RRGGBB</c>: the passages come from the socle's rules, so any of these is a bug of the caller — said loudly, never repaired.</exception>
        public static string Render(string clear, IReadOnlyList<PreviewPassage> passages)
        {
            if (string.IsNullOrEmpty(clear)) return "";
            int n = clear.Length;

            // the game's tags: which characters are not shown
            var removed = new bool[n];
            for (int i = 0; i < n; i++)
            {
                int end = clear[i] == '<' ? Markup.TagEnd(clear, i) : -1;
                if (end < 0) continue;
                for (int k = i; k <= end; k++) removed[k] = true;
                i = end;
            }

            // the passages, checked, in the order of the text
            var sorted = new List<PreviewPassage>(passages ?? (IReadOnlyList<PreviewPassage>)new PreviewPassage[0]);
            sorted.Sort((a, b) => a.Start.CompareTo(b.Start));
            for (int p = 0; p < sorted.Count; p++)
            {
                var passage = sorted[p];
                if (passage.Start < 0 || passage.Length <= 0 || passage.Start + passage.Length > n)
                    throw new ArgumentException($"The passage [{passage.Start}, +{passage.Length}) is not inside the text of {n} characters.", nameof(passages));
                if (p > 0 && passage.Start < sorted[p - 1].Start + sorted[p - 1].Length)
                    throw new ArgumentException($"The passages at {sorted[p - 1].Start} and {passage.Start} overlap.", nameof(passages));
                if (!IsColour(passage.Color))
                    throw new ArgumentException($"The colour \"{passage.Color}\" of the passage at {passage.Start} is not #RRGGBB.", nameof(passages));
            }

            // a passage opens before the first character of it that is shown, and closes after the last: one wholly inside tags shows nothing
            var opens = new Dictionary<int, string>();
            var closes = new HashSet<int>();
            foreach (var passage in sorted)
            {
                int first = passage.Start, last = passage.Start + passage.Length - 1;
                while (first <= last && removed[first]) first++;
                while (last >= first && removed[last]) last--;
                if (first > last) continue;
                opens[first] = passage.Color;
                closes.Add(last);
            }

            var built = new StringBuilder(n + 16 * sorted.Count);
            for (int i = 0; i < n; i++)
            {
                if (removed[i]) continue;
                if (opens.TryGetValue(i, out var colour)) built.Append("<color=").Append(colour).Append('>');
                built.Append(clear[i]);
                if (closes.Contains(i)) built.Append("</color>");
            }
            return built.ToString();
        }

        private static bool IsColour(string colour)
        {
            if (colour == null || colour.Length != 7 || colour[0] != '#') return false;
            for (int i = 1; i < 7; i++)
            {
                char c = colour[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }
    }
}
