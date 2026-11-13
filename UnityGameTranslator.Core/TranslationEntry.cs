namespace UnityGameTranslator.Core
{
    /// <summary>
    /// A translation entry with value and tag.
    /// JSON format: {"v": "value", "t": "A/H/V", "i": 123}
    ///
    /// ⚠ **In its own file, and it must stay pure.** It moved out of TranslatorCore.cs so that the
    /// checks project can link the file mechanics that handle it — that file references UnityEngine,
    /// so anything reachable from a check has to live outside it. A `using UnityEngine` here stops
    /// tests/UnityGameTranslator.Core.Checks from compiling, which is the alarm, not an accident.
    /// </summary>
    public class TranslationEntry
    {
        /// <summary>The translated value</summary>
        public string Value { get; set; } = "";

        /// <summary>
        /// Tag indicating the source of this translation.
        /// A = AI generated, H = Human, V = AI Validated by human,
        /// S = Skipped (wrong source language), M = Mod UI.
        /// Null defaults to A.
        /// </summary>
        public string Tag { get; set; } = "A";

        /// <summary>
        /// Capture-order index "i": monotonic number assigned when the text is
        /// first captured, used by the web editors to sort entries in the order
        /// they appeared in-game. Presentation metadata ONLY — excluded from the
        /// content hash (mod and website), ignored by merge comparisons, and
        /// absent on entries written by older mod versions.
        /// </summary>
        public long? Index { get; set; }

        /// <summary>
        /// The fields of the format 2 this line holds (term mark, written forms, uses, classes,
        /// oracle, links, refused entries), or NULL for an ordinary line — which is every line of
        /// a file of the format 1, and costs nothing: no allocation, no conversion on the path a
        /// text takes to the screen.
        ///
        /// 🔴 A line is ONE thing: its words and its fields never part (a link means something for
        /// its words alone). Whoever copies a line copies this too (<see cref="Clone"/>), whoever
        /// reads one fills it and whoever writes one writes it — all three in
        /// Engine/TranslationFileEntries. The object is immutable: a change puts a new one here.
        /// </summary>
        ///
        /// ⚠ Setting it is an in-place edit of a line, like setting <see cref="Value"/>: whoever does it
        /// on a line the cache holds says so (TranslatorCore.ContentChanged), or the kept content
        /// hash (Engine/KeptHash) goes on answering for the line as it was.
        public LineFields Fields { get; set; }

        /// <summary>
        /// What this sentence SHOWS when it cites terms (<c>[!g*N]</c>), worked out by
        /// <see cref="LinkIndex"/> when something changes — or NULL, which is every line of a file of
        /// the format 1 and every line that cites nothing.
        ///
        /// 🔴 **Derived, so never written anywhere**: not into a file, a request, a hash or a copy
        /// (<see cref="Clone"/> does not carry it). <see cref="Value"/> is what the file holds and what
        /// travels; this is what the player reads. **LinkIndex is its only writer** — a check reads the
        /// source for any other assignment.
        /// </summary>
        public string ShownText { get; internal set; }

        /// <summary>What the player reads for this line: the resolved sentence, else its words.</summary>
        public string ShownOrValue => ShownText ?? Value;

        /// <summary>
        /// A copy of this line, fields included. The ONLY way to copy one: a hand-built
        /// <c>new TranslationEntry { Value, Tag, Index }</c> is how fields were lost at six places.
        /// </summary>
        /// <param name="keepIndex">False for the ancestor, which has never carried the capture order.</param>
        public TranslationEntry Clone(bool keepIndex = true)
        {
            return new TranslationEntry
            {
                Value = Value,
                Tag = Tag,
                Index = keepIndex ? Index : null,
                Fields = Fields,
            };
        }

        /// <summary>
        /// This line as the socle's rules see it (merge, hash). <paramref name="tagWhenNone"/> is what
        /// a line with no tag stands for: the cache's lines are machine output, the ancestor's are
        /// hashed as the file holds them.
        /// </summary>
        public Common.TranslationLine ToLine(string tagWhenNone = null)
        {
            var line = new Common.TranslationLine(Value, Tag ?? tagWhenNone);
            Fields?.PutOn(ref line);
            return line;
        }

        /// <summary>
        /// Do two lines say the same: the words, the tag, and — only when one of them holds any —
        /// the fields of the format 2. The one answer the counts of local changes ask.
        /// </summary>
        public static bool Same(TranslationEntry a, TranslationEntry b)
        {
            if (a.Value != b.Value || a.Tag != b.Tag) return false;
            if (a.Fields == null && b.Fields == null) return true;
            return LineFields.Same(a.Fields, b.Fields);
        }

        /// <summary>True if this is a Skipped or Mod UI entry (immutable tags)</summary>
        public bool IsImmutableTag => Tag == "S" || Tag == "M";

        /// <summary>True if Value is null or empty</summary>
        public bool IsEmpty => string.IsNullOrEmpty(Value);

        /// <summary>True if this is a Human-tagged empty entry (capture-only placeholder)</summary>
        public bool IsHumanEmpty => Tag == "H" && IsEmpty;

        /// <summary>
        /// Get the priority of this entry for merge conflict resolution.
        /// Higher priority wins: H empty (0) &lt; A (1) &lt; V (2) &lt; H with value (3) &lt; S/M (99)
        /// S and M are immutable and should never be replaced.
        ///
        /// ⚠ The ladder itself lives in <see cref="UnityGameTranslator.Common.Merge.PriorityOf"/>.
        /// It decides who wins a merge with nobody asked, and the manager settles the same lines
        /// from outside a running game — two tables would be two answers about one file.
        /// </summary>
        public int Priority => Common.Merge.PriorityOf(Tag, Value);

        /// <summary>
        /// Create a new TranslationEntry from a string value (defaults to AI tag).
        /// </summary>
        public static TranslationEntry FromValue(string value, string tag = "A")
        {
            return new TranslationEntry { Value = value ?? "", Tag = tag ?? "A" };
        }

        /// <summary>
        /// Check if this entry can replace another entry based on tag hierarchy.
        /// S and M tags are immutable and cannot be replaced.
        /// </summary>
        public bool CanReplace(TranslationEntry other)
        {
            if (other == null) return true;
            // Cannot replace immutable tags (S/M) regardless of priority
            if (other.IsImmutableTag) return false;
            return Priority > other.Priority;
        }

        public override string ToString() => $"{Value} [{Tag}]";
    }
}
