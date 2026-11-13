using System.Collections.Generic;
using System.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The lines of one translation file, and the FORMAT that file was written in.
    ///
    /// 🔴 **A merge cannot be told apart from a deletion without it.** A side of the format 1 holds
    /// no field of the format 2 and says nothing about them (a branch written before its Main grew
    /// a mark must not erase one by not having it); a side of the format 2 that holds none for a
    /// line REMOVED them. The lines alone cannot say which — the file does, in its
    /// <c>_engine_version</c> — so the format travels with the lines it describes
    /// (<see cref="Merge.Decide(TranslationLine?, TranslationLine?, TranslationLine?, int, int, int)"/>).
    ///
    /// ⚠ A <see cref="Dictionary{TKey,TValue}"/> on purpose: every caller that holds "the lines" keeps
    /// its type. A plain dictionary (a copy, a snapshot) has no declared format, and
    /// <see cref="FormatOf"/> reads it off what it holds: a line with fields can only be of the
    /// format 2.
    /// </summary>
    public sealed class LineSet : Dictionary<string, TranslationEntry>
    {
        /// <summary>The format the file declared (<see cref="TranslationFormat.OfFile"/>); 1 when it said nothing.</summary>
        public int Format { get; set; } = 1;

        public LineSet() { }

        public LineSet(IDictionary<string, TranslationEntry> lines, int format = 1) : base(lines)
        {
            Format = format;
        }

        /// <summary>
        /// The format a set of lines is of: what it declares, or 2 as soon as one line holds a
        /// field of the format 2 — and <paramref name="whenPlain"/> for a plain dictionary that holds none.
        /// </summary>
        public static int FormatOf(IDictionary<string, TranslationEntry> lines, int whenPlain = 1)
        {
            if (lines == null) return whenPlain;
            int declared = lines is LineSet set ? set.Format : whenPlain;
            if (declared >= 2) return declared;
            foreach (var line in lines.Values)
                if (line?.Fields != null) return 2;
            return declared;
        }

        /// <summary>A copy of the lines — every line cloned (fields included) — keeping the format.</summary>
        public static LineSet Copy(IDictionary<string, TranslationEntry> lines, bool keepIndex, int format)
        {
            var copy = new LineSet { Format = format };
            foreach (var kvp in lines)
            {
                if (TranslationFileKeys.IsMetadataKey(kvp.Key) || kvp.Value == null) continue;
                copy[kvp.Key] = kvp.Value.Clone(keepIndex);
            }
            return copy;
        }
    }
}
