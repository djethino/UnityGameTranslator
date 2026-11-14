using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "expansion": a line the GAME expanded from a key of the file ===
        //
        // A game may store its line with tokens of its own and resolve them on the component, reading the text back each time
        // (TextRelations.SameAfterExpansion): `*Word* ({0}): Add {1} Strength.` becomes `<color=#FF78C1>Word</color><sprite=…>
        // (<color=#F4FF58>3</color>): Add …`. The keyword is dressed from the game's data, a colour and an icon per keyword:
        // nothing the file can hold. The finished line is the one the player reads and the only one the router lets through
        // (TextRouter.Templates); its key is the stored line. Matched by the words the expansion keeps (ExpansionSkeleton),
        // checked by rebuilding the shown line from the key — each `*word*` the word dressed, each slot its value dressed, the
        // rest exactly as the key has it (ExpansionPattern) — and answered by dressing the key's TRANSLATION the same way: each
        // of its `*word*` takes the dressing of the keyword it translates, each slot the dressing and value of its own. Without
        // this rung the finished line was composed of known words, word by word. A token may hold a tag of its own —
        // `*<sprite=…>*`, an icon dressed in the colour of the name before it — and is dressed the same way.

        // The keys still holding tokens of the game's, by the words an expansion keeps.
        private readonly Dictionary<string, List<string>> _byExpansion = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        // The key read as a pattern of the line shown (a few literals and tokens), kept per key tried.
        private readonly Dictionary<string, ExpansionPattern> _expansionPattern = new Dictionary<string, ExpansionPattern>(StringComparer.Ordinal);
        private readonly ShapedMemo<string> _expansionMemo = new ShapedMemo<string>();

        private void ClearExpansion() { _byExpansion.Clear(); _expansionPattern.Clear(); _expansionMemo.Clear(); }

        private void ForgetExpansion() => _expansionMemo.Clear();

        private void ForgetExpansionOf(string normalizedText) => _expansionMemo.Remove(normalizedText);

        private int ExpansionKept => _expansionMemo.Count;

        private void EnterExpansion(string key)
        {
            if (!TextRelations.HasUnresolvedTokens(key)) return;
            string words = TextRelations.ExpansionSkeleton(key);
            if (words.Length == 0) return;
            if (!_byExpansion.TryGetValue(words, out var keys)) _byExpansion[words] = keys = new List<string>();
            if (!keys.Contains(key)) keys.Add(key);
        }

        /// <summary>
        /// Rung "expansion": the translation of the key this finished line was expanded from, dressed as the line is; null
        /// when the line still holds a hole of the game (a state on the way, never written back), or when no key rebuilds it
        /// exactly. A keyword still between its asterisks is matched as it stands, and kept so.
        /// </summary>
        public string ByExpansion(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText)) return null;
            lock (_gate)
            {
                // a hole still standing is a state on the way; a word still between its asterisks may be one the game never
                // resolves — whether this text is answered there is the router's question (TextRouter.LeftToTheGame)
                if (_byExpansion.Count == 0 || TextRelations.HolesLeft(normalizedText) > 0) return null;
                if (_expansionMemo.TryGet(normalizedText, out var known)) return known;
                string answer = null;
                // the words looked up without a `%` or a sign left outside a value's dress: the key's slot holds it
                // (`[!v*1]` for `100%`, `[!v*0]` for `-1`)
                string unsigned = WithoutSignAndPercentOutside(normalizedText);
                if (_byExpansion.TryGetValue(TextRelations.ExpansionSkeleton(unsigned), out var keys))
                {
                    var ordered = new List<string>(keys);
                    ordered.Sort(StringComparer.Ordinal);
                    foreach (var key in ordered)
                        if (Answering(key, out var entry) && (answer = Expanded(key, entry.ShownOrValue, normalizedText)) != null) break;
                }
                _expansionMemo.Set(normalizedText, answer);
                return answer;
            }
        }

        /// <summary>
        /// The text with the `%` the number pass took with a number when it stands outside the value's dress
        /// (`[!v*1]</color>%`), and the sign it took when it stands before the dress (`-<color>[!v*0]`), taken out: the key's
        /// slot holds them. A sign counts only where no letter or number is before it (`a-1` is a hyphen).
        /// </summary>
        private static string WithoutSignAndPercentOutside(string text)
        {
            if (text.IndexOf('%') < 0 && text.IndexOf('-') < 0) return text;
            // `(\[!v\*\d+\](?:<[^<>]*>)+)%` → the group
            var sb = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] == '[' && ExpansionPattern.SlotAt(text, i, out int slotEnd, out _))
                {
                    int tagsEnd = TagsEnd(text, slotEnd);
                    if (tagsEnd > slotEnd && tagsEnd < text.Length && text[tagsEnd] == '%')
                    {
                        sb.Append(text, i, tagsEnd - i);
                        i = tagsEnd + 1;
                        continue;
                    }
                }
                sb.Append(text[i++]);
            }
            string noPercent = sb.ToString();
            // `(?<![\p{L}\p{N}])-((?:<[^<>]*>)+\[!v\*\d+\])` → the group
            sb.Clear();
            i = 0;
            while (i < noPercent.Length)
            {
                if (noPercent[i] == '-' && (i == 0 || !LetterOrNumber(noPercent, i - 1)))
                {
                    int tagsEnd = TagsEnd(noPercent, i + 1);
                    if (tagsEnd > i + 1 && ExpansionPattern.SlotAt(noPercent, tagsEnd, out _, out _)) { i++; continue; }
                }
                sb.Append(noPercent[i++]);
            }
            return sb.ToString();
        }

        /// <summary>The end of the run of tags (`&lt;`, no `&lt;` or `&gt;`, `&gt;`) that begins at <paramref name="at"/>; <paramref name="at"/> when none.</summary>
        private static int TagsEnd(string text, int at)
        {
            int p = at;
            while (p < text.Length && text[p] == '<')
            {
                int close = p + 1;
                while (close < text.Length && text[close] != '<' && text[close] != '>') close++;
                if (close >= text.Length || text[close] != '>') break;
                p = close + 1;
            }
            return p;
        }

        private static bool LetterOrNumber(string text, int i)
        {
            var c = UnicodeInfo.CategoryOf(text, i);
            return c <= UnicodeCategory.OtherLetter || c == UnicodeCategory.DecimalDigitNumber || c == UnicodeCategory.LetterNumber || c == UnicodeCategory.OtherNumber;
        }

        /// <summary>The key's translation dressed as <paramref name="shown"/> dresses the key; null when the key does not rebuild it.</summary>
        private string Expanded(string key, string translation, string shown)
        {
            if (string.IsNullOrEmpty(translation)) return null;
            if (!_expansionPattern.TryGetValue(key, out var pattern)) _expansionPattern[key] = pattern = new ExpansionPattern(KeyChars.Trim(key));
            var found = pattern.Find(shown);
            if (found == null) return null;
            // what each token became on screen, in the key's order
            var words = new List<string>();
            var wordDress = new List<(string Before, string After)>();
            var slotShown = new Dictionary<int, string>();
            for (int i = 0; i < pattern.Tokens.Count; i++)
            {
                var token = pattern.Tokens[i];
                if (token.Kind == ExpansionPattern.PartKind.Keyword)
                {
                    words.Add(token.Word);
                    wordDress.Add((found.Before[i] + found.Star[i], found.Star[i] + found.After[i]));
                }
                else
                {
                    string value = found.Value[i];
                    if (slotShown.TryGetValue(token.Slot, out var same) && same != value) return null;
                    slotShown[token.Slot] = value;
                }
            }
            // the translation's own tokens: as many keywords as the key, every slot one of the key's
            string tr = KeyChars.Trim(translation);
            var trParts = ExpansionPattern.Parts(tr);
            var trWords = new List<string>();
            foreach (var part in trParts) if (part.Kind == ExpansionPattern.PartKind.Keyword) trWords.Add(part.Word);
            if (trWords.Count != words.Count) return null;
            var dressOf = WordsMatched(words, trWords);
            var sb = new StringBuilder(found.Lead);
            int at = 0, w = 0;
            foreach (var part in trParts)
            {
                sb.Append(tr, at, part.Start - at);
                if (part.Kind == ExpansionPattern.PartKind.Keyword)
                {
                    var dress = wordDress[dressOf[w++]];
                    sb.Append(dress.Before).Append(part.Word).Append(dress.After);
                }
                else
                {
                    if (!slotShown.TryGetValue(part.Slot, out var value)) return null;
                    sb.Append(value);
                }
                at = part.Start + part.Length;
            }
            sb.Append(tr, at, tr.Length - at).Append(found.Trail);
            return sb.ToString();
        }

        /// <summary>
        /// Which keyword of the key each keyword of the translation translates: by the file's own translation of the keyword
        /// (`*Word*` « Mot ») when every one is told so, else in order — a sentence may put two keywords the other way round,
        /// and each keeps its own colour and icon.
        /// </summary>
        private List<int> WordsMatched(List<string> keyWords, List<string> translatedWords)
        {
            var byFile = new List<int>();
            var used = new bool[keyWords.Count];
            foreach (string t in translatedWords)
            {
                int found = -1;
                for (int i = 0; i < keyWords.Count && found < 0; i++)
                    if (!used[i] && (WordTranslation(keyWords[i]) ?? keyWords[i]) == t) found = i;
                if (found < 0) { byFile = null; break; }
                used[found] = true;
                byFile.Add(found);
            }
            if (byFile != null) return byFile;
            var inOrder = new List<int>(keyWords.Count);
            for (int i = 0; i < keyWords.Count; i++) inOrder.Add(i);
            return inOrder;
        }

        private string WordTranslation(string word)
        {
            foreach (string k in new[] { "*" + word + "*", word })
                if (Answering(k, out var e)) return KeyChars.Trim(e.ShownOrValue).Trim('*');
            return null;
        }
    }
}
