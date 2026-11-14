using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "markup" ==================================================================================
        //
        // The same words under other markup. A game rewrites its own tags at launch: `<highlight>broom</highlight>`
        // shown as `<color=#2EA9E6>broom</color>`, the colour built from an asset. The file holds the line with the
        // tags it was captured with; the screen shows it with the tags the game made of them.
        //
        // Found by the text with its tags lifted (Common.Markup.Extract), among the entries holding as many tags;
        // the translation's tags are replaced, one by one, by the tags SHOWN. Nothing is guessed: an entry whose
        // translation holds a tag its key did not (a tag the translator added) has no way to be mapped, and no answer.

        private static readonly string TagMark = ((char)0xE001).ToString();   // a lifted tag, in a skeleton

        /// <summary>The text with each lifted tag (`[!t*N]`, ASCII digits) marked as <see cref="TagMark"/>.</summary>
        internal static string MarkLiftedTags(string lifted)
        {
            if (lifted.IndexOf("[!t*", StringComparison.Ordinal) < 0) return lifted;
            var sb = new StringBuilder(lifted.Length);
            int i = 0;
            while (i < lifted.Length)
            {
                if (lifted[i] == '[' && string.CompareOrdinal(lifted, i, "[!t*", 0, 4) == 0)
                {
                    int j = i + 4, digits = j;
                    while (j < lifted.Length && lifted[j] >= '0' && lifted[j] <= '9') j++;
                    if (j > digits && j < lifted.Length && lifted[j] == ']') { sb.Append(TagMark); i = j + 1; continue; }
                }
                sb.Append(lifted[i++]);
            }
            return sb.ToString();
        }

        // The key with its tags lifted and each of them marked → the keys that hold tags and read so.
        private readonly Dictionary<string, List<string>> _byMarkupless = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        private void ClearMarkup() => _byMarkupless.Clear();

        private void EnterMarkup(string key, string lifted, List<string> tags)
        {
            if (tags == null || tags.Count == 0) return;
            string skeleton = MarkLiftedTags(lifted);
            if (!_byMarkupless.TryGetValue(skeleton, out var keys)) _byMarkupless[skeleton] = keys = new List<string>();
            if (!keys.Contains(key)) keys.Add(key);
        }

        /// <summary>
        /// Rung "markup": the translation of the entry with the same words and as many tags, the shown tags put in
        /// place of its own; null when there is none, or when the translation holds a tag its key did not.
        /// </summary>
        public string ByMarkup(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText) || normalizedText.IndexOf('<') < 0) return null;
            string lifted = Markup.Extract(normalizedText, out var shownTags);
            if (shownTags.Count == 0) return null;

            lock (_gate)
            {
                if (!_byMarkupless.TryGetValue(MarkLiftedTags(lifted), out var keys)) return null;
                foreach (string key in keys)
                {
                    if (!_store.TryGetValue(key, out var entry) || !Usable(entry)) continue;
                    Markup.Extract(key, out var keyTags);
                    if (keyTags.Count != shownTags.Count) continue;

                    string value = Markup.Extract(entry.ShownOrValue, out var valueTags);
                    var used = new bool[keyTags.Count];
                    var mapped = new List<string>();
                    foreach (string valueTag in valueTags)
                    {
                        int at = -1;
                        for (int i = 0; i < keyTags.Count && at < 0; i++)
                            if (!used[i] && keyTags[i] == valueTag) at = i;
                        if (at < 0) { mapped = null; break; }
                        used[at] = true;
                        mapped.Add(shownTags[at]);
                    }
                    if (mapped != null) return Markup.Restore(value, mapped);
                }
                return null;
            }
        }

        // === The game's invisible characters beside its tags ================================================

        private static readonly Regex MarkupTag = new Regex(@"<[^>]+>", RegexOptions.Compiled | RegexOptions.CultureInvariant);   // Markup's own tag pattern: the same tags, in the same order

        /// <summary>
        /// Invisible control characters touching a tag — neither a line break nor a tab, Unicode category Cc — taken out
        /// of the text and held with that tag (before it, after it), in the tags' order: they belong to the game's markup,
        /// not to the words. A game writes its own `&lt;T&gt;tool shed&lt;/T&gt;` as `&lt;color=#18c6ff&gt;tool shed\u001C&lt;/color&gt;`:
        /// with the character in the words, the line matched no entry and was assembled from single words instead.
        /// Given back with the shown tags (<see cref="WithControls"/>), so the game finds its character where it put it.
        ///
        /// ⚠ Taken out before EVERY rung that reads the words, not only this one (TextGate).
        /// </summary>
        public static string WithoutControls(string text, out List<(string Tag, int Occurrence, string Before, string After)> held)
        {
            held = new List<(string, int, string, string)>();
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text;
            bool Hidden(char c) => c != '\n' && c != '\r' && c != '\t' && UnicodeInfo.CategoryOf(c) == UnicodeCategory.Control;
            var built = new StringBuilder(text.Length);
            int at = 0;
            var tags = MarkupTag.Matches(text);
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);   // occurrences of each tag so far
            for (int t = 0; t < tags.Count; t++)
            {
                var m = tags[t];
                seen.TryGetValue(m.Value, out int occurrence);
                seen[m.Value] = occurrence + 1;
                int start = m.Index;
                while (start > at && Hidden(text[start - 1])) start--;
                built.Append(text, at, start - at);
                string before = text.Substring(start, m.Index - start);
                int end = m.Index + m.Length, stop = t + 1 < tags.Count ? tags[t + 1].Index : text.Length;
                int after = end;
                while (after < stop && Hidden(text[after])) after++;
                built.Append(m.Value);
                string afterText = text.Substring(end, after - end);
                if (before.Length > 0 || afterText.Length > 0) held.Add((m.Value, occurrence, before, afterText));
                at = after;
            }
            if (held.Count == 0) return text;
            built.Append(text, at, text.Length - at);
            return built.ToString();
        }

        /// <summary>
        /// The characters <see cref="WithoutControls"/> took out, put back around the same tags of an answer — those held
        /// on the k-th occurrence of a tag in the shown text on the k-th occurrence of that tag in <paramref name="answer"/>
        /// (every rung gives back the SHOWN tags, possibly moved by the translation). Null when that occurrence is not
        /// in the answer: the game's character would be lost, so the rung has no answer rather than a line missing what
        /// the game put there.
        /// </summary>
        public static string WithControls(string answer, List<(string Tag, int Occurrence, string Before, string After)> held)
        {
            if (answer == null || held == null || held.Count == 0) return answer;
            var tags = MarkupTag.Matches(answer);
            var put = new (string Before, string After)[tags.Count];
            foreach (var h in held)
            {
                int at = -1;
                for (int i = 0, k = 0; i < tags.Count && at < 0; i++)
                    if (tags[i].Value == h.Tag && k++ == h.Occurrence) at = i;
                if (at < 0) return null;
                put[at] = (h.Before, h.After);
            }
            var built = new StringBuilder(answer.Length + held.Count * 2);
            int from = 0;
            for (int i = 0; i < tags.Count; i++)
            {
                built.Append(answer, from, tags[i].Index - from);
                built.Append(put[i].Before).Append(tags[i].Value).Append(put[i].After);
                from = tags[i].Index + tags[i].Length;
            }
            built.Append(answer, from, answer.Length - from);
            return built.ToString();
        }
    }
}
