using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "redress" ================================================================================
        //
        // A game REDRESSES a line it shows: tags added, moved or exchanged for others around the same words. The file holds
        // the line as it was captured; the screen shows `Gain an [<color=#FF9D73>Orange</color>] Energy Resource.` where the
        // file has `Gain an [Orange] Energy Resource.` The words are the same — the text without its tags — and the shown
        // tags have a CERTAIN place in the translation only where the key's own runs of tags, or the edges of the line, or a
        // bracket pair, say so. Nothing is guessed: no certain place for one of them, no answer.
        //
        // Not the markup rung's question (that one maps the key's tags one to one onto as many tags shown): here the number
        // of tags differs, and the game added some. Not asked of a line dressed only AROUND its words: a reveal's transparent
        // tag, a colour around the whole belong to the rungs and the reveal that read wrapping.

        // The keys that HOLD tags, by their text without them. A key holding none is its own plain text: the store says so,
        // without a second table of every key of the file.
        private readonly Dictionary<string, List<string>> _redressByPlain = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        // === Rung "redress with holes" ===
        //
        // `[Sell] <b>Lose [[!v*0]].</b> <g>Gain [!v*1] Star Coins.</g>` is shown `<color=#CCEAFF>[<b>Sell</b>]</color>
        // <color=#FF8080>Lose <color=#C9C9C9>Main Ingredients and Leftover Pieces</color>.</color> <color=#80FF80>Gain 10 Star
        // Coins.</color>`: its own tags exchanged for others and some added (redress), a slot filled with a name in a colour,
        // the brackets around it taken by the game (`[{0}]`, its mark for what it colours). Matched on the text without tags,
        // each slot holding a slot of the line or a line the store knows, a slot between brackets matched with both or
        // without both; answered as redress answers — each shown run of tags where it has a certain place, a slot's edges
        // being such places — each slot given its value, and the brackets the game took taken from the translation too.
        //
        // The keys with number slots, by the text without tags before their first slot — or after their last, when nothing
        // is before it — so a text asks only the keys that begin (or end) as it does.
        private readonly Dictionary<int, Dictionary<string, List<string>>> _holedByPrefix = new Dictionary<int, Dictionary<string, List<string>>>();
        private readonly Dictionary<int, Dictionary<string, List<string>>> _holedBySuffix = new Dictionary<int, Dictionary<string, List<string>>>();
        private int[] _holedPrefixLengths = new int[0], _holedSuffixLengths = new int[0];
        private bool _holedLengthsStale;
        private readonly Dictionary<string, RedressPattern> _holedPattern = new Dictionary<string, RedressPattern>(StringComparer.Ordinal);

        // What each rung answered for a text, kept by shape (ShapedMemo). Forgotten at the events that forget the cuts.
        private readonly ShapedMemo<string> _redressMemo = new ShapedMemo<string>();
        private readonly ShapedMemo<string> _holedMemo = new ShapedMemo<string>();

        private static readonly Regex OwnSlot = new Regex(@"\[![A-Za-z]+\*[0-9]+\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// A hole of a key without its tags (<see cref="Undress(string, out List{ValueTuple{int, string}}, bool)"/>, slot
        /// elements kept): a number slot; slots touching between brackets of their own (group 1: one hole the game fills
        /// whole — `[[!v*0][!v*1]]`, a name and its `+`); an element of the key's markup holding only slots (`e`:
        /// `&lt;UNIT&gt;[!v*2]|[!v*3]&lt;/UNIT&gt;`, which the game replaces by a name); or a keyword between asterisks
        /// (`w`: `*Word*`, which the game dresses — shown with its asterisks or without both).
        /// </summary>
        private static readonly Regex PlainHole = new Regex(@"\[((?:\[!v\*[0-9]+\])+)\]|\[!v\*[0-9]+\]|(?<e><(?<en>[^<>/= \t\r\n\f\v]+)[^<>]*>[^<>]*</\k<en>>)|\*(?<w>[^*{}\[\]\n<>]+)\*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>A slot of the mod other than a number's (`[!L*…]`, `[!T*…]`, `[!STR*…]`): the token rung's.</summary>
        private static readonly Regex OtherOwnSlot = new Regex(@"\[!(?!v\*)[A-Za-z]+\*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private void ClearRedress()
        {
            _redressByPlain.Clear();
            _holedByPrefix.Clear(); _holedBySuffix.Clear();
            _holedPrefixLengths = new int[0]; _holedSuffixLengths = new int[0]; _holedLengthsStale = false;
            _holedPattern.Clear();
            ForgetRedress();
        }

        private void ForgetRedress() { _redressMemo.Clear(); _holedMemo.Clear(); ForgetExpansion(); ForgetTemplates(); }

        private void ForgetRedressOf(string normalizedText) { _redressMemo.Remove(normalizedText); _holedMemo.Remove(normalizedText); ForgetExpansionOf(normalizedText); ForgetTemplatesOf(normalizedText); }

        private int RedressKept => _redressMemo.Count + _holedMemo.Count + ExpansionKept + TemplatesKept;

        private void EnterRedress(string key)
        {
            // the keys that hold tags, by their text without them (a key without any is its own plain text)
            if (key.IndexOf('<') >= 0)
            {
                string plainKey = Markup.Strip(key);
                if (HasContent(plainKey))
                {
                    if (!_redressByPlain.TryGetValue(plainKey, out var plains)) _redressByPlain[plainKey] = plains = new List<string>();
                    if (!plains.Contains(key)) plains.Add(key);
                }
            }

            // the keys with number slots, by the text without tags before their first slot — or after their last
            if (key.IndexOf("[!v*", StringComparison.Ordinal) < 0) return;
            string undressed = Undress(key, out _, true);
            if (undressed.IndexOf("[!v*", StringComparison.Ordinal) < 0 || undressed.IndexOf("{[!v*", StringComparison.Ordinal) >= 0 || OtherOwnSlot.IsMatch(undressed)) return;
            var holes = PlainHole.Matches(undressed);
            if (holes.Count == 0) return;
            string prefix = undressed.Substring(0, holes[0].Index);
            string suffix = undressed.Substring(holes[holes.Count - 1].Index + holes[holes.Count - 1].Length);
            bool byPrefix = HasContent(prefix);
            var into = byPrefix ? _holedByPrefix : HasContent(suffix) ? _holedBySuffix : null;
            if (into == null) return;
            string edge = byPrefix ? prefix : suffix;
            if (!into.TryGetValue(edge.Length, out var byEdge)) { into[edge.Length] = byEdge = new Dictionary<string, List<string>>(StringComparer.Ordinal); _holedLengthsStale = true; }
            if (!byEdge.TryGetValue(edge, out var list)) byEdge[edge] = list = new List<string>();
            if (!list.Contains(key)) list.Add(key);
        }

        private void EnsureHoledLengths()
        {
            if (!_holedLengthsStale) return;
            _holedPrefixLengths = _holedByPrefix.Keys.OrderBy(n => n).ToArray();
            _holedSuffixLengths = _holedBySuffix.Keys.OrderBy(n => n).ToArray();
            _holedLengthsStale = false;
        }

        /// <summary>A line of the file that is usable and that the answer may be read from.</summary>
        private bool Answering(string key, out TranslationEntry entry) => _store.TryGetValue(key, out entry) && Usable(entry);

        /// <summary>Rung "redress": the translation of the key with the same text, dressed with the tags shown; null when none can be placed.</summary>
        public string ByRedress(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText) || normalizedText.IndexOf('<') < 0) return null;
            lock (_gate)
            {
                if (_redressMemo.TryGet(normalizedText, out var known)) return known;
                string answer = null;
                string plain = Undress(normalizedText, out var shownRuns);
                if (shownRuns.Count > 0 && HasContent(plain))
                {
                    // the keys that read so — the plain text itself, when the file holds it, and the keys holding tags —
                    // in the order of the keys
                    var keys = new List<string>();
                    if (_redressByPlain.TryGetValue(plain, out var tagged)) keys.AddRange(tagged);
                    if (_store.ContainsKey(plain) && !keys.Contains(plain)) keys.Add(plain);
                    keys.Sort(StringComparer.Ordinal);
                    foreach (var key in keys)
                        if (Answering(key, out var entry) && (answer = Redressed(key, entry.ShownOrValue, plain, shownRuns)) != null) break;
                }
                _redressMemo.Set(normalizedText, answer);
                return answer;
            }
        }

        private static string Redressed(string key, string translation, string plain, List<(int At, string Tags)> shownRuns)
        {
            if (string.IsNullOrEmpty(translation)) return null;
            if (Undress(key, out var keyRuns) != plain) return null;
            string tPlain = Undress(translation, out var tRuns);
            // only a line dressed INSIDE: one wrapped whole by the game (a reveal's transparent tag, a colour around it)
            // belongs to the rungs and the reveal that read wrapping — answered here, the first frame of a reveal went up
            if (shownRuns.TrueForAll(r => r.At == 0 || r.At == plain.Length)) return null;
            if (tRuns.Count != keyRuns.Count) return null;
            for (int i = 0; i < tRuns.Count; i++) if (tRuns[i].Tags != keyRuns[i].Tags) return null;
            var kb = Brackets(plain);
            var tb = Brackets(tPlain);
            if (kb.Count != tb.Count) return null;
            for (int i = 0; i < kb.Count; i++) if (plain[kb[i]] != tPlain[tb[i]]) return null;
            var inserts = new List<(int At, int Order, string Tags)>();
            for (int j = 0; j < shownRuns.Count; j++)
            {
                int p = shownRuns[j].At;
                int ki = keyRuns.FindIndex(r => r.At == p);
                int at;
                if (ki >= 0) at = tRuns[ki].At;
                else if (p == 0) at = 0;
                else if (p == plain.Length) at = tPlain.Length;
                else
                {
                    int b = kb.IndexOf(p);                 // just before a bracket
                    if (b >= 0) at = tb[b];
                    else if ((b = kb.IndexOf(p - 1)) >= 0) at = tb[b] + 1;   // just after one
                    else return null;
                }
                inserts.Add((at, j, shownRuns[j].Tags));
            }
            inserts.Sort((x, y) => x.At != y.At ? x.At.CompareTo(y.At) : x.Order.CompareTo(y.Order));
            var sb = new StringBuilder();
            int from = 0;
            foreach (var ins in inserts) { sb.Append(tPlain, from, ins.At - from).Append(ins.Tags); from = ins.At; }
            sb.Append(tPlain, from, tPlain.Length - from);
            return sb.ToString();
        }

        /// <summary>The text without its tags, and each run of tags by the place it stood in that text.</summary>
        private static string Undress(string text, out List<(int At, string Tags)> runs) => Undress(text, out runs, false);

        /// <summary>
        /// <paramref name="keepSlotElements"/>: an element of the text's own markup that holds nothing but slots and glue
        /// (`&lt;UNIT&gt;[!v*2]|[!v*3]&lt;/UNIT&gt;`, no letter outside the slots) is kept whole in the text: the game replaces it
        /// whole (by a unit's name), so it is a hole of the key (<see cref="PlainHole"/>), not tags around words.
        /// </summary>
        private static string Undress(string text, out List<(int At, string Tags)> runs, bool keepSlotElements)
        {
            runs = new List<(int, string)>();
            if (text.IndexOf('<') < 0) return text;   // nothing to undress: the text itself, no copy (nearly every key)
            var sb = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                int end = Markup.TagEnd(text, i);
                int element = end > 0 && keepSlotElements ? SlotElementEnd(text, i, end) : -1;
                if (element > 0)
                {
                    sb.Append(text, i, element - i);
                    i = element;
                }
                else if (end > 0)
                {
                    string tag = text.Substring(i, end - i + 1);
                    if (runs.Count > 0 && runs[runs.Count - 1].At == sb.Length) runs[runs.Count - 1] = (sb.Length, runs[runs.Count - 1].Tags + tag);
                    else runs.Add((sb.Length, tag));
                    i = end + 1;
                }
                else sb.Append(text[i++]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// The end (exclusive) of the element opened by the tag at [<paramref name="open"/>, <paramref name="openEnd"/>] when
        /// it holds only number slots and glue — no tag, no letter outside its slots, one slot at least; -1 otherwise.
        /// </summary>
        private static int SlotElementEnd(string text, int open, int openEnd)
        {
            if (openEnd - open < 2 || text[open + 1] == '/' || text[openEnd - 1] == '/') return -1;
            int n = open + 1;
            while (n < openEnd && text[n] != '=' && text[n] != ' ' && text[n] != '>') n++;
            string close = "</" + text.Substring(open + 1, n - open - 1) + ">";
            int at = text.IndexOf(close, openEnd + 1, StringComparison.Ordinal);
            if (at < 0) return -1;
            string inner = text.Substring(openEnd + 1, at - openEnd - 1);
            if (inner.IndexOf('<') >= 0 || !Number.IsMatch(inner) || HasLetter(Number.Replace(inner, ""))) return -1;
            return at + close.Length;
        }

        /// <summary>Where a text opens or closes a pair (Unicode Ps / Pe), outside the mod's own slots.</summary>
        private static List<int> Brackets(string plain)
        {
            var inSlot = new bool[plain.Length];
            foreach (Match m in OwnSlot.Matches(plain)) for (int i = m.Index; i < m.Index + m.Length; i++) inSlot[i] = true;
            var list = new List<int>();
            for (int i = 0; i < plain.Length; i++)
            {
                if (inSlot[i]) continue;
                var cat = UnicodeInfo.CategoryOf(plain[i]);
                if (cat == UnicodeCategory.OpenPunctuation || cat == UnicodeCategory.ClosePunctuation) list.Add(i);
            }
            return list;
        }

        /// <summary>What names each hole of <see cref="PlainHole"/> in both key and translation: its slots or its element as written; a keyword, by its rank among the keywords (the translation's own word stands for it).</summary>
        private static string[] HoleIds(List<Match> holes)
        {
            var ids = new string[holes.Count];
            int words = 0;
            for (int i = 0; i < holes.Count; i++)
                ids[i] = holes[i].Groups["w"].Success ? "*" + (words++).ToString(CultureInfo.InvariantCulture)
                    : holes[i].Groups[1].Success ? holes[i].Groups[1].Value : holes[i].Value;
            return ids;
        }

        /// <summary>The whole text is one number's slot, as the lookup lifted it.</summary>
        private static bool IsSlot(string s) { var m = Number.Match(s); return m.Success && m.Index == 0 && m.Length == s.Length; }

        /// <summary>For the checks: <see cref="IsSlot"/>.</summary>
        internal static bool IsSlotText(string s) => IsSlot(s);

        /// <summary>For the checks: whether a text opening with a tag is an element holding only slots and glue (<see cref="SlotElementEnd"/>).</summary>
        internal static bool IsSlotElementEnd(string text)
        {
            int open = Markup.TagEnd(text, 0);
            return open > 0 && SlotElementEnd(text, 0, open) > 0;
        }

        /// <summary>The whole text is one variable's slot (`[!STR*0]`), as the lookup lifted it.</summary>
        private static bool IsVariableSlot(string s)
        {
            if (!s.StartsWith(VariablePrefix, StringComparison.Ordinal) || !s.EndsWith("]", StringComparison.Ordinal) || s.Length <= VariablePrefix.Length + 1) return false;
            for (int i = VariablePrefix.Length; i < s.Length - 1; i++) if (!UnicodeInfo.IsDigit(s[i])) return false;
            return true;
        }

        /// <summary>
        /// A value with blank edges (line breaks, spaces) whose inside is a line of the store: that line's translation with
        /// the same edges — the edges are the game's layout, never the line's words.
        /// </summary>
        private bool EdgedLine(string value, out string translated)
        {
            translated = null;
            if (string.IsNullOrEmpty(value)) return false;
            string bare = value.Trim();
            if (bare.Length == 0 || bare.Length == value.Length || !HasLetter(bare) || !Answering(bare, out var line)) return false;
            int lead = value.Length - value.TrimStart().Length;
            translated = value.Substring(0, lead) + line.ShownOrValue + value.Substring(lead + bare.Length);
            return true;
        }

        /// <summary>Rung "redress with holes": the translation of the key with the same text, its slots filled and the shown tags put back; null when none fits.</summary>
        public string ByRedressHoles(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText) || normalizedText.IndexOf('<') < 0) return null;
            lock (_gate)
            {
                if (_holedMemo.TryGet(normalizedText, out var known)) return known;
                string answer = null;
                string plain = Undress(normalizedText, out var shownRuns);
                // dressed INSIDE, as ByRedress asks: a line wrapped whole belongs to the rungs and the reveal that read wrapping
                if (shownRuns.Count > 0 && !shownRuns.TrueForAll(r => r.At == 0 || r.At == plain.Length))
                {
                    EnsureHoledLengths();
                    var keys = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (int n in _holedPrefixLengths)
                    {
                        if (n > plain.Length) break;
                        if (_holedByPrefix[n].TryGetValue(plain.Substring(0, n), out var l)) keys.UnionWith(l);
                    }
                    foreach (int n in _holedSuffixLengths)
                    {
                        if (n > plain.Length) break;
                        if (_holedBySuffix[n].TryGetValue(plain.Substring(plain.Length - n), out var l)) keys.UnionWith(l);
                    }
                    foreach (var key in keys)
                        if (Answering(key, out var entry) && (answer = HoledRedressed(key, entry.ShownOrValue, plain, shownRuns)) != null) break;
                }
                _holedMemo.Set(normalizedText, answer);
                return answer;
            }
        }

        private string HoledRedressed(string key, string translation, string plain, List<(int At, string Tags)> shownRuns)
        {
            if (string.IsNullOrEmpty(translation)) return null;
            string kPlain = Undress(key, out var keyRuns, true);
            string tPlain = Undress(translation, out var tRuns, true);
            if (tRuns.Count != keyRuns.Count) return null;
            for (int i = 0; i < tRuns.Count; i++) if (tRuns[i].Tags != keyRuns[i].Tags) return null;
            var kHoles = PlainHole.Matches(kPlain).Cast<Match>().ToList();
            if (!_holedPattern.TryGetValue(key, out var pattern))
            {
                // the key's text cut at its holes: the literals between them, and what each hole takes (RedressPattern)
                var literals = new List<string>(); var kinds = new List<RedressPattern.HoleKind>(); var words = new List<string>();
                int from = 0;
                foreach (var h in kHoles)
                {
                    literals.Add(kPlain.Substring(from, h.Index - from));
                    kinds.Add(h.Groups["w"].Success ? RedressPattern.HoleKind.Keyword : h.Groups[1].Success ? RedressPattern.HoleKind.Bracketed : RedressPattern.HoleKind.Value);
                    words.Add(h.Groups["w"].Success ? h.Groups["w"].Value : null);
                    from = h.Index + h.Length;
                }
                literals.Add(kPlain.Substring(from));
                _holedPattern[key] = pattern = new RedressPattern(literals, kinds, words);
            }
            var m = pattern.Find(plain);
            if (m == null) return null;
            // each slot: its number, where its value stands in the shown text, whether the game took its brackets
            int count = kHoles.Count;
            var number = new string[count]; var taken = new bool[count]; var valueAt = new int[count]; var valueEnd = new int[count];
            var valueOf = new Dictionary<string, string>(StringComparer.Ordinal); var takenOf = new Dictionary<string, bool>(StringComparer.Ordinal);
            var kIds = HoleIds(kHoles);
            var starOf = new Dictionary<string, string>(StringComparer.Ordinal);   // a keyword's id: its asterisks as shown
            for (int i = 0; i < count; i++)
            {
                var h = kHoles[i];
                number[i] = kIds[i];
                taken[i] = m.Taken[i];
                valueAt[i] = m.Start[i]; valueEnd[i] = m.End[i];
                if (h.Groups["w"].Success)
                {
                    // its value is the translation's keyword of the same rank, given below
                    starOf[number[i]] = m.Stars[i];
                    takenOf[number[i]] = false;
                    int w0 = valueAt[i], w1 = valueEnd[i];
                    if (shownRuns.Exists(r => r.At > w0 && r.At < w1)) return null;
                    continue;
                }
                // a slot of the line, given back; a line the store knows, translated — nothing else
                string shown = plain.Substring(valueAt[i], valueEnd[i] - valueAt[i]);
                string value = IsSlot(shown) || IsVariableSlot(shown) ? shown
                    : Answering(shown, out var own) ? own.ShownOrValue
                    : EdgedLine(shown, out var edged) ? edged : null;
                if (value == null) return null;
                if (valueOf.TryGetValue(number[i], out var same) && (same != value || takenOf[number[i]] != taken[i])) return null;
                valueOf[number[i]] = value; takenOf[number[i]] = taken[i];
                // a run of tags inside a value has no place in its translation
                int at0 = valueAt[i], end0 = valueEnd[i];
                if (shownRuns.Exists(r => r.At > at0 && r.At < end0)) return null;
            }
            // the translation's slots, each a span its value takes — with its brackets when the game took them
            var spans = new List<(int Start, int End, string Value)>();
            var startOf = new Dictionary<string, int>(StringComparer.Ordinal); var endOf = new Dictionary<string, int>(StringComparer.Ordinal);
            var tTaken = new HashSet<int>();
            var tHoles = PlainHole.Matches(tPlain).Cast<Match>().ToList();
            var tIds = HoleIds(tHoles);
            // as many keywords in the translation as in the key
            if (tHoles.Count(h => h.Groups["w"].Success) != starOf.Count) return null;
            for (int ti = 0; ti < tHoles.Count; ti++)
            {
                var h = tHoles[ti];
                string n = tIds[ti];
                string value;
                if (h.Groups["w"].Success)
                {
                    if (!starOf.TryGetValue(n, out var star)) return null;
                    value = star + h.Groups["w"].Value + star;
                }
                else if (!valueOf.TryGetValue(n, out value)) return null;
                int s = h.Index, e = h.Index + h.Length;
                if (h.Groups[1].Success && !takenOf[n]) { s = h.Groups[1].Index; e = s + h.Groups[1].Length; }
                else if (h.Groups[1].Success) { tTaken.Add(h.Index); tTaken.Add(e - 1); }
                spans.Add((s, e, value));
                if (!startOf.ContainsKey(n)) { startOf[n] = s; endOf[n] = e; }
            }
            spans.Sort((x, y) => x.Start.CompareTo(y.Start));
            var kTaken = new HashSet<int>();
            for (int i = 0; i < count; i++)
                if (kHoles[i].Groups[1].Success && taken[i]) { kTaken.Add(kHoles[i].Index); kTaken.Add(kHoles[i].Index + kHoles[i].Length - 1); }
            var kb = Brackets(kPlain).Where(b => !kTaken.Contains(b)).ToList();
            var tb = Brackets(tPlain).Where(b => !tTaken.Contains(b)).ToList();
            if (kb.Count != tb.Count) return null;
            for (int i = 0; i < kb.Count; i++) if (kPlain[kb[i]] != tPlain[tb[i]]) return null;
            // where each literal of the key stands in the shown text (a bracket the game left is the slot's, in the key)
            var kLit = new List<(int From, int To)>(); var sLit = new List<(int From, int To)>();
            for (int j = 0; j <= count; j++)
            {
                int kFrom = j == 0 ? 0 : kHoles[j - 1].Index + kHoles[j - 1].Length, kTo = j == count ? kPlain.Length : kHoles[j].Index;
                bool bracketsBefore = j > 0 && kHoles[j - 1].Groups[1].Success && !taken[j - 1], bracketsAfter = j < count && kHoles[j].Groups[1].Success && !taken[j];
                int sFrom = j == 0 ? 0 : valueEnd[j - 1] + (bracketsBefore ? 1 : 0), sTo = j == count ? plain.Length : valueAt[j] - (bracketsAfter ? 1 : 0);
                kLit.Add((kFrom, kTo)); sLit.Add((sFrom, sTo));
            }
            var inserts = new List<(int At, int Order, string Tags)>();
            for (int r = 0; r < shownRuns.Count; r++)
            {
                int p = shownRuns[r].At, k = -1;
                for (int j = 0; j <= count && k < 0; j++) if (p >= sLit[j].From && p <= sLit[j].To) k = kLit[j].From + (p - sLit[j].From);
                int ki = k >= 0 ? keyRuns.FindIndex(x => x.At == k) : -1;
                int hs = Array.IndexOf(valueAt, p), he = Array.IndexOf(valueEnd, p);
                int at;
                if (ki >= 0) at = tRuns[ki].At;
                else if (p == 0) at = 0;
                else if (p == plain.Length) at = tPlain.Length;
                else if (hs >= 0) { if (!startOf.TryGetValue(number[hs], out at)) return null; }
                else if (he >= 0) { if (!endOf.TryGetValue(number[he], out at)) return null; }
                else if (k >= 0)
                {
                    int b = kb.IndexOf(k);                       // just before a bracket
                    if (b >= 0) at = tb[b];
                    else if ((b = kb.IndexOf(k - 1)) >= 0) at = tb[b] + 1;   // just after one
                    else return null;
                }
                else return null;
                if (spans.Exists(s => at > s.Start && at < s.End)) return null;
                inserts.Add((at, r, shownRuns[r].Tags));
            }
            inserts.Sort((x, y) => x.At != y.At ? x.At.CompareTo(y.At) : x.Order.CompareTo(y.Order));
            var answer = new StringBuilder();
            int pos = 0, next = 0;
            void Upto(int limit)
            {
                for (; next < inserts.Count && inserts[next].At <= limit; next++)
                {
                    answer.Append(tPlain, pos, inserts[next].At - pos).Append(inserts[next].Tags);
                    pos = inserts[next].At;
                }
                answer.Append(tPlain, pos, limit - pos);
                pos = limit;
            }
            foreach (var s in spans)
            {
                Upto(s.Start);
                answer.Append(s.Value);
                pos = s.End;
            }
            Upto(tPlain.Length);
            return answer.ToString();
        }
    }
}
