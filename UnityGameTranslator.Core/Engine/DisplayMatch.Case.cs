using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "case" ===================================================================================
        //
        // A game shows a line of its file in another case than the file writes it: room names stored in
        // capitals and shown as words, a title shown in capitals. Case is the game's LAYOUT, like the edges the
        // trimmed rung takes off. The key equal to the shown text letter for letter, case aside, answers; its
        // translation is put in the case shown — capitals for capitals, small letters for small letters, and a
        // text that is neither, from a key in capitals, gets the convention of most languages: its first letter a
        // capital (user's choice, 2026-11-01: « Première lettre » over every word or none).
        //
        // Tags and slots are never re-cased: they are the game's code. A script with no case has no such
        // variant, so nothing is indexed for it. Case is Unicode's, the unconditional mappings of the version
        // the whole mod is generated from (UnicodeInfo.ToUpper / ToLower), never a language's rule nor the
        // runtime's: the same answer in every game, for every language.

        // The key in capitals → the keys that read so. Only a key with a letter that has case is entered. Nearly every
        // capitals form has ONE key: it is held as a bare string, and only the ones that collide have a list.
        private readonly Dictionary<string, string> _byCase = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _byCaseMore = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        // Tags (<b>, <color=…>) and slots ([!v*0]…): kept as written.
        private static readonly Regex NotCased = new Regex(@"<[^<>]*>|\[![^\]]*\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private void ClearCase() { _byCase.Clear(); _byCaseMore.Clear(); }

        private void EnterCase(string key)
        {
            if (!HasCase(key)) return;
            string capitals = Recase(key, UnicodeInfo.ToUpper);
            if (capitals == key) capitals = key;   // already in capitals: one string, not two
            if (!_byCase.TryGetValue(capitals, out var first)) { _byCase[capitals] = key; return; }
            if (first == key) return;
            if (!_byCaseMore.TryGetValue(capitals, out var more)) _byCaseMore[capitals] = more = new List<string>();
            if (!more.Contains(key)) more.Add(key);
        }

        /// <summary>The keys that read as these capitals, the first to arrive first.</summary>
        private List<string> KeysInCapitals(string capitals)
        {
            if (!_byCase.TryGetValue(capitals, out var first)) return null;
            var keys = new List<string> { first };
            if (_byCaseMore.TryGetValue(capitals, out var more)) keys.AddRange(more);
            return keys;
        }

        /// <summary>The text outside its tags and slots; the text itself, with no copy, when it has none.</summary>
        private static string Uncased(string s)
            => s.IndexOf('<') < 0 && s.IndexOf("[!", StringComparison.Ordinal) < 0 ? s : NotCased.Replace(s, "");

        private static bool IsCased(UnicodeCategory c)
            => c == UnicodeCategory.UppercaseLetter || c == UnicodeCategory.LowercaseLetter || c == UnicodeCategory.TitlecaseLetter;

        private static bool Has(string s, Func<UnicodeCategory, bool> kind)
        {
            string text = Uncased(s);
            for (int i = 0; i < text.Length; i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1)
                if (kind(UnicodeInfo.CategoryOf(text, i))) return true;
            return false;
        }

        private static bool HasCase(string s) => Has(s, IsCased);
        private static bool AllCapitals(string s) => HasCase(s) && !Has(s, c => c == UnicodeCategory.LowercaseLetter);
        private static bool AllSmall(string s) => HasCase(s) && !Has(s, c => c == UnicodeCategory.UppercaseLetter || c == UnicodeCategory.TitlecaseLetter);

        /// <summary>The text's runs outside its tags and slots, changed.</summary>
        private static string Recase(string s, Func<string, string> change)
        {
            if (s.IndexOf('<') < 0 && s.IndexOf("[!", StringComparison.Ordinal) < 0) return change(s);
            var built = new StringBuilder(s.Length);
            int at = 0;
            foreach (Match m in NotCased.Matches(s))
            {
                built.Append(change(s.Substring(at, m.Index - at))).Append(m.Value);
                at = m.Index + m.Length;
            }
            return built.Append(change(s.Substring(at))).ToString();
        }

        /// <summary>
        /// Rung "case": the translation of the key equal to the text but for its case, in the case shown;
        /// null when there is none.
        /// </summary>
        public string ByCase(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText) || !HasCase(normalizedText)) return null;

            lock (_gate)
            {
                var keys = KeysInCapitals(Recase(normalizedText, UnicodeInfo.ToUpper));
                if (keys == null) return null;

                bool capitals = AllCapitals(normalizedText);
                bool small = AllSmall(normalizedText);
                // A key written like the shown text first — in capitals where the text is, otherwise not.
                string key = null;
                TranslationEntry entry = null;
                foreach (string k in keys)
                    if (k != normalizedText && AllCapitals(k) == capitals && Translated(k, out entry)) { key = k; break; }
                if (key == null)
                    foreach (string k in keys)
                        if (k != normalizedText && Translated(k, out entry)) { key = k; break; }
                if (key == null) return null;

                string value = entry.ShownOrValue;
                if (capitals) return Recase(value, UnicodeInfo.ToUpper);
                if (small) return Recase(value, UnicodeInfo.ToLower);
                if (!AllCapitals(key)) return value;

                // From capitals to a text of mixed case: small letters, the first letter a capital when the shown
                // text's first cased letter is one.
                string lower = Recase(value, UnicodeInfo.ToLower);
                if (FirstCased(normalizedText) == UnicodeCategory.LowercaseLetter) return lower;
                bool done = false;
                return Recase(lower, run =>
                {
                    if (done) return run;
                    for (int i = 0; i < run.Length; i += char.IsHighSurrogate(run[i]) && i + 1 < run.Length ? 2 : 1)
                        if (IsCased(UnicodeInfo.CategoryOf(run, i)))
                        {
                            done = true;
                            return run.Substring(0, i) + Common.Casing.UpperFirst(run.Substring(i));
                        }
                    return run;
                });
            }
        }

        private static UnicodeCategory FirstCased(string s)
        {
            string text = Uncased(s);
            for (int i = 0; i < text.Length; i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1)
            {
                var category = UnicodeInfo.CategoryOf(text, i);
                if (IsCased(category)) return category;
            }
            return UnicodeCategory.OtherNotAssigned;
        }
    }
}
