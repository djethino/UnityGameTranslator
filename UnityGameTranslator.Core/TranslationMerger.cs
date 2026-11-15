using System;
using System.Collections.Generic;
using System.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Handles 3-way merging of translation dictionaries.
    /// Supports merging local changes with remote updates from the website.
    /// </summary>
    public static class TranslationMerger
    {
        /// <summary>
        /// Where the merge says what it left out. Set by TranslatorCore at start-up: this file is pure
        /// (the checks project links it), so it cannot name the log itself. Absent = nothing said.
        /// </summary>
        public static System.Action<string> Say;

        // Helper for .NET Standard 2.0 compatibility (GetValueOrDefault not available)
        private static TValue GetOrDefault<TKey, TValue>(Dictionary<TKey, TValue> dict, TKey key)
        {
            if (dict != null && dict.TryGetValue(key, out var value))
                return value;
            return default;
        }

        /// <summary>
        /// Perform a 3-way merge between local, remote, and ancestor translations.
        /// This overload supports TranslationEntry with tags and uses priority-based conflict resolution.
        /// Priority hierarchy: H empty (0) < A (1) < V (2) < H with value (3)
        /// </summary>
        public static MergeResultWithTags MergeWithTags(
            Dictionary<string, TranslationEntry> local,
            Dictionary<string, TranslationEntry> remote,
            Dictionary<string, TranslationEntry> ancestor)
        {
            // The format of each side: what its file declared (LineSet.Format, read with the lines), or
            // the format 2 as soon as a line holds a field of it. 🔴 A plain dictionary that holds none is a file of the
            // format 1, whatever this mod READS: `TranslationFormat.Current` is what the mod reads and announces, never the
            // format of a file (read as 2, "holds no mark" would become "removed it" and a remote term would lose its mark).
            return MergeWithTags(local, remote, ancestor,
                LineSet.FormatOf(local),
                LineSet.FormatOf(remote), LineSet.FormatOf(ancestor));
        }

        /// <summary>
        /// The same merge with the three formats said. The socle's rule needs them to tell "this
        /// side holds no mark" (a file of the format 1) from "this side removed it" (a file of the format 2).
        /// </summary>
        public static MergeResultWithTags MergeWithTags(
            Dictionary<string, TranslationEntry> local,
            Dictionary<string, TranslationEntry> remote,
            Dictionary<string, TranslationEntry> ancestor,
            int localFormat, int remoteFormat, int ancestorFormat)
        {
            var result = new MergeResultWithTags
            {
                Merged = new Dictionary<string, TranslationEntry>(),
                Conflicts = new List<MergeConflictWithTags>(),
                Statistics = new MergeStatistics()
            };

            // Get all keys from all three sources
            var allKeys = new HashSet<string>();
            if (local != null) allKeys.UnionWith(local.Keys.Where(k => !Common.TranslationFileKeys.IsMetadataKey(k)));
            if (remote != null) allKeys.UnionWith(remote.Keys.Where(k => !Common.TranslationFileKeys.IsMetadataKey(k)));
            if (ancestor != null) allKeys.UnionWith(ancestor.Keys.Where(k => !Common.TranslationFileKeys.IsMetadataKey(k)));

            int interfaceLinesDropped = 0;

            // The lines this side owns, for the renumbering below: by reference, and a line REBUILT
            // from a local one (its fields settled by the merge) is still this side's.
            var ownedByLocal = new HashSet<TranslationEntry>();
            if (local != null)
                foreach (var entry in local.Values) ownedByLocal.Add(entry);

            foreach (var key in allKeys)
            {
                var localEntry = GetOrDefault(local, key);
                var remoteEntry = GetOrDefault(remote, key);
                var ancestorEntry = GetOrDefault(ancestor, key);

                // 🔴 **A merge settles lines OF THE GAME.** An interface line reaching here comes
                // from a file written before the mod's interface had one of its own, or from
                // somebody else's translation — and letting it through would put the words of our
                // own buttons under the choice of whoever wrote that file. It is dropped from the
                // result, never arbitrated, never counted.
                //
                // ⚠ Dropped from the RESULT only. The ancestor keeps whatever it holds: it is the
                // record of what the server's copy contains, and the sync verdict reads it to know
                // that a line missing here was never ours to publish (see ComputeContentHash).
                if (!Common.Merge.IsGameLine(localEntry?.Tag)
                    || !Common.Merge.IsGameLine(remoteEntry?.Tag)
                    || !Common.Merge.IsGameLine(ancestorEntry?.Tag))
                {
                    interfaceLinesDropped++;
                    continue;
                }

                var decision = ResolveKeyWithTags(key, localEntry, remoteEntry, ancestorEntry, result.Statistics,
                                                  localFormat, remoteFormat, ancestorFormat);
                if (decision.Rebuilt && decision.FromLocal) ownedByLocal.Add(decision.FinalEntry);

                if (decision.HasConflict)
                {
                    result.Conflicts.Add(new MergeConflictWithTags
                    {
                        Key = key,
                        Local = localEntry,
                        Remote = remoteEntry,
                        Ancestor = ancestorEntry,
                        Type = decision.ConflictType,
                        Suggested = decision.Verdict
                    });
                    // Default to higher priority value, or remote if same priority
                    result.Merged[key] = decision.FinalEntry ?? remoteEntry ?? localEntry ?? new TranslationEntry();
                }
                else if (decision.FinalEntry != null)
                {
                    result.Merged[key] = decision.FinalEntry;
                }
            }

            if (interfaceLinesDropped > 0)
            {
                Say?.Invoke($"[Merge] Left out {interfaceLinesDropped} interface line(s): "
                    + "the mod's own labels are not part of a game translation.");
            }

            RenumberMergedIndices(result.Merged, ownedByLocal);

            return result;
        }

        /// <summary>
        /// Resolve capture-order index collisions after a merge: both sides grew
        /// their counters independently since the fork, so different texts can
        /// carry the same index. Local entries keep their numbers; entries taken
        /// from the remote side whose index collides with a local one are
        /// renumbered after the highest index in the merged set, preserving
        /// their relative order — a conversation captured on the other device
        /// stays contiguous. Entries without an index are left for LoadCache's
        /// deterministic backfill. Safe by design: "i" is excluded from the
        /// content hash and from merge comparisons.
        /// </summary>
        private static void RenumberMergedIndices(
            Dictionary<string, TranslationEntry> merged,
            HashSet<TranslationEntry> localEntries)
        {
            if (merged == null || merged.Count == 0) return;

            // localEntries: the entries kept from the local side, by reference (Merged reuses the
            // input TranslationEntry instances, or a rebuilt one the caller registered)

            long maxIndex = 0;
            var localIndices = new HashSet<long>();
            foreach (var kvp in merged)
            {
                if (!kvp.Value.Index.HasValue) continue;
                if (kvp.Value.Index.Value > maxIndex)
                    maxIndex = kvp.Value.Index.Value;
                if (localEntries.Contains(kvp.Value))
                    localIndices.Add(kvp.Value.Index.Value);
            }

            // Remote-sourced entries colliding with a local index
            var colliding = new List<KeyValuePair<string, TranslationEntry>>();
            foreach (var kvp in merged)
            {
                if (!kvp.Value.Index.HasValue) continue;
                if (localEntries.Contains(kvp.Value)) continue;
                if (localIndices.Contains(kvp.Value.Index.Value))
                    colliding.Add(kvp);
            }
            if (colliding.Count == 0) return;

            // Preserve the remote side's own ordering (index, then key for ties)
            colliding.Sort((a, b) =>
            {
                int cmp = a.Value.Index.Value.CompareTo(b.Value.Index.Value);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });

            long next = maxIndex + 1;
            foreach (var kvp in colliding)
            {
                kvp.Value.Index = next++;
            }
        }

        /// <summary>
        /// ⚠ **The rule itself now lives in UnityGameTranslator.Common.Merge**, and this is the
        /// adapter over it. It was the mod's alone because nothing else needed it; the manager now
        /// answers the same question about the same file, and two implementations would be two
        /// truths with the last writer winning.
        ///
        /// What stays here is what cannot be shared: entries are objects the mod holds in memory
        /// and hands back BY REFERENCE — the caller's own instances, whose capture index is
        /// renumbered afterwards by identity. The shared rule speaks in values and says only what
        /// to do; picking which object embodies that answer is this method's business.
        /// </summary>
        private static KeyDecisionWithTags ResolveKeyWithTags(
            string key,
            TranslationEntry localEntry,
            TranslationEntry remoteEntry,
            TranslationEntry ancestorEntry,
            MergeStatistics stats,
            int localFormat, int remoteFormat, int ancestorFormat)
        {
            var decision = Merge.Decide(Line(localEntry), Line(remoteEntry), Line(ancestorEntry),
                                        localFormat, remoteFormat, ancestorFormat);

            switch (decision.Reason)
            {
                case MergeReason.Unchanged: stats.UnchangedCount++; break;
                case MergeReason.LocalOnly: stats.LocalOnlyCount++; break;
                case MergeReason.LocalModified: stats.LocalModifiedCount++; break;
                case MergeReason.RemoteAdded: stats.RemoteAddedCount++; break;
                case MergeReason.RemoteUpdated: stats.RemoteUpdatedCount++; break;
                case MergeReason.Deleted:
                    stats.DeletedCount++;
                    // Which side let it go: the one that no longer has it. Gone from both is no
                    // difference at all between the two.
                    if (localEntry != null) stats.DeletedThereCount++;
                    else if (remoteEntry != null) stats.DeletedHereCount++;
                    break;
                case MergeReason.Conflict: stats.ConflictCount++; break;
            }

            // ⚠ The ORIGINAL instance, never a copy built from the values: the merged dictionary
            // reuses the caller's entries, and RenumberMergedIndices tells local from remote by
            // reference. A rebuilt object would belong to neither and get renumbered wrongly.
            TranslationEntry chosen;
            switch (decision.Verdict)
            {
                case MergeVerdict.TakeLocal: chosen = localEntry; break;
                case MergeVerdict.TakeRemote: chosen = remoteEntry; break;
                default: chosen = null; break;
            }

            // 🔴 What the merged line holds of the format 2 is the socle's answer, applied as it says:
            // the fields of the side whose TEXT was not taken (FieldsFrom), the links without the
            // words they were written for gone (LinksDropped), what a person decided settled
            // element by element (MergedUnlinked, MergedLinks). Only then is a line BUILT; every
            // other line is the caller's own instance, as before.
            bool rebuilt = false;
            if (chosen != null)
            {
                var fields = chosen.Fields;
                bool settled = false;

                if (decision.FieldsFrom != MergeFieldsFrom.None)
                {
                    fields = decision.FieldsFrom == MergeFieldsFrom.Local ? localEntry?.Fields : remoteEntry?.Fields;
                    if (decision.LinksDropped && fields != null) fields = fields.WithoutLinks();
                    settled = true;
                }
                if (decision.MergedUnlinked != null)
                {
                    fields = (fields ?? LineFields.None).WithUnlinked(decision.MergedUnlinked);
                    settled = true;
                }
                if (decision.MergedLinks != null)
                {
                    fields = (fields ?? LineFields.None).WithLinks(decision.MergedLinks);
                    settled = true;
                }

                if (settled)
                {
                    if (fields != null && fields.IsEmpty) fields = null;
                    // Nothing changed against the chosen line: it stays the caller's instance.
                    if (!LineFields.Same(fields, chosen.Fields))
                    {
                        chosen = chosen.Clone();
                        chosen.Fields = fields;
                        rebuilt = true;
                    }
                }
            }

            return new KeyDecisionWithTags
            {
                FinalEntry = chosen,
                HasConflict = decision.IsConflict,
                ConflictType = Translate(decision.Conflict),
                Verdict = decision.Verdict,
                Rebuilt = rebuilt,
                FromLocal = decision.Verdict == MergeVerdict.TakeLocal,
            };
        }

        /// <summary>One entry as the shared rule sees it (words, tag and fields), or nothing when the key is absent.</summary>
        private static TranslationLine? Line(TranslationEntry entry) =>
            entry == null ? (TranslationLine?)null : entry.ToLine();

        private static ConflictType Translate(ConflictKind kind)
        {
            switch (kind)
            {
                case ConflictKind.NoAncestor: return ConflictType.NoAncestor;
                case ConflictKind.LocalModifiedRemoteDeleted: return ConflictType.LocalModifiedRemoteDeleted;
                case ConflictKind.RemoteModifiedLocalDeleted: return ConflictType.RemoteModifiedLocalDeleted;
                case ConflictKind.PersonDecisionLost: return ConflictType.PersonDecisionLost;
                default: return ConflictType.BothModified;
            }
        }

        private class KeyDecisionWithTags
        {
            public TranslationEntry FinalEntry { get; set; }
            public bool HasConflict { get; set; }
            public ConflictType ConflictType { get; set; }
            public MergeVerdict Verdict { get; set; }
            /// <summary>The line was built by this merge (its fields were settled), not handed over as it came.</summary>
            public bool Rebuilt { get; set; }
            public bool FromLocal { get; set; }
        }
    }

    /// <summary>
    /// Result of a 3-way merge with tag support
    /// </summary>
    public class MergeResultWithTags
    {
        /// <summary>
        /// The merged translation dictionary with tags
        /// </summary>
        public Dictionary<string, TranslationEntry> Merged { get; set; }

        /// <summary>
        /// List of conflicts that need resolution
        /// </summary>
        public List<MergeConflictWithTags> Conflicts { get; set; }

        /// <summary>
        /// Statistics about the merge operation
        /// </summary>
        public MergeStatistics Statistics { get; set; }

        /// <summary>
        /// Whether merge completed without conflicts
        /// </summary>
        public bool Success => Conflicts == null || Conflicts.Count == 0;

        /// <summary>
        /// Number of unresolved conflicts
        /// </summary>
        public int ConflictCount => Conflicts?.Count ?? 0;
    }

    /// <summary>
    /// A merge conflict with TranslationEntry values (includes tags)
    /// </summary>
    public class MergeConflictWithTags
    {
        public string Key { get; set; }
        public TranslationEntry Local { get; set; }
        public TranslationEntry Remote { get; set; }
        public TranslationEntry Ancestor { get; set; }
        public ConflictType Type { get; set; }

        /// <summary>
        /// The side the shared rule would show while somebody decides — what the merged set holds
        /// meanwhile, and what the merge screen pre-selects. The rule keeps the local line when it
        /// was changed here and deleted there; it shows the remote when no ancestor can say who moved.
        /// </summary>
        public MergeVerdict Suggested { get; set; }
    }

    public class MergeStatistics
    {
        /// <summary>Keys unchanged in both versions</summary>
        public int UnchangedCount { get; set; }

        /// <summary>Keys only in local (user additions)</summary>
        public int LocalOnlyCount { get; set; }

        /// <summary>Keys modified locally</summary>
        public int LocalModifiedCount { get; set; }

        /// <summary>Keys added in remote</summary>
        public int RemoteAddedCount { get; set; }

        /// <summary>Keys updated in remote (local unchanged)</summary>
        public int RemoteUpdatedCount { get; set; }

        /// <summary>Keys deleted (in sync)</summary>
        public int DeletedCount { get; set; }

        /// <summary>Of those, removed on the published side while this file still has them.</summary>
        public int DeletedThereCount { get; set; }

        /// <summary>Of those, removed from this file while the published side still has them.</summary>
        public int DeletedHereCount { get; set; }

        /// <summary>Keys with conflicts</summary>
        public int ConflictCount { get; set; }

        /// <summary>Conflicts that were resolved</summary>
        public int ResolvedCount { get; set; }

        /// <summary>Total keys in merged result</summary>
        public int TotalMergedCount =>
            UnchangedCount + LocalOnlyCount + LocalModifiedCount +
            RemoteAddedCount + RemoteUpdatedCount + ConflictCount - ResolvedCount;

        /// <summary>Get a summary string</summary>
        public string GetSummary()
        {
            var parts = new List<string>();
            if (RemoteAddedCount > 0) parts.Add($"+{RemoteAddedCount} new");
            if (RemoteUpdatedCount > 0) parts.Add($"~{RemoteUpdatedCount} updated");
            if (LocalModifiedCount > 0) parts.Add($"{LocalModifiedCount} local kept");
            if (LocalOnlyCount > 0) parts.Add($"{LocalOnlyCount} local only");
            if (DeletedCount > 0) parts.Add($"-{DeletedCount} deleted");
            if (ConflictCount > 0) parts.Add($"!{ConflictCount} conflicts");
            return parts.Count > 0 ? string.Join(", ", parts) : "No changes";
        }
    }

    public enum ConflictType
    {
        /// <summary>Both local and remote modified the same key differently</summary>
        BothModified,

        /// <summary>No ancestor available to determine who changed what</summary>
        NoAncestor,

        /// <summary>Local modified but remote deleted the key</summary>
        LocalModifiedRemoteDeleted,

        /// <summary>Remote modified but local deleted the key</summary>
        RemoteModifiedLocalDeleted,

        /// <summary>
        /// The machine rewrote the words of a sentence on which a person had set a link.
        /// The person's line is the one shown; somebody decides.
        /// </summary>
        PersonDecisionLost
    }

    public enum ConflictResolution
    {
        /// <summary>Keep the local version</summary>
        KeepLocal,

        /// <summary>Take the remote version</summary>
        TakeRemote,

        /// <summary>Keep both (mark for manual review)</summary>
        KeepBoth
    }
}
