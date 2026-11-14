using System;
using System.Collections.Generic;
using System.Globalization;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// When a line is shown with words kept as the game wrote them, and when it is better left whole in the game's language.
    ///
    /// 🔴 The criterion is a PROPOSITION, not decided (user's call, 2026-11-14): the two candidates are measured on every
    /// recorded trace (analyse/smart-suivi-mod.md, "F1") and the one in force is the single line <see cref="KeptWords.Active"/>.
    /// </summary>
    internal static class KeptWords
    {
        internal enum Candidate
        {
            /// <summary>Everything is kept: the line is shown as composed (the prototype's behaviour; measuring only).</summary>
            Everything,
            /// <summary>What no entry knows is no more than what the file knows: a name or a number among known words stays; a sentence two thirds unknown does not.</summary>
            UnknownNotAboveKnown,
            /// <summary>No kept item holds a blank: a word, a name without spaces, a number; never a fragment of a phrase.</summary>
            NoBlankInAKeptItem,
            /// <summary>As the first, but a kept item that is one of OUR translations (the game read it back and built it into its own text) is known content: it is not a word nobody knows.</summary>
            UnknownNotAboveKnownOursKnown,
        }

        /// <summary>The criterion in force. Switching it is this line.</summary>
        internal const Candidate Active = Candidate.UnknownNotAboveKnownOursKnown;

        /// <summary>One item kept as shown: how much content (letters, digits) it holds, and whether a blank stands inside it.</summary>
        internal struct Item
        {
            public int Content;
            public bool HasBlank;
        }

        /// <summary>
        /// Whether a line composed with kept words is shown so. <paramref name="knownContent"/> is the content of the line
        /// that is NOT kept (what the file translated); a line with nothing kept is always shown.
        /// </summary>
        internal static bool Accepts(Candidate candidate, int knownContent, IReadOnlyList<Item> kept)
        {
            if (kept.Count == 0 || candidate == Candidate.Everything) return true;
            switch (candidate)
            {
                case Candidate.UnknownNotAboveKnown:
                case Candidate.UnknownNotAboveKnownOursKnown:
                    int unknown = 0;
                    foreach (var item in kept) unknown += item.Content;
                    return unknown <= knownContent;
                case Candidate.NoBlankInAKeptItem:
                    foreach (var item in kept) if (item.HasBlank) return false;
                    return true;
                default:
                    throw new ArgumentOutOfRangeException(nameof(candidate));
            }
        }
    }

    public sealed partial class DisplayMatch
    {
        private readonly ShapedMemo<(string Value, List<string> Kept)> _keepingMemo = new ShapedMemo<(string Value, List<string> Kept)>();

        /// <summary>The criterion this index judges a kept line by; the replay's measure replaces it to see every line.</summary>
        internal KeptWords.Candidate KeptCriterion
        {
            get { return _keptCriterion; }
            set { lock (_gate) { _keptCriterion = value; _keepingMemo.Clear(); } }
        }
        private KeptWords.Candidate _keptCriterion = KeptWords.Active;

        /// <summary>
        /// The line cut into known pieces with the words no entry knows kept as shown — for a text NOBODY will translate (the
        /// backend is off): "better than all Chinese", a name the game reads from a save and writes straight into a tooltip.
        /// At least one piece must be known; and the line is shown so only when <see cref="KeptWords.Accepts"/> says it reads better
        /// than the game's own — otherwise null, and the line stays whole in the game's language (it was sent all the same).
        ///
        /// 🔴 Not a rung of the ladder. A rung answers a text the file KNOWS, before the router's guards; this answers a text nobody
        /// knows, so it is asked only where the router has decided the text is the game's, settled, and would be sent
        /// (TextRouter.Unanswered): asked from the ladder it took our own output read back, and the fragments of a reveal, for
        /// unknown words.
        /// </summary>
        public string Keeping(string normalizedText, out List<string> kept, Func<string, bool> isOurs = null)
        {
            kept = new List<string>();
            if (string.IsNullOrEmpty(normalizedText)) return null;
            lock (_gate)
            {
                // a slot's text (one level down: no slot of its own composed) is not the answer the text has as a line
                string memoKey = _slotDepth == 0 ? normalizedText : "\u0003" + normalizedText;
                if (_keepingMemo.TryGet(memoKey, out var known)) { kept = known.Kept; return known.Value; }
                // a template of the whole line first, a slot keeping a word no entry knows (`Zed got a Zorvak` over
                // `[!v*0] got a [!v*1]`): the template says the order of the sentence, a composition only its pieces
                kept = new List<string>();
                string value = ByTokenNow(normalizedText, kept);
                int pieceCount = 1;
                if (value == null) value = Compose(normalizedText, true, out pieceCount, out kept);
                // a slot's text is not judged alone: the line it is a part of is
                if (value == null || pieceCount == 0 || (_slotDepth == 0 && !Reads(_keptCriterion, normalizedText, kept, isOurs))) { value = null; kept = new List<string>(); }
                _keepingMemo.Set(memoKey, (value, kept));
                return value;
            }
        }

        internal bool Reads(KeptWords.Candidate candidate, string normalizedText, List<string> kept, Func<string, bool> isOurs = null)
        {
            if (kept.Count == 0) return true;
            string flat = Flatten(normalizedText);
            int total = 0;
            for (int i = 0; i < flat.Length; i++) if (IsContent(flat, i)) total++;
            var items = new List<KeptWords.Item>(kept.Count);
            int unknown = 0;
            foreach (string word in kept)
            {
                string f = Flatten(word);
                var item = new KeptWords.Item();
                for (int i = 0; i < f.Length; i++)
                {
                    if (IsContent(f, i)) item.Content++;
                    else if (f[i] == ' ' || f[i] == '\t' || f[i] == '\n' || UnicodeInfo.CategoryOf(f[i]) == UnicodeCategory.SpaceSeparator) item.HasBlank = true;
                }
                // our own translation read back is known content, not a word nobody knows
                if (candidate == KeptWords.Candidate.UnknownNotAboveKnownOursKnown && isOurs != null && isOurs(word)) continue;
                unknown += item.Content;
                items.Add(item);
            }
            return KeptWords.Accepts(candidate, total - unknown, items);
        }
    }
}
