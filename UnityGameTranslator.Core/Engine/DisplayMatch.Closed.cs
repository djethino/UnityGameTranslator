using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The closed slots of a template (<c>[!L*list]</c>): what the display needs of the game's lists to match an entry in a slot and to
    /// fill it with the form the template takes of that entry. The lists, the forms, the classes and the identifiers are read as the
    /// socle writes them (<see cref="FormatTwoIndex"/>); nothing here knows a list's shape of its own.
    ///
    /// Held by the owner of the store saying so (<see cref="UseFormatTwo"/>) — a file of the format 1, which holds no list, never does,
    /// and a key with a closed slot then matches nothing, as it never could.
    /// </summary>
    public sealed partial class DisplayMatch
    {
        private FormatTwoIndex _formatTwo;
        // the entries of a list that are lines of the file (a slot cannot be filled with an entry nobody translated), made when first asked
        private readonly Dictionary<string, ClosedSet> _closedSets = new Dictionary<string, ClosedSet>(StringComparer.Ordinal);

        /// <summary>What the display reads of a file of the format 2 (the lists, the forms an entry gives), or null for a file with none.</summary>
        internal FormatTwoIndex FormatTwo { get { lock (_gate) { return _formatTwo; } } }

        /// <summary>
        /// The file holds the game's lists (<c>_lists</c>): the display reads them from now on, and every index is made again with them.
        /// Said by the door that loads a file of the format 2, once; <paramref name="lists"/> null forgets them.
        /// </summary>
        internal void UseFormatTwo(JToken lists)
        {
            lock (_gate)
            {
                _formatTwo = lists == null ? null : new FormatTwoIndex(_store, lists);
            }
            Rebuild();
        }

        // -- the game's own tokens (`_lists.tokens`, spec/translation-file/tokens.md) -----------------------------

        private static readonly string[] NoTokens = new string[0];
        // the tokens the file names, the longest first so that `[amountLeft]` is never read as `[amount]` and a rest; and the first characters they can start with
        private string[] _tokens = NoTokens;
        private char[] _tokenStarts = new char[0];

        /// <summary>Said whenever the format 2's index is (re)made: the display reads the tokens of the game that file names, and none when it names none.</summary>
        private void TakeTheGameTokens()
        {
            var named = _formatTwo?.Tokens;
            if (named == null || named.Count == 0) { _tokens = NoTokens; _tokenStarts = new char[0]; return; }
            var ordered = new List<string>(named);
            ordered.Sort((a, b) => b.Length != a.Length ? b.Length.CompareTo(a.Length) : string.CompareOrdinal(a, b));
            _tokens = ordered.ToArray();
            var starts = new HashSet<char>();
            foreach (string token in _tokens) starts.Add(token[0]);
            _tokenStarts = new List<char>(starts).ToArray();
        }

        /// <summary>A token of the game begins at <paramref name="at"/> of the key; <paramref name="end"/> is where it stops.</summary>
        private bool TokenAt(string key, int at, out int end)
        {
            end = -1;
            if (_tokens.Length == 0 || Array.IndexOf(_tokenStarts, key[at]) < 0) return false;
            foreach (string token in _tokens)
                if (at + token.Length <= key.Length && string.CompareOrdinal(key, at, token, 0, token.Length) == 0) { end = at + token.Length; return true; }
            return false;
        }

        /// <summary>
        /// What a hole is: <c>v</c> a number, <c>T</c> a text the file translates, <c>L</c> a closed slot over a list (the letter of its `[!x*`), or <c>G</c>,
        /// a token of the game, which is a text of the file's own and carries no `[!`. Read here and nowhere by the shape of the hole's text.
        /// </summary>
        private static char KindOf(string hole) => hole.Length > 3 && hole[1] == '!' && hole[3] == '*' ? hole[2] : 'G';

        /// <summary>The entries of a list that are lines of the file; null when the file holds no such list.</summary>
        private ClosedSet SetOf(string list)
        {
            if (_formatTwo == null || !_formatTwo.Lists.TryGetValue(list, out var held)) return null;
            if (_closedSets.TryGetValue(list, out var known)) return known;
            var entries = new List<string>(held.Values.Count);
            foreach (string entry in held.Values)
                if (_store.TryGetValue(entry, out var line) && Usable(line)) entries.Add(entry);
            return _closedSets[list] = new ClosedSet(entries);
        }

        // the index reads the file's lists and tokens when it is made again; the display takes the tokens from it right after, before any key is entered
        private void ForgetLists(IReadOnlyList<string> keys) { _closedSets.Clear(); _formatTwo?.Rebuild(keys); TakeTheGameTokens(); }

        /// <summary>A line arrived: when it is an entry of a list, a slot over that list takes it from now on.</summary>
        private void EntryArrived(string key)
        {
            if (_formatTwo == null) return;
            _formatTwo.Added(key);
            foreach (var set in _closedSets)
                if (_formatTwo.Lists.TryGetValue(set.Key, out var held) && held.Holds(key) && _store.TryGetValue(key, out var line) && Usable(line)) set.Value.Add(key);
        }

        private string IdOf(Template t) => t.Id ?? (t.Id = TemplateIds.Of(t.Key));

        /// <summary>
        /// The closed slots of a template's translation filled: each takes the form its template asks of the entry the line held there
        /// (<see cref="FormatTwoIndex.FormFor"/>: what the entry's `use` says for this template and this list, else its own translation);
        /// a slot that agrees with another (`[!L*list=other]`, or an open slot `=T0`) takes the form of the class the other's entry — or the text standing in the open slot — gives; entries glued are joined
        /// as their list says (<see cref="FormatTwoIndex.Joined"/>). False when a slot of the translation names no slot of the key, or the
        /// line's text cannot be split into entries again — the template then answers nothing, and the file is the one at fault.
        /// </summary>
        private bool FillClosed(Template t, TemplatePattern.Found found, string text, string translation, Dictionary<string, string> filled)
        {
            if (_formatTwo == null) return true;
            // the key's closed slots by list, in the order the key writes them, each with the entries the line held there
            var byList = new Dictionary<string, List<List<string>>>(StringComparer.Ordinal);
            var cuts = new Cuts(text);
            for (int i = 0; i < t.Order.Count; i++)
            {
                if (KindOf(t.Order[i]) != 'L') continue;
                ClosedSlotAt(t.Order[i], 0, out _, out string list, out _, out _);
                var entries = SetOf(list)?.Decompose(text, found.Start[i], found.End[i], cuts.Allow);
                if (entries == null) return false;
                if (!byList.TryGetValue(list, out var slots)) byList[list] = slots = new List<List<string>>();
                slots.Add(entries);
            }
            string id = IdOf(t);
            var met = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var hole in HolesOf(translation, outsideTags: false))
            {
                if (KindOf(hole.Value) != 'L' || filled.ContainsKey(hole.Value)) continue;
                ClosedSlotAt(hole.Value, 0, out _, out string list, out _, out string agrees);
                met.TryGetValue(list, out int nth);
                met[list] = nth + 1;
                if (!byList.TryGetValue(list, out var slots) || nth >= slots.Count) return false;
                // the class the other slot's entry gives; a slot agreeing with something that is no list of the key agrees with nothing
                string agreementClass = null;
                if (agrees != null && byList.TryGetValue(agrees, out var other) && other.Count > 0 && other[0].Count > 0) agreementClass = _formatTwo.ClassOf(other[0][0], id);
                // …or with an open slot of the key (`=T0`): the class the text standing there gives — a line of the file, as an entry is
                else if (agrees != null && LineMarkers.OpenSlotRef(agrees) is int openRef && openRef >= 0)
                    for (int i = 0; i < t.Order.Count; i++)
                        if (t.Order[i] == "[!T*" + openRef.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]")
                        { agreementClass = _formatTwo.ClassOf(text.Substring(found.Start[i], found.End[i] - found.Start[i]), id); break; }
                var forms = new List<string>(slots[nth].Count);
                foreach (string entry in slots[nth]) forms.Add(_formatTwo.FormFor(entry, id, list, agreementClass) ?? entry);
                filled[hole.Value] = forms.Count == 1 ? forms[0] : _formatTwo.Joined(list, forms);
            }
            return true;
        }
    }
}
