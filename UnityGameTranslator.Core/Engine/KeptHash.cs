using System;
using System.Threading;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// A content hash kept until its content changes.
    ///
    /// The hash walks, sorts and serialises every line, and the corner overlay asks for the sync
    /// verdict twice a second while it has something to show: on a file of 118 000 lines each
    /// answer was 200 ms of the main thread and over 100 MB allocated. It is kept against what
    /// it reads — the lines and the ancestor as OBJECTS, the lineage, the number of lines — and
    /// a count of the changes made in place, which every door that edits a line raises
    /// (<see cref="Changed"/>).
    ///
    /// ⚠ A hash kept too long is a wrong sync verdict: "up to date" over unpublished changes.
    /// A door that edits a line in place without saying so is the one way to get there; the
    /// recount every save makes says it too, so a door that forgot is caught up at its save.
    /// Pure, held by the Core.Checks.
    /// </summary>
    public sealed class KeptHash
    {
        private sealed class Kept
        {
            public int Version, Count;
            public object Lines, Ancestor;
            public string Lineage, Hash;
        }

        private Kept _kept;
        private int _version;

        /// <summary>A line was added, edited, replaced or removed in place.</summary>
        public void Changed() => Interlocked.Increment(ref _version);

        /// <summary>
        /// The hash of this content: the one kept when nothing it reads has changed, otherwise
        /// <paramref name="compute"/>'s — kept in its turn, unless it failed (null).
        /// </summary>
        public string Of(object lines, int count, object ancestor, string lineage, Func<string> compute)
        {
            // Read BEFORE computing: a change made while the hash is being computed leaves the
            // kept one behind the count, so the next question computes again.
            int version = Volatile.Read(ref _version);
            var kept = _kept;
            if (kept != null && kept.Version == version && kept.Count == count
                && ReferenceEquals(kept.Lines, lines) && ReferenceEquals(kept.Ancestor, ancestor)
                && string.Equals(kept.Lineage, lineage, StringComparison.Ordinal))
                return kept.Hash;

            string hash = compute();
            if (hash != null)
                _kept = new Kept { Version = version, Count = count, Lines = lines, Ancestor = ancestor, Lineage = lineage, Hash = hash };
            return hash;
        }
    }
}
