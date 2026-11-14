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

        private void ForgetLists(IReadOnlyList<string> keys) { _closedSets.Clear(); _formatTwo?.Rebuild(keys); }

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
                if (t.Order[i][2] != 'L') continue;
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
                if (hole.Value[2] != 'L' || filled.ContainsKey(hole.Value)) continue;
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
