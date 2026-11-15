using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "residue" ================================================================================
        //
        // A game that uncovers a sentence by moving a tag along it ends on the sentence with an EMPTY tag after it — or, when the
        // player skips the animation, on the sentence alone. The empty tag is the animation's residue, not a word (TagResidue): a
        // line the file holds with it and the same line shown without it — or the other way round, or under another empty tag — are
        // ONE line. Nothing is guessed: the words are the same, byte for byte, once the empty elements at the edges are out.
        //
        // The keys that carry such an element, by their text without it. A key holding none is its own plain text: the store says so.

        private readonly Dictionary<string, List<string>> _byResidue = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        private void ClearResidue() => _byResidue.Clear();

        private void EnterResidue(string key)
        {
            if (!TagResidue.Split(key, out _, out string bare, out _)) return;
            if (!_byResidue.TryGetValue(bare, out var keys)) _byResidue[bare] = keys = new List<string>();
            if (!keys.Contains(key)) keys.Add(key);
        }

        /// <summary>
        /// The translation of the same words with or without the empty elements at their edges, the shown text's own edges put on it;
        /// null when the file holds no such line.
        /// </summary>
        public string ByResidue(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText)) return null;
            string head = string.Empty, tail = string.Empty, bare = normalizedText;
            if (!TagResidue.CannotHold(normalizedText)) TagResidue.Split(normalizedText, out head, out bare, out tail);

            lock (_gate)
            {
                // a text dressed with an empty element, a line of the file that is not
                if (!ReferenceEquals(bare, normalizedText) && Translated(bare, out var plain))
                    return TagResidue.Dress(TagResidue.Core(plain.ShownOrValue), head, tail);

                if (!_byResidue.TryGetValue(bare, out var keys)) return null;
                foreach (string key in keys)
                {
                    if (key == normalizedText || !Translated(key, out var entry)) continue;
                    return TagResidue.Dress(TagResidue.Core(entry.ShownOrValue), head, tail);
                }
            }
            return null;
        }
    }
}
