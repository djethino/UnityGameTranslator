using System;
using System.Collections.Generic;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The lines of this machine, as the socle's hash reads them.
    ///
    /// 🔴 **A line is hashed WITH its fields of the format 2** (<see cref="TranslationEntry.ToLine"/>).
    /// The mod used to hand the hash the words and the tag and nothing else, so a translation that
    /// held a term or a link could never match the hash the site issues for it: the verdict would
    /// have said « changed » for ever, over a file nobody had touched.
    ///
    /// ⚠ Cut out of TranslatorCore.HashTheContent so the answer can be replayed against the socle
    /// without a game (Core.Checks). The call and its catch stay in TranslatorCore.
    /// </summary>
    public static class LineHashing
    {
        /// <summary>
        /// The content hash of the game's lines: the cache's lines (a line with no tag is machine output),
        /// plus the interface lines the published copy still carries
        /// (<see cref="ModUiMigration.StillCountsAsPublished"/>), exactly as the ancestor holds them.
        /// </summary>
        public static string ContentHash(IDictionary<string, TranslationEntry> cache,
                                         IDictionary<string, TranslationEntry> ancestor, string uuid)
        {
            // ⚠ The VALUE is passed as it stands — null included — because the website keeps a null there
            // rather than emptying it.
            var lines = new List<KeyValuePair<string, TranslationLine>>(cache.Count);
            foreach (var kvp in cache)
                lines.Add(new KeyValuePair<string, TranslationLine>(kvp.Key, kvp.Value.ToLine("A")));

            if (ancestor != null)
            {
                foreach (var kvp in ancestor)
                {
                    if (!ModUiMigration.StillCountsAsPublished(kvp.Value?.Tag, cache.ContainsKey(kvp.Key)))
                        continue;
                    lines.Add(new KeyValuePair<string, TranslationLine>(kvp.Key, kvp.Value.ToLine()));
                }
            }

            return Common.ContentHash.Of(lines, uuid);
        }

        /// <summary>The same lines without the lineage, for the fingerprint of « is this still the file I copied ».</summary>
        public static string Fingerprint(IDictionary<string, TranslationEntry> cache)
        {
            var lines = new List<KeyValuePair<string, TranslationLine>>(cache.Count);
            foreach (var kvp in cache)
                lines.Add(new KeyValuePair<string, TranslationLine>(kvp.Key, kvp.Value.ToLine("A")));
            return Common.ContentHash.Of(lines, string.Empty);
        }
    }
}
