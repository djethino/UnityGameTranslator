using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The rungs of the ladder AFTER the exact, normalised and trimmed ones: the ways a GAME shows a
    /// line of the file that are not the way the file writes it. One rung per partial file
    /// (<c>DisplayMatch.Case.cs</c>, <c>.LineBreak.cs</c>…), one shared set of indexes of the file's keys here.
    ///
    /// 🔴 **A rung RECOGNISES a unit; it never decides what to do with an unknown one.** It answers
    /// with the translation of a line the file already holds, or with nothing. What becomes of a text
    /// no rung knows (queued, composed, kept as shown) is the router's, after its guards
    /// (analyse/poc-affichage-integration-routeur.md): a rung that answered before the guards would
    /// see our own output read back and the fragments of a reveal.
    ///
    /// ⚠ **The game's side only.** The mod's own interface is never asked of these: its labels are
    /// ours, written in the form we wrote them.
    ///
    /// 🔴 **Indexed by EVENT, never searched, never rebuilt on a count.** The indexes are made once when
    /// a store is first met (<see cref="Rebuild"/>), then told each key that arrives (<see cref="Added"/>)
    /// by the doors that put a line in the file — the same ones that tell <see cref="LinkIndex"/>. A
    /// lookup is a table read. A line that goes or changes its words keeps its key, so the index stays
    /// as it is and <see cref="Translated"/> asks the store whether the line is still usable.
    ///
    /// Pure by contract (linked by Core.Checks): the store in, an answer out. The rungs are written in
    /// the mod's form from the proof of concept's, and held by its measures (routing/cases.json, the
    /// replays of real traces kept in prototypes/).
    /// </summary>
    public sealed partial class DisplayMatch
    {
        private readonly IDictionary<string, TranslationEntry> _store;
        private readonly object _gate = new object();

        public DisplayMatch(IDictionary<string, TranslationEntry> store) : this(store, null) { }

        /// <summary>
        /// A store met with the lists its file holds (the format 2): the indexes are made ONCE, with them — made first without and again with, a file
        /// of 100 000 lines would pay for its indexes twice.
        /// </summary>
        internal DisplayMatch(IDictionary<string, TranslationEntry> store, Newtonsoft.Json.Linq.JToken lists)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            if (lists != null) _formatTwo = new FormatTwoIndex(_store, lists);
            Rebuild();
        }

        /// <summary>One set of indexes per store (the game's), kept as long as the store lives.</summary>
        private static readonly ConditionalWeakTable<IDictionary<string, TranslationEntry>, DisplayMatch> ByStore =
            new ConditionalWeakTable<IDictionary<string, TranslationEntry>, DisplayMatch>();

        /// <summary>The indexes of a store, made at the first ask.</summary>
        public static DisplayMatch For(IDictionary<string, TranslationEntry> store)
            => store == null ? null : ByStore.GetValue(store, s => new DisplayMatch(s));

        /// <summary>
        /// The indexes of a store just loaded, with the lists of its file (null for a file of the format 1: exactly <see cref="For(IDictionary{string, TranslationEntry})"/>).
        /// A store whose indexes were already made — something asked before the load said so — takes them with <see cref="UseFormatTwo"/>.
        /// </summary>
        internal static DisplayMatch For(IDictionary<string, TranslationEntry> store, Newtonsoft.Json.Linq.JToken lists)
        {
            if (store == null) return null;
            var display = ByStore.GetValue(store, s => new DisplayMatch(s, lists));
            if (lists != null && display.FormatTwo == null) display.UseFormatTwo(lists);
            return display;
        }

        /// <summary>
        /// The store's lines were replaced as a whole (a file loaded, a merge's result put in): every index is
        /// made again from what it holds. Said by the doors that do that, never by a lookup.
        /// </summary>
        public void Rebuild()
        {
            lock (_gate)
            {
                // A copy of the keys: the worker adds lines while this walks, under the cache's lock the caller holds.
                var keys = new List<string>(_store.Keys);
                ForgetLists(keys);
                ClearIndexes();
                BeginBulk();
                foreach (string key in keys) Enter(key);
                EndBulk();
                BuildTemplateIndex();
            }
        }

        /// <summary>A line was added to the store (or put there again): its key enters the indexes.</summary>
        public void Added(string key)
        {
            if (key == null) return;
            lock (_gate) { EntryArrived(key); Enter(key); }
        }

        /// <summary>A line of the file that is usable: it holds a translation, and is not one the game must keep as it is.</summary>
        private static bool Usable(TranslationEntry entry) => entry != null && !entry.IsEmpty && entry.Tag != "S";

        /// <summary>A line of the file that is usable and really differs from its own key — what a rung may answer with.</summary>
        private bool Translated(string key, out TranslationEntry entry)
            => _store.TryGetValue(key, out entry) && Usable(entry) && entry.Value != key;

        // One line per rung that keeps an index of its own: the rung's file holds what it keeps.
        private void ClearIndexes()
        {
            ClearCase();
            ClearLineBreak();
            ClearMarkup();
            ClearResidue();
            ClearComposed();
            ClearTyping();
            ClearRedress();
            ClearExpansion();
            ClearTemplates();
        }

        private void Enter(string key)
        {
            // the key's tags lifted, once: the markup rung and the composition both ask (the socle's Extract builds a list and a text)
            List<string> tags = null; string lifted = null;
            if (key.IndexOf('<') >= 0) lifted = Markup.Extract(key, out tags);
            EnterCase(key);
            EnterLineBreak(key);
            EnterMarkup(key, lifted, tags);
            EnterResidue(key);
            EnterComposed(key, tags);
            EnterTyping(key);
            EnterRedress(key);
            EnterExpansion(key);
            EnterTemplate(key);
        }
    }
}
