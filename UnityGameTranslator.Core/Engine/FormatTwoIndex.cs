using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>One list the game holds (<c>_lists.lists[name]</c>): its entries in the game's own order, and how repeated entries are joined.</summary>
    internal sealed class GameList
    {
        public string Name;
        public IReadOnlyList<string> Values;
        private HashSet<string> _members;
        /// <summary>Whether the list holds this entry.</summary>
        public bool Holds(string entry) => entry != null && (_members ?? (_members = new HashSet<string>(Values, StringComparer.Ordinal))).Contains(entry);
        /// <summary>What stands between two repeated entries when no text holds them; null when the list says nothing.</summary>
        public string Join;
        /// <summary>The case of the first letter of each entry after the first (<see cref="ListJoin"/>: `lower-first`, `upper-first`); null: each keeps its own capital.</summary>
        public string JoinCase;
    }

    /// <summary>A line whose key holds closed slots (<c>[!L*name]</c>): a template over the game's lists.</summary>
    internal sealed class ClosedTemplate
    {
        public string Key;
        /// <summary>Its identifier (<see cref="TemplateIds.Of"/>): what <c>use</c> and <c>class</c> of an entry are keyed by.</summary>
        public string Id;
        public IReadOnlyList<ClosedSlot> Slots;
    }

    /// <summary>
    /// What a file of the format 2 says that the display reads: the game's lists, the templates over them with their identifiers, the terms,
    /// and for an entry the written form, the form a template takes of it and the class it gives. Read as the socle writes it
    /// (<c>common/spec/translation-file/schema.json</c>, <c>TemplateIds</c>, <c>LineMarkers</c>) — never from the prototype, whose list
    /// shape was provisional (`row`, `agree`, `:form` are not in the contract).
    ///
    /// Pure by contract (linked by Core.Checks): it reads, it answers, it writes nothing and shows nothing. Not thread-safe: its owner
    /// holds its own lock. Kept by EVENT — <see cref="Rebuild"/> for a file entered whole, <see cref="Added"/> for a line that arrives —
    /// never searched whole at a lookup.
    ///
    /// 🔴 A thing the file says wrongly is NOT repaired and NOT dropped silently: it is named in <see cref="Problems"/>, once, and the
    /// rest of the file is still read (a mod that does not understand something does not stop understanding the rest).
    /// </summary>
    internal sealed class FormatTwoIndex
    {
        private readonly IDictionary<string, TranslationEntry> _store;
        private JToken _listsSection;
        private readonly Dictionary<string, GameList> _lists = new Dictionary<string, GameList>(StringComparer.Ordinal);
        private readonly Dictionary<string, ClosedTemplate> _templateOf = new Dictionary<string, ClosedTemplate>(StringComparer.Ordinal);
        private readonly List<ClosedTemplate> _templates = new List<ClosedTemplate>();
        private readonly List<string> _problems = new List<string>();
        private IReadOnlyList<string> _tokens = new string[0];
        private readonly HashSet<string> _termKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _idOwner = new Dictionary<string, string>(StringComparer.Ordinal);

        public FormatTwoIndex(IDictionary<string, TranslationEntry> store, JToken listsSection = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _listsSection = listsSection;
        }

        public IReadOnlyDictionary<string, GameList> Lists => _lists;
        public IReadOnlyList<ClosedTemplate> Templates => _templates;
        public IReadOnlyList<string> Problems => _problems;
        /// <summary>
        /// The game's own tokens (<c>_lists.tokens</c>: `#PlayerName#`, `{p3}`): literal texts its code replaces by a computed one before
        /// showing a text, each once, as the socle reads them (<see cref="GameTokenList.Read"/>). A token that is empty, holds a carriage
        /// return or a marker is named in <see cref="Problems"/> and left out. Never a pattern.
        /// </summary>
        public IReadOnlyList<string> Tokens => _tokens;
        /// <summary>How many lines carry the term mark.</summary>
        public int TermCount => _termKeys.Count;

        /// <summary>The file entered whole (or its lists replaced): everything read again.</summary>
        public void Rebuild(JToken listsSection)
        {
            _listsSection = listsSection;
            Rebuild();
        }

        public void Rebuild()
        {
            Reset();
            foreach (var line in _store)
            {
                if (line.Value?.Fields != null && line.Value.Fields.Term) _termKeys.Add(line.Key);
                EnterTemplate(line.Key);
            }
        }

        /// <summary>The same, over keys the caller took a copy of — when lines may be added to the store while it is read.</summary>
        public void Rebuild(IReadOnlyList<string> keys)
        {
            Reset();
            foreach (string key in keys)
            {
                if (_store.TryGetValue(key, out var line) && line?.Fields != null && line.Fields.Term) _termKeys.Add(key);
                EnterTemplate(key);
            }
        }

        private void Reset()
        {
            _lists.Clear(); _templateOf.Clear(); _templates.Clear(); _problems.Clear(); _termKeys.Clear(); _idOwner.Clear(); _tokens = new string[0];
            ReadLists(_listsSection);
        }

        /// <summary>A line that arrived (the editor, a download, a retranslation): read as the others were.</summary>
        public void Added(string key)
        {
            if (key == null) return;
            // a term mark changes by a person's word: this line's own state is read again, no other line is looked at
            if (IsTerm(key)) _termKeys.Add(key); else _termKeys.Remove(key);
            if (_templateOf.ContainsKey(key)) return;
            EnterTemplate(key);
        }

        private void ReadLists(JToken section)
        {
            if (section == null || section.Type == JTokenType.Null) return;
            if (section is JObject withTokens) ReadTokens(withTokens["tokens"]);
            if (!(section is JObject holder) || !(holder["lists"] is JObject named))
            {
                _problems.Add("_lists holds no `lists` object: no list is read.");
                return;
            }
            foreach (var property in named.Properties())
            {
                string name = property.Name;
                if (name.Length == 0 || name.IndexOfAny(new[] { ']', '[', ':', '=', '*' }) >= 0)
                {
                    _problems.Add($"The list \"{name}\" has a name no slot can write (an empty name, or one holding ] [ : = *): it is not read.");
                    continue;
                }
                if (!(property.Value is JObject list) || !(list["values"] is JArray values))
                {
                    _problems.Add($"The list \"{name}\" holds no `values` array: it is not read.");
                    continue;
                }
                // what the game imposes, then what was found in the lines or while playing (`seen`, lists.md § seen): one set, the socle's order
                var imposed = new List<string>(values.Count);
                var seen = new List<string>();
                bool bad = false;
                foreach (var value in values)
                {
                    if (value.Type != JTokenType.String) { bad = true; break; }
                    imposed.Add((string)value);
                }
                if (!bad && list["seen"] is JArray found)
                    foreach (var value in found)
                    {
                        if (value.Type != JTokenType.String) { bad = true; break; }
                        seen.Add((string)value);
                    }
                var entries = ListEntries.Of(imposed, seen);
                if (bad)
                {
                    _problems.Add($"The list \"{name}\" holds an entry that is not a text: it is not read.");
                    continue;
                }
                string join = list["join"] != null && list["join"].Type == JTokenType.String ? (string)list["join"] : null;
                string joinCase = list["join_case"] != null && list["join_case"].Type == JTokenType.String ? (string)list["join_case"] : null;
                if (joinCase != null && !ListJoin.IsCase(joinCase))
                {
                    _problems.Add($"The list \"{name}\" has a join_case \"{joinCase}\" that is neither lower-first nor upper-first: each entry keeps its own capital.");
                    joinCase = null;
                }
                _lists[name] = new GameList { Name = name, Values = entries, Join = join, JoinCase = joinCase };
            }
        }

        private void ReadTokens(JToken tokens)
        {
            if (tokens == null || tokens.Type == JTokenType.Null) return;
            if (!(tokens is JArray array))
            {
                _problems.Add("_lists.tokens is not an array: no game token is read.");
                return;
            }
            var texts = new List<string>(array.Count);
            foreach (var token in array)
            {
                if (token.Type != JTokenType.String) { _problems.Add("A game token is not a text: it is left out."); continue; }
                string text = (string)token;
                var refusal = GameTokenList.Refusal(text);
                if (refusal.HasValue) { _problems.Add(refusal.Value.Words + " It is left out."); continue; }
                texts.Add(text);
            }
            _tokens = GameTokenList.Read(texts);
        }

        private bool EnterTemplate(string key)
        {
            // most keys of a file hold no closed slot: asked for without a pattern or an allocation
            if (key.IndexOf("[!L*", StringComparison.Ordinal) < 0) return false;
            var slots = LineMarkers.ClosedSlots(key);
            if (slots.Count == 0) return false;
            var template = new ClosedTemplate { Key = key, Id = TemplateIds.Of(key), Slots = slots };
            _templateOf[key] = template;
            _templates.Add(template);
            // Two different templates with one identifier cannot be told apart by an entry's `use`; a slot over a list the file does not
            // hold can match nothing. Both are said, once each, as the template is met; neither stops the reading.
            if (_idOwner.TryGetValue(template.Id, out string other) && other != key)
            {
                var collision = TemplateIds.Collision(new[] { other, key });
                _problems.Add("Template collision: " + (collision.HasValue ? collision.Value.Words : $"\"{other}\" and \"{key}\" share the identifier {template.Id}."));
            }
            else _idOwner[template.Id] = key;
            foreach (var slot in slots)
                if (!_lists.ContainsKey(slot.List))
                    _problems.Add($"Template \"{key}\" names the list \"{slot.List}\", which the file does not hold: it matches nothing.");
            return true;
        }

        public ClosedTemplate TemplateOf(string key) => key != null && _templateOf.TryGetValue(key, out var t) ? t : null;

        /// <summary>Whether the line is a term (the file says so with <c>term: true</c>, nothing else does).</summary>
        public bool IsTerm(string key) => _store.TryGetValue(key ?? "", out var line) && line?.Fields != null && line.Fields.Term;

        /// <summary>The written form of an entry: <c>"0"</c> is its own translation, any other id one of its <c>forms</c>; null when the entry has no such form.</summary>
        public string FormText(string entryKey, string formId)
        {
            if (!_store.TryGetValue(entryKey ?? "", out var line) || line == null) return null;
            if (formId == "0") return line.Value;
            var forms = line.Fields?.Forms;
            if (forms == null) return null;
            foreach (var form in forms) if (form.Key == formId) return form.Value;
            return null;
        }

        /// <summary>
        /// What the template takes of the entry for the slot that reads <paramref name="list"/>: the entry's own translation when its `use` says nothing for
        /// that template (<see cref="TemplateUses.For"/>: the `T:LIST` of the slot, else the `T` of the template, else nothing), else the form named — for the
        /// agreement class given when the use is one per class. Null when the entry is not a line of the file.
        /// </summary>
        public string FormFor(string entryKey, string templateId, string list, string agreementClass = null)
        {
            if (!_store.TryGetValue(entryKey ?? "", out var line) || line == null) return null;
            var use = TemplateUses.For(line.Fields?.Use, templateId, list);
            if (!use.HasValue) return line.Value;
            string formId = use.Value.Form;
            if (formId == null && use.Value.ByClass != null && agreementClass != null)
                foreach (var byClass in use.Value.ByClass) if (byClass.Key == agreementClass) { formId = byClass.Value; break; }
            // a form id the entry does not hold is the writer's refusal (use-form-missing); read here as the entry's own text
            return formId == null ? line.Value : FormText(entryKey, formId) ?? line.Value;
        }

        /// <summary>Entries of a list joined as the list says (<see cref="ListJoin.Join"/>: what stands between them, the case of the ones after the first); empty for a list the file does not hold.</summary>
        public string Joined(string list, IReadOnlyList<string> entries)
            => _lists.TryGetValue(list ?? "", out var held) ? ListJoin.Join(entries, held.Join, held.JoinCase) : string.Empty;

        /// <summary>The agreement class the entry gives in the template; null when it gives none.</summary>
        public string ClassOf(string entryKey, string templateId)
        {
            if (!_store.TryGetValue(entryKey ?? "", out var line) || line?.Fields?.Class == null) return null;
            foreach (var given in line.Fields.Class) if (given.Key == templateId) return given.Value;
            return null;
        }
    }
}
