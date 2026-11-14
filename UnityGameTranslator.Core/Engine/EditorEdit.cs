using System;
using System.Collections.Generic;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>What the term zone shows of a term: its words, its written forms, how many sentences cite it (read only).</summary>
    internal sealed class TermView
    {
        public string Key;
        /// <summary>False when the key is no line of the file any more: the zone says so.</summary>
        public bool Exists;
        public string Word;
        public IReadOnlyList<KeyValuePair<string, string>> Forms;
        public int UsedIn;
    }

    /// <summary>
    /// What an editor row asks of the conversation of a sentence that holds links (<see cref="LineEditing"/>), said once for the
    /// panels that draw it: the preview in colour, what each passage reads, whether the links differ from the file's, the act on a
    /// passage. Pure by contract (linked by Core.Checks): the world it reads is handed in.
    /// </summary>
    internal static class EditorEdit
    {
        public static LinePreview Preview(LineEdit edit, LineWorld world)
            => LineEditing.Preview(edit, world.EntryOf, world.UpperFirst, world.LowerFirst);

        /// <summary>
        /// Whether what the row holds differs from the file: the words, or a link (an <c>Unlink</c> changes no word), or a question
        /// that waits for an answer. Judged against the state at opening, as <see cref="LineEditing.Finish"/> does.
        /// </summary>
        public static bool Changed(LineEdit edit, LineWorld world)
        {
            var outcome = LinkEditing.Resume(edit.Original, edit.State, world.EntryOf, world.UpperFirst, world.LowerFirst);
            return outcome.Changed || outcome.Question.HasValue;
        }

        /// <summary>The words of a passage as the clear text shows them.</summary>
        public static string Words(LinePreview preview, LinePassage passage)
        {
            int start = passage.View.Start, length = passage.View.Length;
            if (string.IsNullOrEmpty(preview.Text) || start < 0 || length <= 0 || start + length > preview.Text.Length) return string.Empty;
            return preview.Text.Substring(start, length);
        }

        /// <summary>
        /// The clear sentence with the words of each passage in colour, the game's markup out (<see cref="PassagePreview"/>). The colour is the
        /// caller's (a theme is not an engine's): one per passage.
        /// </summary>
        public static string Coloured(LinePreview preview, Func<LinePassage, string> colourOf)
        {
            var passages = new List<PreviewPassage>();
            foreach (var passage in preview.Passages)
            {
                if (passage.View.Length <= 0) continue;
                passages.Add(new PreviewPassage { Start = passage.View.Start, Length = passage.View.Length, Color = colourOf(passage) });
            }
            return PassagePreview.Render(preview.Text, passages);
        }

        /// <summary>
        /// How many texts USE a term — the same number as the site's « Used in (N) »: the sentences whose links name it AND the templates that
        /// take it from a list (the socle's rule, <see cref="TermChanges.Impact"/>), never a count of ours.
        /// </summary>
        public static int UsedIn(string termKey, IEnumerable<KeyValuePair<string, TranslationEntry>> file,
                                 IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> lists)
        {
            var lines = new List<KeyValuePair<string, TranslationLine>>();
            TranslationLine? held = null;
            foreach (var entry in file)
            {
                if (entry.Value == null) continue;
                var line = entry.Value.ToLine();
                lines.Add(new KeyValuePair<string, TranslationLine>(entry.Key, line));
                if (entry.Key == termKey) held = line;
            }
            if (!held.HasValue) return 0;
            return TermChanges.Impact(termKey, lines, lists, held).Uses.Count;
        }

        public static LineAct Unlink(LineEdit edit, int passage, LineWorld world)
            => LineEditing.Unlink(edit, passage, world.EntryOf, world.UpperFirst, world.LowerFirst);
    }
}
