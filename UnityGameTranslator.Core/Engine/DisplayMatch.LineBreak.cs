using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "line break" =============================================================================
        //
        // The same line, its breaks written the other way. Rich text has a tag that IS a line break (<br>),
        // and a game may store one form and show the other: a notice stored with the tag reaches its component
        // with the break itself, and stayed untranslated. The key equal to the shown text once every break is
        // written as a line break answers; its translation gets each of ITS breaks written as the shown text
        // writes the break of the same rank. Not as many breaks in the translation as in the shown text: no answer.

        // The key with its break tags written as line breaks → the keys that hold the tag.
        private readonly Dictionary<string, List<string>> _byBreak = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        private static readonly Regex BreakTag = new Regex(@"<br\s*/?>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex AnyBreak = new Regex(@"<br\s*/?>|\n", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private void ClearLineBreak() => _byBreak.Clear();

        private void EnterLineBreak(string key)
        {
            if (key.IndexOf('<') < 0 || !BreakTag.IsMatch(key)) return;
            string broken = BreakTag.Replace(key, "\n");
            if (!_byBreak.TryGetValue(broken, out var keys)) _byBreak[broken] = keys = new List<string>();
            if (!keys.Contains(key)) keys.Add(key);
        }

        /// <summary>
        /// Rung "line break": the translation of the key equal to the text but for how its line breaks are
        /// written, with the breaks as shown; null when there is none.
        /// </summary>
        public string ByLineBreak(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText)) return null;
            var shown = AnyBreak.Matches(normalizedText);
            if (shown.Count == 0) return null;

            string broken = BreakTag.Replace(normalizedText, "\n");
            lock (_gate)
            {
                string key = null;
                TranslationEntry entry = null;
                // The shown text holds the tag and the file the line break…
                if (broken != normalizedText && Translated(broken, out entry)) key = broken;
                // …or the file holds the tag.
                if (key == null && _byBreak.TryGetValue(broken, out var keys))
                    foreach (string k in keys)
                        if (k != normalizedText && Translated(k, out entry)) { key = k; break; }
                if (key == null) return null;

                string value = entry.ShownOrValue;
                if (AnyBreak.Matches(value).Count != shown.Count) return null;
                int rank = 0;
                return AnyBreak.Replace(value, _ => shown[rank++].Value);
            }
        }
    }
}
