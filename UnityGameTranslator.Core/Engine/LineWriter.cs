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

        /// <summary>A question to answer BEFORE anything is written (Correct only); the editor asks it and calls again with the answer.</summary>
        public EditQuestion? Question;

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

        // ── A person's correction ────────────────────────────────────────────────────────────────

        /// <summary>
        /// A person corrected a sentence: <paramref name="clearText"/> is what she SAW and left (each link replaced by the words
        /// it reads — never a marker). The line is rebuilt from it: <c>v</c> with its markers renumbered, the links, the forms
        /// to add to terms, the refused entries.
        /// </summary>
        /// <param name="current">The line as it stands, or null when there is none.</param>
        /// <param name="answer">The answer to the question about changed words, when the editor has asked it (a second call); null on the first.</param>
        public static LineWriting Correct(string key, TranslationEntry current, string clearText, string tag, LineWorld world, EditAnswer? answer = null)
        {
            var writing = new LineWriting { Value = clearText, Fields = current?.Fields, Changed = true };

            // A line with nothing of the format 2 and no marker in its words: the string goes through as it is.
            bool plain = (current == null || current.Fields == null)
                         && (current == null || current.Value == null || current.Value.IndexOf("[!g*", StringComparison.Ordinal) < 0);
            if (plain)
            {
                writing.Changed = current == null || current.Value != clearText || current.Tag != tag;
                return Check(key, writing, tag, current, world, byMachine: false);
            }

            var before = current.ToLine();
            int format = FileFormat(world, before);
            var original = LinkEditing.Show(before, format, world.EntryOf, world.UpperFirst, world.LowerFirst);
            var edited = LinkEditing.Step(original, clearText);

            var outcome = LinkEditing.Resume(original, edited, world.EntryOf, world.UpperFirst, world.LowerFirst);
            if (outcome.Question.HasValue)
            {
                if (!answer.HasValue)
                {
                    writing.Question = outcome.Question;
                    writing.Refused = NeedsAnswer;
                    writing.RefusedWords = $"Words of \"{key}\" that are a link to \"{outcome.Question.Value.Entry}\" were changed: say whether the new words are another writing of that term for all texts, or for this text only.";
                    return writing;
                }
                edited = LinkEditing.Answer(edited, outcome.Question.Value, answer.Value, world.EntryOf, world.UpperFirst, world.LowerFirst);
                outcome = LinkEditing.Resume(original, edited, world.EntryOf, world.UpperFirst, world.LowerFirst);
                if (outcome.Question.HasValue)
                {
                    // Another group of words asks as well: the editor asks again, one question at a time.
                    writing.Question = outcome.Question;
                    writing.Refused = NeedsAnswer;
                    writing.RefusedWords = $"Words of \"{key}\" that are a link to \"{outcome.Question.Value.Entry}\" were changed: say whether the new words are another writing of that term for all texts, or for this text only.";
                    return writing;
                }
            }

            if (outcome.Problem != null)
            {
                writing.Refused = outcome.Problem;
                writing.RefusedWords = $"The text of \"{key}\" cannot be saved as it stands ({outcome.Problem}).";
                return writing;
            }
            if (!outcome.Changed)
            {
                writing.Changed = false;
                writing.Value = current.Value;
                return writing;
            }

            writing.Value = outcome.V;
            writing.Fields = (current.Fields ?? LineFields.None).WithLinks(outcome.Links).WithUnlinked(outcome.Unlinked);
            if (writing.Fields.IsEmpty) writing.Fields = null;

            // The forms a person added to a term: the term's line grows, and what reads it must say so.
            var grown = new Dictionary<string, LineFields>(StringComparer.Ordinal);
            if (outcome.NewForms != null)
                foreach (var form in outcome.NewForms)
                {
                    if (!world.Lines.TryGetValue(form.Entry, out var term)) continue;
                    var fields = grown.TryGetValue(form.Entry, out var already) ? already : (term.Fields ?? LineFields.None);
                    grown[form.Entry] = fields.WithForm(form.Id, form.Text);
                }
            foreach (var kv in grown) writing.Terms.Add(kv);

            return Check(key, writing, tag, current, world, byMachine: false);
        }

        // ── The machine retranslated a line ─────────────────────────────────────────────────────

        /// <summary>
        /// The machine wrote another translation of a sentence (a retranslation taken, a model's reply): the words are the model's, and
        /// what the line held beside them stays — its term data (mark, forms, uses, classes, oracle), the refused entries, and
        /// the links a person set whose exact words are found ONCE in the new text. The machine finds the others itself, in the
        /// text, from what the SOURCE cites (a link is known, never guessed); a person's link not found again is lost and named.
        /// </summary>
        public static LineWriting Retranslated(string key, TranslationEntry previous, string newText, TermIndex terms, LineWorld world)
        {
            var writing = new LineWriting { Value = newText, Fields = previous?.Fields, Changed = true };

            // Nothing of the format 2 on the line, nothing to find: the text is the model's, as it was.
            if (previous == null || previous.Fields == null) return Check(key, writing, "A", previous, world, byMachine: true);

            var found = LinkFinding.Find(terms, newText, key, previous.ToLine());
            if (found.Problem != null)
            {
                writing.Refused = found.Problem;
                writing.RefusedWords = $"The reply for \"{key}\" holds a link marker and cannot be taken as clear text.";
                return writing;
            }

            writing.Value = found.V;
            writing.Fields = previous.Fields.WithLinks(found.Links);
            if (writing.Fields.IsEmpty) writing.Fields = null;
            writing.LinksLost = found.NotFound;
            return Check(key, writing, "A", previous, world, byMachine: true);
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
