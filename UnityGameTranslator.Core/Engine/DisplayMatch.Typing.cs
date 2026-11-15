using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Guard "the beginning of a longer text" ========================================================
        //
        // Not a rung: it answers nothing. It says whether a text is, perhaps, only the BEGINNING of a longer
        // text the file holds, which is what a typewriter reveal shows for most of its life. Six letters into a
        // title typed letter by letter, `ECD Wo` was answered from two short entries; the game read that back and
        // typed on after it, and each next letter known alone was answered in its turn — a line of mixed scripts
        // until the last character. A rung that recognises lines must not answer a text that is still being
        // written, and only the router knows a reveal is in flight (TextRouter.TypingABeginning).
        //
        // Every key counts, translated or not: a longer text the file knows IS what may be being typed.
        // Kept sorted, so the keys that begin alike are neighbours, and fed with each key as it arrives — the
        // worker adds a line at a time while a reveal types, and sorting the whole file at each would be a hitch
        // per answer.

        private readonly List<string> _sortedKeys = new List<string>();
        private bool _sortedKeysInOrder = true;

        private void ClearTyping()
        {
            _sortedKeys.Clear();
            _sortedKeysInOrder = true;
        }

        private void EnterTyping(string key)
        {
            // A whole file is entered key by key from a dictionary: unique, and put in order once at the end. A key that
            // arrives later may already be there (a line put again), which the order itself says.
            if (!_sortedKeysInOrder) { _sortedKeys.Add(key); return; }
            int at = _sortedKeys.BinarySearch(key, StringComparer.Ordinal);
            if (at >= 0) return;
            _sortedKeys.Insert(~at, key);
        }

        /// <summary>A whole file is being entered: the keys are put in order once, when it is done, not one by one.</summary>
        private void BeginBulk() => _sortedKeysInOrder = false;

        private void EndBulk()
        {
            _sortedKeys.Sort(StringComparer.Ordinal);
            _sortedKeysInOrder = true;
        }

        /// <summary>The file holds a LONGER text that begins with this one (as normalised for the lookup).</summary>
        public bool BeginsLonger(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText)) return false;
            lock (_gate)
            {
                int at = _sortedKeys.BinarySearch(normalizedText, StringComparer.Ordinal);
                at = at >= 0 ? at + 1 : ~at;
                // ⚠ Not a key that is only this text and an empty element after it: that is the same text as a reveal ended on it
                // (TagResidue), not a longer one — held as one, a sentence the player skipped waited for its reveal to be given up
                for (; at < _sortedKeys.Count && _sortedKeys[at].StartsWith(normalizedText, StringComparison.Ordinal); at++)
                    if (TagResidue.Core(_sortedKeys[at]) != normalizedText) return true;
                return false;
            }
        }
    }
}
