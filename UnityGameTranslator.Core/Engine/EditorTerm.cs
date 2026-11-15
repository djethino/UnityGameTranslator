using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>What a note under a form is, which decides how it is drawn: a problem first, then who needs the form, then what to check.</summary>
    internal enum FormNoteKind { None, Problem, Blocked, Redo }

    /// <summary>The note under a form: its words and what kind of note it is.</summary>
    internal struct FormNote
    {
        public FormNoteKind Kind;
        public string Text;
    }

    /// <summary>
    /// The words the term zone writes in code, each the product's own (<c>common/spec/wording.json</c>, held to it by
    /// <c>LinkDisplayChecks</c>): a number or a name written into the sentence the socle gave.
    /// </summary>
    internal static class EditorTermWords
    {
        public const string TextsWillChange = "Texts that change: {count}";
        public const string ToReview = "To review: {count}";
        public const string ChangesWaiting = "Changes not applied: {count}";
        public const string FormCited = "Used in texts: {count}. Cannot be removed.";
        public const string FormInTemplate = "Used in a template. Cannot be removed.";
        public const string FormToRedo = "Based on the previous translation. Check it.";
        public const string ProblemEmptyWord = "Enter a translation.";
        public const string ProblemEmptyForm = "Fill in each form, or remove it.";
        public const string ProblemMarker = "Remove the term marker from the text.";
        public const string ProblemSlotMarker = "Remove the placeholder that is not in the source text.";
        public static string Count(string sentence, int count) => sentence.Replace("{count}", count.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// What a person is told of a placeholder lost, doubled or invented in a text she typed — the site's sentences (<c>spec/wording.json</c>,
    /// <c>placeholder.*</c>), the same in the term zone, the row of a sentence and the Failures tab. NEVER the sentences of
    /// <c>Placeholders.Accepts</c>: those are written for the model that is asked again.
    /// </summary>
    internal static class PlaceholderFaultWords
    {
        public const string SequenceMissing = "{sequence} is missing or changed. Keep it exactly as in the source text.";
        public const string Count = "{token}: found {found}, expected {expected}";
        public const string Invented = "{token} is not in the source text";

        /// <summary>One fault, in the product's words.</summary>
        public static string Say(PlaceholderFault fault)
        {
            switch (fault.Kind)
            {
                case PlaceholderFaultKind.Sequence: return SequenceMissing.Replace("{sequence}", fault.Sequence ?? string.Empty);
                case PlaceholderFaultKind.Count:
                    return Count.Replace("{token}", fault.Token ?? string.Empty)
                        .Replace("{found}", fault.Found.ToString(CultureInfo.InvariantCulture))
                        .Replace("{expected}", fault.Expected.ToString(CultureInfo.InvariantCulture));
                default: return Invented.Replace("{token}", fault.Token ?? string.Empty);
            }
        }
    }

    /// <summary>
    /// A term's window as a person works in it: the socle's draft (<see cref="TermEdit"/>) with the file it reads kept, so that what
    /// each key press asks — the problems, who needs a form, what Apply would do — is answered from what was read ONCE, when the window opened.
    /// Pure by contract (linked by Core.Checks): the world is handed in.
    ///
    /// 🔴 <b>It decides nothing.</b> What is a problem, what a form is needed by, what Apply changes and writes are <see cref="TermEdit"/>'s;
    /// this says them in the product's words (<see cref="EditorTermWords"/>) and keeps what it was asked.
    /// </summary>
    internal sealed class EditorTerm
    {
        private readonly TranslationLine _original;
        private readonly IReadOnlyList<KeyValuePair<string, TranslationLine>> _file;
        private readonly IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> _lists;
        private readonly Dictionary<string, FormBlockers> _blockers = new Dictionary<string, FormBlockers>(StringComparer.Ordinal);
        private TermEffect? _effect;

        private EditorTerm(TermDraft draft, TranslationLine original, IReadOnlyList<KeyValuePair<string, TranslationLine>> file,
                           IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> lists)
        {
            Draft = draft;
            _original = original;
            _file = file;
            _lists = lists;
        }

        /// <summary>The window as it stands.</summary>
        public TermDraft Draft { get; private set; }

        public string Key => Draft.Key;

        /// <summary>The term's window, or null when the key is no TERM of the file — no line, or a sentence — or the file is of the format 1 (a term is only a window of the format 2).</summary>
        public static EditorTerm Open(string key, LineWorld world, IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> lists)
        {
            if (string.IsNullOrEmpty(key) || world == null) return null;
            var line = world.EntryOf(key);
            if (!line.HasValue || !line.Value.Term) return null;
            var draft = TermEdit.Open(key, line, world.File().Format);
            if (!draft.HasValue) return null;

            var file = new List<KeyValuePair<string, TranslationLine>>(world.Lines.Count);
            foreach (var entry in world.Lines)
                if (entry.Value != null) file.Add(new KeyValuePair<string, TranslationLine>(entry.Key, entry.Value.ToLine()));
            return new EditorTerm(draft.Value, line.Value, file, lists ?? new KeyValuePair<string, IReadOnlyList<string>>[0]);
        }

        /// <summary>
        /// What a selection of words in a text's KEY can do (<see cref="SelectionAction.For"/>: open the term the words are, make one of
        /// them, or nothing). Null when nothing, the file is of the format 1, or it names no line of this file: a path that ends in a refusal
        /// is never offered. <paramref name="terms"/> is the file's term index, built once by the caller.
        /// </summary>
        public static SelectionChoice? ChoiceFor(string words, LineWorld world, TermIndex terms)
        {
            if (world == null) return null;
            return SelectionAction.For(words, key => world.EntryOf(key), world.File().Format, terms);
        }

        /// <summary>
        /// The window of a term that does not exist yet, from the words selected in a key. When the file already holds a line under that key it
        /// BECOMES the term (its translation proposed as the word); otherwise the key is new and the word starts as what was selected in the
        /// translation (<paramref name="selectedTranslation"/>, may be empty). Null when the selection offers no new term.
        /// </summary>
        public static EditorTerm OpenNew(string words, string selectedTranslation, LineWorld world, TermIndex terms,
                                         IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> lists)
        {
            var choice = ChoiceFor(words, world, terms);
            if (!choice.HasValue || choice.Value.Action != SelectionAction.NewTerm) return null;
            var existing = choice.Value.Existing;
            var draft = TermEdit.OpenNew(choice.Value.Key, selectedTranslation, existing);
            var original = existing ?? new TranslationLine { Value = string.Empty, Tag = "H", Term = true };

            var file = new List<KeyValuePair<string, TranslationLine>>(world.Lines.Count);
            foreach (var entry in world.Lines)
                if (entry.Value != null) file.Add(new KeyValuePair<string, TranslationLine>(entry.Key, entry.Value.ToLine()));
            return new EditorTerm(draft, original, file, lists ?? new KeyValuePair<string, IReadOnlyList<string>>[0]);
        }

        /// <summary>The term is made by this window (a key that was not one), not opened: Apply creates or turns a line into a term.</summary>
        public bool IsNew => Draft.IsNew;

        // ── What the person does ──────────────────────────────────────────────────────────────

        public void SetWord(string text) { Draft = TermEdit.SetWord(Draft, text); _effect = null; _warned = false; }

        /// <summary>
        /// The AI proposed this word. It is the word of the window like a typed one — nothing is written until Apply — and it is remembered as
        /// the proposal: a word still equal to it when written is the machine's, written <c>A</c> (<see cref="TermEdit.ProposeWord"/>).
        /// </summary>
        public void ProposeWord(string text) { Draft = TermEdit.ProposeWord(Draft, text); _effect = null; _warned = false; }

        public void SetForm(string id, string text) { Draft = TermEdit.SetForm(Draft, id, text); _effect = null; _warned = false; }

        public void AddForm() { Draft = TermEdit.AddForm(Draft); _effect = null; _warned = false; }

        /// <summary>Removes a form, unless somebody needs it (<see cref="CanRemove"/>).</summary>
        public bool RemoveForm(string id)
        {
            if (!CanRemove(id)) return false;
            Draft = TermEdit.RemoveForm(Draft, id);
            _effect = null;
            _warned = false;
            return true;
        }

        private bool _warned;

        /// <summary>
        /// Somebody leaves the window for another term. With changes nobody applied the FIRST attempt is refused (the screen says
        /// « Changes not applied: N »), the second goes through; an edit in between starts over. Nothing to lose: never refused.
        /// </summary>
        public bool RefusesToLeave()
        {
            if (Count == 0 || _warned) return false;
            _warned = true;
            return true;
        }

        // ── What the window says ──────────────────────────────────────────────────────────────

        /// <summary>The N of <c>Apply (N)</c>.</summary>
        public int Count => TermEdit.Count(Draft);

        /// <summary>Apply is offered: something changed and the file would take it.</summary>
        public bool CanApply => Count > 0 && Problem == null;

        /// <summary>Why Apply cannot write what the window holds (the socle's code), or null.</summary>
        public string Problem => TermEdit.Problem(Draft, _ => null);

        /// <summary>Who needs a written form (asked once for each form: the sentences that name it cannot change under the window).</summary>
        public FormBlockers BlockersOf(string id)
        {
            if (!_blockers.TryGetValue(id, out var blockers))
                _blockers[id] = blockers = TermEdit.Blockers(Draft, id, _file);
            return blockers;
        }

        public bool CanRemove(string id)
        {
            var blockers = BlockersOf(id);
            return blockers.Sentences.Count == 0 && !blockers.Template;
        }

        /// <summary>What Apply would do to the file, said before it is applied (the socle's <see cref="TermChanges.Impact"/> on the file as it stands).</summary>
        public TermEffect Effect
        {
            get
            {
                if (!_effect.HasValue) _effect = TermEdit.Effect(Draft, _original, _file, _lists);
                return _effect.Value;
            }
        }

        /// <summary>« Used in (N) »: how many texts use the term as the file stands — the number the site shows (<see cref="EditorEdit.UsedIn(string, IReadOnlyList{KeyValuePair{string, TranslationLine}}, IReadOnlyList{KeyValuePair{string, IReadOnlyList{string}}})"/>).</summary>
        public int UsedIn => _usedIn ?? (_usedIn = EditorEdit.UsedIn(Key, _file, _lists)).Value;

        private int? _usedIn;

        /// <summary>The effect is worked out for the window as it stands now (a key pressed makes it stale until <see cref="Settle"/>).</summary>
        public bool EffectCurrent => _effect.HasValue;

        /// <summary>Something changed and its effect is not worked out yet: the two lines say « … » in place of the number.</summary>
        public bool EffectPending => !_effect.HasValue && Count > 0;

        /// <summary>
        /// Work the effect out. It reads the whole file, so it is asked when the typing has stopped (the screen asks it when no field of the
        /// window has the focus) or after an act that is not a key — never after each letter.
        /// </summary>
        public void Settle() { if (Count > 0) _ = Effect; }

        /// <summary>« Texts that change: N » (« … » while the effect is not worked out), or null when nothing changed or no text does.</summary>
        public string TextsLine
        {
            get
            {
                if (Count == 0) return null;
                if (!_effect.HasValue) return EditorTermWords.TextsWillChange.Replace("{count}", Pending);
                return Effect.Texts > 0 ? EditorTermWords.Count(EditorTermWords.TextsWillChange, Effect.Texts) : null;
            }
        }

        /// <summary>« To review: N » (« … » while the effect is not worked out), or null when nothing changed or none is to review.</summary>
        public string ReviewLine
        {
            get
            {
                if (Count == 0) return null;
                if (!_effect.HasValue) return EditorTermWords.ToReview.Replace("{count}", Pending);
                return Effect.Review > 0 ? EditorTermWords.Count(EditorTermWords.ToReview, Effect.Review) : null;
            }
        }

        /// <summary>What stands for the number while it is being worked out.</summary>
        public const string Pending = "\u2026";

        /// <summary>What is wrong with the word, one fact for each line, or null.</summary>
        public string WordProblems()
        {
            // the word alone: a form's fault is the form's to say
            var probe = Draft;
            probe.Forms = new DraftForm[0];
            string code = TermEdit.Problem(probe, _ => null);
            switch (code)
            {
                case null: return null;
                case "empty-word": return EditorTermWords.ProblemEmptyWord;
                case "word-has-marker": return MarkerWord(Draft.Word);
                case "word-placeholders":
                    var lines = new StringBuilder();
                    foreach (var fault in Placeholders.EditFaults(Draft.Key, Draft.Word))
                    {
                        if (lines.Length > 0) lines.Append('\n');
                        lines.Append(PlaceholderFaultWords.Say(fault));
                    }
                    return lines.ToString();
                default: return null;
            }
        }

        /// <summary>The note under a form: a problem first, then who needs it, then what to check (the word changed under a form that was based on it).</summary>
        public FormNote NoteOf(string id)
        {
            foreach (var form in Draft.Forms)
            {
                if (form.Id != id) continue;
                string problem = FormProblem(form);
                if (problem != null) return new FormNote { Kind = FormNoteKind.Problem, Text = problem };
                break;
            }

            var blockers = BlockersOf(id);
            if (blockers.Sentences.Count > 0 || blockers.Template)
            {
                string cited = blockers.Sentences.Count > 0 ? EditorTermWords.Count(EditorTermWords.FormCited, blockers.Sentences.Count) : null;
                string text = cited == null ? EditorTermWords.FormInTemplate : blockers.Template ? cited + " " + EditorTermWords.FormInTemplate : cited;
                return new FormNote { Kind = FormNoteKind.Blocked, Text = text };
            }

            // what to check follows from the effect: said once it is worked out, never forced by a key
            var redo = _effect.HasValue ? _effect.Value.FormsToRedo : null;
            if (redo != null)
                foreach (string redone in redo)
                    if (redone == id) return new FormNote { Kind = FormNoteKind.Redo, Text = EditorTermWords.FormToRedo };
            return new FormNote { Kind = FormNoteKind.None, Text = null };
        }

        private string FormProblem(DraftForm form)
        {
            // the form alone, beside a word that is always acceptable (the key itself): the word's fault is the word's to say
            var probe = Draft;
            probe.Word = Draft.Key;
            probe.Forms = new[] { form };
            switch (TermEdit.Problem(probe, _ => null))
            {
                case null: return null;
                case "empty-form": return EditorTermWords.ProblemEmptyForm;
                case "form-has-marker": return MarkerWord(form.Text);
                case "form-placeholders":
                    var lines = new StringBuilder();
                    foreach (string token in Placeholders.Invented(Draft.Key, form.Text))
                    {
                        if (lines.Length > 0) lines.Append('\n');
                        lines.Append(PlaceholderFaultWords.Invented.Replace("{token}", token));
                    }
                    return lines.ToString();
                default: return null;
            }
        }

        private static string MarkerWord(string text)
            => LineMarkers.LinkNumbers(text).Count > 0 ? EditorTermWords.ProblemMarker : EditorTermWords.ProblemSlotMarker;

        /// <summary>What Apply writes — the term's own line and nothing else — or null when nothing changed.</summary>
        public TermWrite? Write() => TermEdit.Write(Draft, _original);
    }
}
