using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Which letters a dynamic TextMesh Pro font must be ASKED for when its copy (the one that carries the game's lines) is given the letters a
    /// text needs (<c>FontManager.EnsureLinesLetters</c>). Pure: the font itself stays TMP's.
    ///
    /// 🔴 A letter the source font already holds must never be asked again: TMP's own adding (<c>TryAddCharacterInternal</c>) of some versions
    /// does not look first and throws on the second insertion of a code, which stopped the whole call — and the letters of that call, already
    /// marked as seen, were never entered in the copy afterwards.
    /// </summary>
    internal static class LinesLetters
    {
        /// <summary>
        /// The letters of <paramref name="wanted"/> to ask the source for: those the copy does not hold yet and the source does not hold either,
        /// each once, in the order given. A letter only the copy lacks is not asked — it is entered from what the source already has.
        /// </summary>
        public static List<uint> ToAsk(IEnumerable<uint> wanted, Func<uint, bool> copyHolds, Func<uint, bool> sourceHolds)
        {
            if (wanted == null) throw new ArgumentNullException(nameof(wanted));
            if (copyHolds == null) throw new ArgumentNullException(nameof(copyHolds));
            if (sourceHolds == null) throw new ArgumentNullException(nameof(sourceHolds));
            var asked = new List<uint>();
            var seen = new HashSet<uint>();
            foreach (uint code in wanted)
            {
                if (!seen.Add(code) || copyHolds(code) || sourceHolds(code)) continue;
                asked.Add(code);
            }
            return asked;
        }
    }
}
