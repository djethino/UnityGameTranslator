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
    internal enum PillKind { Passage, Place }

    /// <summary>One pill under the field: a passage that IS a link, or a place a term the source cites is written without one.</summary>
    internal sealed class EditorPill
    {
        public PillKind Kind;
        /// <summary>The passage's index in the preview, or the place's in <see cref="EditorEdit.Places"/>.</summary>
        public int Index;
        public string Text;
        /// <summary>The state in the site's word (<c>spec/wording.json</c> <c>edit.line_*</c>).</summary>
        public string Tip;
        public BadgeTone Tone;
    }

    /// <summary>A term the source cites that the sentence has no link to, and where the translation writes it (if it does).</summary>
    internal sealed class EditorPlace
    {
        public string Term;
        /// <summary>Where the words stand in the clear text; -1 when it is written nowhere, or refused.</summary>
        public int Start = -1, Length;
        public string State;
    }

    internal static class EditorEdit
    {
        // The five states of a place, in the site's words — held to spec/wording.json (edit.line_linked to edit.line_refused) by a check.
        public const string LinkedWord = "Linked", FoundWord = "Found", SeveralWord = "Found several times", NotFoundWord = "Not found", RefusedWord = "Not this term";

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

        /// <summary>
        /// The terms the SOURCE cites that the sentence does not link, and where the translation writes each (<see cref="LinkFinding.Cites"/>, then
        /// <see cref="LinkFinding.WrittenAmong"/> with the passages already taken left alone): one place for each place found, one entry for a term
        /// written nowhere (Not found) or refused by the line (<c>unlinked</c>: Not this term). A link is known, never guessed: a place is only
        /// PROPOSED, and becomes a link by a person's act.
        /// </summary>
        public static List<EditorPlace> Places(LineEdit edit, TermIndex terms, LineWorld world)
        {
            var result = new List<EditorPlace>();
            if (terms == null || terms.Count == 0 || string.IsNullOrEmpty(edit.Key)) return result;
            var preview = Preview(edit, world);
            var linked = new HashSet<string>(StringComparer.Ordinal);
            var claimed = new List<KeyValuePair<int, int>>();
            foreach (var passage in preview.Passages)
            {
                if (passage.Term != null) linked.Add(passage.Term);
                claimed.Add(new KeyValuePair<int, int>(passage.View.Start, passage.View.Start + passage.View.Length));
            }
            var refused = edit.Held?.Unlinked;
            var cited = new List<string>();
            foreach (var place in LinkFinding.Cites(terms, edit.Key, null))
                if (!cited.Contains(place.Key)) cited.Add(place.Key);

            var writings = new Dictionary<string, IReadOnlyList<LinkFinding.LinkWriting>>(StringComparer.Ordinal);
            foreach (string key in cited)
            {
                var line = world.EntryOf(key);
                if (line.HasValue) writings[key] = LinkFinding.WritingsOf(line.Value);
            }
            foreach (string key in cited)
            {
                if (linked.Contains(key) || !writings.ContainsKey(key)) continue;
                if (refused != null && System.Linq.Enumerable.Contains(refused, key)) { result.Add(new EditorPlace { Term = key, State = RefusedWord }); continue; }
                var others = new List<LinkFinding.OtherTerm>();
                foreach (var other in writings) if (other.Key != key) others.Add(new LinkFinding.OtherTerm { Key = other.Key, Writings = other.Value });
                var found = LinkFinding.WrittenAmong(preview.Text, key, writings[key], others, claimed);
                if (found.Count == 0) { result.Add(new EditorPlace { Term = key, State = NotFoundWord }); continue; }
                foreach (var place in found)
                    result.Add(new EditorPlace { Term = key, Start = place.Start, Length = place.End - place.Start, State = found.Count == 1 ? FoundWord : SeveralWord });
            }
            return result;
        }

        /// <summary>The pills of a row, in reading order: the links first, then the places proposed. The one pressed is lit.</summary>
        public static List<EditorPill> Pills(LinePreview preview, IReadOnlyList<EditorPlace> places, int selectedPassage, int selectedPlace)
        {
            var pills = new List<EditorPill>();
            foreach (var passage in preview.Passages)
            {
                string words = Words(preview, passage);
                pills.Add(new EditorPill
                {
                    Kind = PillKind.Passage, Index = passage.Index, Text = string.IsNullOrEmpty(words) ? passage.Term ?? "?" : Cut(words), Tip = LinkedWord,
                    Tone = passage.Index == selectedPassage ? BadgeTone.Good : passage.View.Pending ? BadgeTone.Attention : BadgeTone.Plain,
                });
            }
            for (int i = 0; i < places.Count; i++)
            {
                var place = places[i];
                string words = place.Start >= 0 ? preview.Text.Substring(place.Start, place.Length) : place.Term;
                pills.Add(new EditorPill
                {
                    Kind = PillKind.Place, Index = i, Text = Cut(words), Tip = place.State,
                    Tone = i == selectedPlace ? BadgeTone.Good : place.Start >= 0 ? BadgeTone.Notice : BadgeTone.Quiet,
                });
            }
            return pills;
        }

        private static string Cut(string words) => words.Length > 24 ? words.Substring(0, 23) + "…" : words;

        /// <summary><c>Link to term</c> on a place: the words there become a passage of that term (their writing known by the socle's reading).</summary>
        public static LineAct LinkPlace(LineEdit edit, EditorPlace place, LineWorld world)
            => LineEditing.LinkSelection(edit, place.Start, place.Length, place.Term, null, world.EntryOf, world.UpperFirst, world.LowerFirst);

        public static LineAct Unlink(LineEdit edit, int passage, LineWorld world)
            => LineEditing.Unlink(edit, passage, world.EntryOf, world.UpperFirst, world.LowerFirst);
    }
}
