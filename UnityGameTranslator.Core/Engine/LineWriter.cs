using System;
using System.Collections.Generic;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>What a writer needs of the file it writes into — handed in, so the rules run without a game.</summary>
    public sealed class LineWorld
    {
        /// <summary>The game's lines as they stand.</summary>
        public IDictionary<string, TranslationEntry> Lines;

        /// <summary>Does the file's <c>_lists</c> hold a list of that name?</summary>
        public Func<string, bool> HasList = _ => false;

        /// <summary>Does the file hold the game's lists (what stamps it as the format 2 whatever its lines hold)?</summary>
        public bool HoldsGameLists;

        /// <summary>The case of the first letter of a text (the socle's, <see cref="Casing"/>).</summary>
        public Func<string, string> UpperFirst = Casing.UpperFirst;
        public Func<string, string> LowerFirst = Casing.LowerFirst;

        /// <summary>The file as <see cref="LineEditing"/> reads it: its format by what it CONTAINS (<see cref="TranslationFormat.OfContent"/>) and its lists.</summary>
        internal LineFile File()
        {
            IEnumerable<TranslationLine> Held()
            {
                foreach (var entry in Lines.Values)
                    if (entry != null && entry.Fields != null) yield return entry.ToLine();
            }
            return new LineFile { Format = TranslationFormat.OfContent(HoldsGameLists, Held()), HasList = HasList };
        }

        internal TranslationLine? EntryOf(string key)
            => key != null && Lines.TryGetValue(key, out var entry) && entry != null ? entry.ToLine() : (TranslationLine?)null;
    }

    /// <summary>What a writer gave: the line to put in the file, or why not.</summary>
    public sealed class LineWriting
    {
        /// <summary>The words the line must now hold (what the file stores, markers included).</summary>
        public string Value;

        /// <summary>The fields of the format 2 it must now hold; null when none.</summary>
        public LineFields Fields;

        /// <summary>Nothing differs from what the line was: nothing is to be written.</summary>
        public bool Changed;

        /// <summary>A question to answer BEFORE anything is written (Correct and Finish only); the editor asks it, answers it on <see cref="Edit"/> and finishes again.</summary>
        public EditQuestion? Question;

        /// <summary>
        /// With a question: the edit, settled, that the editor KEEPS between its calls — the words typed and every answer already given stay in it, so two
        /// questions in a row are two answers, never the first one asked again (<see cref="LineWriter.Answer"/>, <see cref="LineWriter.Finish"/>).
        /// </summary>
        public LineEdit? Edit;

        /// <summary>The tag the person's writing takes (<see cref="LineEditing.TagAfterPerson"/>: H, except M and S which stay). A tag she chose by hand is the caller's, and wins.</summary>
        public string Tag;

        /// <summary>Why the line may not be written (a <see cref="LineWrites"/> code or an editing code), null when it may.</summary>
        public string Refused;
        public string RefusedWords;

        /// <summary>The terms whose written forms grew (their key, their new fields): other lines of the file, changed by this writing.</summary>
        public List<KeyValuePair<string, LineFields>> Terms = new List<KeyValuePair<string, LineFields>>();

        /// <summary>Links a person had set whose exact words were not found once in the new text (Retranslated): lost, and said.</summary>
        public IReadOnlyList<LineLink> LinksLost = new LineLink[0];
    }

    /// <summary>
    /// THE place a line is rebuilt when somebody — a person or the machine — rewrote its words, so that no door builds a
    /// line by hand or edits its text in place and leaves its fields behind (sixteen places did, before: analyse/smart-suivi-mod.md).
    ///
    /// 🔴 **The rules are the socle's, and only called here**: <see cref="LinkEditing"/> for a person's correction (the
    /// text in clear, one change, the question about words that are no known writing), <see cref="LinkFinding"/> for the
    /// machine (a link is known, never guessed: found once, in the sentence's own source), <see cref="LineWrites"/> for what
    /// any writer owes the file. Nothing here decides what a link or a term IS.
    ///
    /// ⚠ **A line of the format 1 goes through as the same string.** No field, no marker, no question: <see cref="Correct"/>
    /// answers the text it was given, and <see cref="LineWrites"/> asks nothing of a file written in the format 1.
    ///
    /// ⚠ **It does not show anything and never asks anybody.** The panel that holds the state, draws the colour and asks the
    /// question is a later tranche (analyse/smart-suivi-mod.md); until it exists, a correction that needs an answer is
    /// REFUSED with <see cref="NeedsAnswer"/> rather than guessed.
    ///
    /// Pure by contract (linked by Core.Checks).
    /// </summary>
    public static class LineWriter
    {
        /// <summary>The correction changed words nobody has said what they are: the person must answer first.</summary>
        public const string NeedsAnswer = "needs-answer";

        // ── A person's correction ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Open a sentence for a person to correct. The editor KEEPS the <see cref="LineEdit"/> that comes back (typing with
        /// <see cref="LineEditing.Type"/>, answering with <see cref="Answer"/>) and asks <see cref="Finish"/> when she saves.
        /// </summary>
        public static LineEdit Open(string key, TranslationEntry current, LineWorld world)
            => LineEditing.Open(key, current?.ToLine(), null, world.File().Format, world.EntryOf, world.UpperFirst, world.LowerFirst);

        /// <summary>The answer to the question the last <see cref="Finish"/> asked; finish again after it.</summary>
        public static LineEdit Answer(LineEdit edit, EditAnswer choice, LineWorld world)
            => LineEditing.Answer(edit, choice, world.EntryOf, world.UpperFirst, world.LowerFirst);

        /// <summary>
        /// A person corrected a sentence in ONE call, with no editor to ask her anything: <paramref name="clearText"/> is what she SAW and left
        /// (each link replaced by the words it reads — never a marker). A question comes back in <see cref="LineWriting.Question"/> with the
        /// edit to keep; the line is untouched.
        /// </summary>
        /// <param name="current">The line as it stands, or null when there is none.</param>
        public static LineWriting Correct(string key, TranslationEntry current, string clearText, LineWorld world)
            => Finish(LineEditing.Type(Open(key, current, world), clearText), world);

        /// <summary>
        /// Saving what a person typed. <see cref="LineEditing.Finish"/> decides — nothing changed, a text that cannot be saved, a question, a refusal
        /// of the file, or the lines to write (the sentence first, then each term that gained a written form) — and this says it in the writer's words.
        /// A line of the format 1 goes through as the same string: no field, no marker, no question.
        /// </summary>
        public static LineWriting Finish(LineEdit edit, LineWorld world)
        {
            var done = LineEditing.Finish(edit, world.File(), world.EntryOf, world.UpperFirst, world.LowerFirst);
            var held = edit.Held;
            string tag = LineEditing.TagAfterPerson(held?.Tag);
            var writing = new LineWriting { Value = edit.Text, Changed = true, Tag = tag, Fields = held.HasValue ? LineFields.Of(held.Value) : null };
            switch (done.Kind)
            {
                case LineFinishKind.Nothing:
                    writing.Value = held?.Value ?? string.Empty;
                    // the words are the same: on a line of the format 1 only a tag she changes is a change (a machine's line she saves as hers); a sentence with links writes nothing
                    writing.Changed = held.HasValue && !held.Value.HasFormat2Fields && held.Value.Tag != tag;
                    break;
                case LineFinishKind.Problem:
                    writing.Refused = done.Code;
                    writing.RefusedWords = $"The text of \"{edit.Key}\" cannot be saved as it stands ({done.Code}).";
                    break;
                case LineFinishKind.Question:
                    writing.Question = done.Question;
                    writing.Edit = done.Edit;
                    writing.Refused = NeedsAnswer;
                    writing.RefusedWords = $"Words of \"{edit.Key}\" that are a link to \"{done.Question.Value.Entry}\" were changed: say whether the new words are another writing of that term for all texts, or only here.";
                    break;
                case LineFinishKind.Refused:
                    writing.Refused = done.Code;
                    writing.RefusedWords = done.Words;
                    break;
                default:
                    var sentence = done.Lines[0].Line;
                    writing.Value = sentence.Value;
                    writing.Fields = LineFields.Of(sentence);
                    writing.Tag = sentence.Tag;
                    for (int i = 1; i < done.Lines.Count; i++) writing.Terms.Add(new KeyValuePair<string, LineFields>(done.Lines[i].Key, LineFields.Of(done.Lines[i].Line)));
                    break;
            }
            return writing;
        }

        // ── The machine retranslated a line ─────────────────────────────────────────────────────

        /// <summary>
        /// The machine wrote another translation of a sentence (a retranslation taken, a model's reply): the words are the model's, and
        /// what the line held beside them stays — its term data (mark, forms, uses, classes, oracle), the refused entries, and
        /// the links a person set whose exact words are found ONCE in the new text. The machine finds the others itself, in the
        /// text, from what the SOURCE cites (a link is known, never guessed); a person's link not found again is lost and named.
        /// <paramref name="previous"/> null: the FIRST translation of a line the game just showed — the same finding, nothing to keep.
        /// </summary>
        public static LineWriting Retranslated(string key, TranslationEntry previous, string newText, TermIndex terms, LineWorld world)
        {
            var writing = new LineWriting { Value = newText, Fields = previous?.Fields, Changed = true };

            // Nothing of the format 2 on the line and no term in the file, nothing to find: the text is the model's, as it was. A line with
            // no field in a file that HAS terms — a new line the game just showed, a line captured before the file had terms — gets the links
            // its source cites (analyse/smart-optimisation-conception.md §4.1: the file must not lose its links between two Manager passes).
            if ((previous == null || previous.Fields == null) && (terms == null || terms.Count == 0))
                return Check(key, writing, "A", previous, world, byMachine: true);

            var found = LinkFinding.Find(terms, newText, key, previous?.ToLine());
            if (found.Problem != null)
            {
                writing.Refused = found.Problem;
                writing.RefusedWords = $"The reply for \"{key}\" holds a link marker and cannot be taken as clear text.";
                return writing;
            }

            writing.Value = found.V;
            writing.Fields = (previous?.Fields ?? LineFields.None).WithLinks(found.Links != null && found.Links.Count > 0 ? found.Links : null);
            if (writing.Fields.IsEmpty) writing.Fields = null;
            writing.LinksLost = found.NotFound;
            return Check(key, writing, "A", previous, world, byMachine: true);
        }

        // ── A person edited a term ──────────────────────────────────────────────────────────────

        /// <summary>
        /// What <c>Apply</c> of a term's window writes (<see cref="TermEdit.Write"/>): the term's own line, its word and forms as the window holds them, its
        /// other fields untouched — and nothing else (the sentences read the term through their link). The file asks of it what it asks of any writer
        /// (<see cref="LineWrites"/>), on the file as it will be.
        /// </summary>
        public static LineWriting Term(TermWrite write, LineWorld world)
        {
            world.Lines.TryGetValue(write.Key, out var previous);
            var writing = new LineWriting { Value = write.Value, Fields = LineFields.Of(write.Line), Changed = true, Tag = write.Tag };
            return Check(write.Key, writing, write.Tag, previous, world, byMachine: false);
        }

        /// <summary>
        /// Put a writing into the file's lines — the ONE place a correction lands, so a check can replay it on a format 1 file and see
        /// that it does what the in-place edit did: the same instance kept (the content hash, the readback and the router hold lines
        /// by reference), the tag set, a capture order given only to a line that has none, a line that does not exist created.
        /// </summary>
        /// <param name="nextIndex">The capture order to give a line that has none (the caller's counter).</param>
        /// <returns>The keys of the terms whose line grew: what reads them must be told.</returns>
        public static List<string> Apply(IDictionary<string, TranslationEntry> lines, string key, LineWriting writing, string tag, Func<long> nextIndex)
        {
            if (lines.TryGetValue(key, out var existing))
            {
                existing.Value = writing.Value;
                existing.Fields = writing.Fields;
                existing.Tag = tag;
                // Editing never changes the capture order; only entries that somehow have no index yet get one.
                if (!existing.Index.HasValue) existing.Index = nextIndex();
            }
            else
            {
                lines[key] = new TranslationEntry { Value = writing.Value, Tag = tag, Fields = writing.Fields, Index = nextIndex() };
            }
            List<string> grown = null;
            foreach (var term in writing.Terms)
            {
                lines[term.Key].Fields = term.Value;
                (grown ?? (grown = new List<string>())).Add(term.Key);
            }
            return grown ?? new List<string>();
        }

        // ── What any writer owes the file ───────────────────────────────────────────────────────

        // ⚠ Kept for <see cref="Retranslated"/> ALONE: the machine's path is not a conversation with a person, so it does not go through
        // LineEditing (which opens, types, asks and finishes). A person's correction asks the same of the file by LineEditing.Finish; both end
        // in the socle's `LineWrites.Refusal`, and nothing here copies one of its rules (the format is `TranslationFormat.OfContent`, the
        // socle's too).

        private static LineWriting Check(string key, LineWriting writing, string tag, TranslationEntry previous, LineWorld world, bool byMachine)
        {
            var candidate = new TranslationLine(writing.Value, tag);
            writing.Fields?.PutOn(ref candidate);

            // The file as it will be: this line, and the terms that grew.
            int format = FileFormat(world, candidate);
            Func<string, TranslationLine?> entryOf = k =>
            {
                if (k == key) return candidate;
                foreach (var term in writing.Terms)
                    if (term.Key == k)
                    {
                        var line = world.Lines.TryGetValue(k, out var existing) ? existing.ToLine() : new TranslationLine(null, "A");
                        term.Value.PutOn(ref line);
                        return line;
                    }
                return world.EntryOf(k);
            };

            TranslationLine? was = previous?.ToLine();
            var refusal = LineWrites.Refusal(key, candidate, format, entryOf, world.HasList, byMachine, was);
            if (refusal.HasValue)
            {
                writing.Refused = refusal.Value.Code;
                writing.RefusedWords = refusal.Value.Words;
            }
            return writing;
        }

        /// <summary>The format the file will be written in with this line in it: that of what it CONTAINS (<see cref="TranslationFormat.OfContent"/>).</summary>
        private static int FileFormat(LineWorld world, TranslationLine line)
        {
            IEnumerable<TranslationLine> Held()
            {
                if (line.HasFormat2Fields) yield return line;
                foreach (var entry in world.Lines.Values)
                    if (entry.Fields != null) yield return entry.ToLine();
            }
            return TranslationFormat.OfContent(world.HoldsGameLists, Held());
        }
    }
}
