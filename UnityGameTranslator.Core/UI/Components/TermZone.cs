using System;
using System.Collections.Generic;
using System.Globalization;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.UI.Components
{
    /// <summary>
    /// The term zone: a term's word and its written forms, beside the sentence that cites it — to the RIGHT of it, never over it (the part
    /// <c>screens/parts/term-zone.json</c>, instantiated into the host an editing screen leaves for it). EDITABLE: what is a problem, who
    /// needs a form, what Apply changes and writes is the socle's (<see cref="TermEdit"/>, held by <see cref="EditorTerm"/>); this draws it
    /// and answers the acts.
    ///
    /// 🔴 <b>One act writes</b>: <c>Apply (N)</c>. A key pressed, a form added or removed only changes the window; Cancel closes it and leaves
    /// the file as it was (decided with <c>feedback_ui_apply_only</c>: a choice not applied does not survive).
    ///
    /// The zone never decides where it stands or how wide the window is: the screen that holds it does (it opens the zone, widens
    /// itself or hides the sentence's list when the canvas has no room, and goes back when the zone says <c>closeTerm</c>).
    /// </summary>
    internal sealed class TermZone
    {
        private static readonly ScreenDocument Part = ScreenDocument.FromEmbedded("parts/term-zone");

        /// <summary>One form of the window, drawn: the row an instance of <c>FormEditRow</c> made.</summary>
        private sealed class FormRow
        {
            public string Id;
            public BuiltScreen Built;
            public FieldHandle Input;
            public ButtonHandle Remove;
            public LabelHandle Note;
        }

        private BuiltScreen _zone;
        private Host _forms;
        private FieldHandle _word;
        private ButtonHandle _apply;
        private LabelHandle _formsCaption, _gone, _wordProblems, _texts, _review, _problem, _waiting, _translateReason;
        private ButtonHandle _translate;
        // The key the AI was asked about from this zone and has not answered yet; what the last answer said when it was not a word to keep
        private string _asked, _answerNote;
        private Host _hostOfZone;
        private Action _close;
        private Action<string> _applied;
        private HelpZone _help;
        private EditorTerm _term;
        private readonly List<FormRow> _rows = new List<FormRow>();
        private bool _drawing;

        /// <summary>The term shown now; null when the zone is closed.</summary>
        public string Open { get; private set; }

        /// <summary>The window holds a change nobody has applied: closing it loses that.</summary>
        public bool Changed => _term != null && _term.Count > 0;

        /// <summary>The zone, built once into the host, hidden until a term is shown.</summary>
        /// <param name="close">The zone says <c>closeTerm</c>: Cancel, or Apply once it has written.</param>
        /// <param name="applied">Told the key of the term, once its line is written (the sentences that cite it show its new words).</param>
        /// <param name="help">The help bar of the screen that hosts the zone: a part declares none, so what hovering the AI button says is written from here.</param>
        public void CreateUI(Host parent, Action close, Action<string> applied, HelpZone help)
        {
            _help = help;
            _hostOfZone = parent;
            _close = close;
            _applied = applied;
            _zone = ScreenBuilder.Part(Part, "Zone", parent, ActOf);
            _forms = _zone.Host("FormsHost");
            _formsCaption = _zone.Label("FormsCaption");
            _gone = _zone.Label("ZoneGone");
            _word = _zone.Field("WordInput");
            _apply = _zone.Button("ApplyBtn");
            _wordProblems = _zone.Label("WordProblems");
            _texts = _zone.Label("TextsLine");
            _review = _zone.Label("ReviewLine");
            _problem = _zone.Label("ZoneProblem");
            _waiting = _zone.Label("WaitingLine");
            _translate = _zone.Button("TranslateBtn");
            _translateReason = _zone.Label("TranslateReason");
            // Every screen that can ask the AI hears every answer and keeps only the one it asked for (the event is static)
            TranslatorCore.OnRetranslateFinished += (key, value, outcome) => TranslatorUIManager.RunOnMainThread(() => Answered(key, value, outcome));
            _word.Changed += text => { if (!_drawing && _term != null) { _term.SetWord(text); _waiting.Visible = false; Refresh(); } };
            parent.Visible = false;
        }

        private Action ActOf(string act)
        {
            switch (act)
            {
                case "closeTerm": return () => _close?.Invoke();
                case "addForm": return AddForm;
                case "applyTerm": return Apply;
                case "translateWord": return AskAi;
                default: return null;
            }
        }

        /// <summary>
        /// Show a term, read now from the file. A key that is no term any more (the window is null) says so, and offers nothing.
        /// </summary>
        public void Show(string key, EditorTerm term)
        {
            Open = key;
            _waiting.Visible = false;
            _answerNote = null;
            _term = term;
            _gone.Visible = term == null;
            _zone.Say("zoneKey", key ?? string.Empty);
            _zone.Say("zoneUsed", term != null ? term.UsedIn.ToString(CultureInfo.InvariantCulture) : "0");
            _drawing = true;
            try { _word.Text = term != null ? term.Draft.Word : string.Empty; }
            finally { _drawing = false; }
            _word.Enabled = term != null;
            RedrawForms();
            Refresh();
            _hostOfZone.Visible = true;
        }

        /// <summary>Close it: hidden, no term kept, nothing written.</summary>
        public void Hide()
        {
            Open = null;
            _waiting.Visible = false;
            _term = null;
            _hostOfZone.Visible = false;
        }

        /// <summary>
        /// Somebody leaves this term for another one while it holds changes nobody applied: the FIRST attempt says so and changes nothing; the
        /// second goes through (the site's gesture, <c>editor.gestures_waiting</c>). <c>Cancel</c> is the act that says « abandon » and never asks.
        /// Answers true when the attempt is to be refused now.
        /// </summary>
        public bool HoldsChangesForNow()
        {
            if (_term == null || !_term.RefusesToLeave()) return false;
            _zone.Say("waitingLine", EditorTermWords.Count(EditorTermWords.ChangesWaiting, _term.Count));
            _waiting.Visible = true;
            return true;
        }

        // ── What the person does ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Ask the AI for another word. The door is the one every <c>Retranslate (AI)</c> uses, with its guards, and it PROPOSES: nothing of the file is
        /// touched, the answer comes to <see cref="Answered"/> and is the word of the window until Apply.
        /// </summary>
        private void AskAi()
        {
            if (_term == null || Open == null) return;
            _answerNote = null;
            if (!TranslatorCore.RemoveTranslationForRetranslate(Open, storeResult: false))
            {
                _answerNote = AiAsk.CouldNotAsk;
                Refresh();
                return;
            }
            _asked = Open;
            Refresh();
        }

        /// <summary>An answer to a retranslation, on the main thread. Only the one this zone asked for, and only while that term is still shown.</summary>
        private void Answered(string key, string value, RetranslateOutcome outcome)
        {
            if (_asked == null || !string.Equals(_asked, key, StringComparison.Ordinal)) return;
            _asked = null;
            if (_term == null || !string.Equals(Open, key, StringComparison.Ordinal))
            {
                TranslatorCore.LogInfo("[Retranslate] Answer arrived after its term was closed — proposal discarded");
                return;
            }
            if (outcome == RetranslateOutcome.Replaced && value != null)
            {
                _answerNote = null;
                _term.ProposeWord(value);
                _drawing = true;
                try { _word.Text = value; }
                finally { _drawing = false; }
                _waiting.Visible = false;
            }
            else _answerNote = outcome == RetranslateOutcome.Unchanged ? AiAsk.SameAgain : AiAsk.NothingCame;
            Refresh();
        }

        private void AddForm()
        {
            if (_term == null) return;
            _term.AddForm();
            _waiting.Visible = false;
            RedrawForms();
            _term.Settle();
            Refresh();
        }

        private void RemoveForm(string id)
        {
            if (_term == null || !_term.RemoveForm(id)) return;
            _waiting.Visible = false;
            RedrawForms();
            _term.Settle();
            Refresh();
        }

        private void Apply()
        {
            if (_term == null || !_term.CanApply) return;
            var write = _term.Write();
            if (!write.HasValue) return;
            var saved = TranslatorCore.SaveTermFromEditor(write.Value);
            if (saved.NotSaved != null)
            {
                _zone.Say("zoneProblem", saved.NotSaved);
                _problem.Visible = true;
                return;
            }
            _applied?.Invoke(write.Value.Key);
            _close?.Invoke();
        }

        // ── What the window says ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Asked every frame the zone is shown. What a key press changes is said at once (the problems, the notes, <c>Apply (N)</c>); what it DOES
        /// to the file reads the whole file, so its two lines say « … » while a field has the caret and are worked out the moment none has
        /// (the typing stopped: the caret left, or Apply or an act was pressed). A state that changed, not a delay.
        /// </summary>
        public void Tick()
        {
            if (_term == null || !_term.EffectPending) return;
            if (_word.Focused) return;
            foreach (var row in _rows) if (row.Input.Focused) return;
            _term.Settle();
            Refresh();
        }

        /// <summary>The rows of the forms: one for each, made again only when a form is added or removed (never while one is typed in).</summary>
        private void RedrawForms()
        {
            _forms.Clear();
            _rows.Clear();
            bool any = _term != null && _term.Draft.Forms.Count > 0;
            if (any)
                foreach (var form in _term.Draft.Forms)
                {
                    string id = form.Id;
                    var row = new FormRow { Id = id };
                    row.Built = _zone.Instantiate("FormEditRow", _forms, act => act == "removeForm" ? (Action)(() => RemoveForm(id)) : null);
                    row.Input = row.Built.Field("FormInput");
                    row.Remove = row.Built.Button("RemoveBtn");
                    row.Note = row.Built.Label("FormNote");
                    row.Built.Say("formId", id);
                    _drawing = true;
                    try { row.Input.Text = form.Text; }
                    finally { _drawing = false; }
                    row.Input.Changed += text => { if (!_drawing && _term != null) { _term.SetForm(id, text); _waiting.Visible = false; Refresh(); } };
                    // a form somebody needs has no button that cannot succeed
                    row.Remove.Visible = _term.CanRemove(id);
                    _rows.Add(row);
                }
            _formsCaption.Visible = true;
            _forms.Visible = any;
        }

        /// <summary>Say again what the window holds: the problems, the notes, what Apply does. Asked after each key — the window answers from what it kept.</summary>
        private void Refresh()
        {
            _problem.Visible = false;
            UpdateTranslate();
            if (_term == null)
            {
                _wordProblems.Visible = false; _texts.Visible = false; _review.Visible = false;
                _apply.Enabled = false;
                _apply.Label = "Apply";
                return;
            }

            string word = _term.WordProblems();
            _zone.Say("wordProblems", word ?? string.Empty);
            _wordProblems.Visible = word != null;

            foreach (var row in _rows)
            {
                var note = _term.NoteOf(row.Id);
                row.Built.Say("formNote", note.Text ?? string.Empty);
                row.Note.Visible = note.Text != null;
                row.Note.Tone = note.Kind == FormNoteKind.Problem ? Tone.Error : note.Kind == FormNoteKind.Blocked ? Tone.Warning : Tone.Info;
            }

            string texts = _term.TextsLine, review = _term.ReviewLine;
            _zone.Say("textsLine", texts ?? string.Empty);
            _texts.Visible = texts != null;
            _zone.Say("reviewLine", review ?? string.Empty);
            _review.Visible = review != null;
            _zone.Say("zoneProblem", string.Empty);

            // Apply (N): N is what changed; with nothing to apply it is a greyed « Apply », never a number
            int changes = _term.Count;
            _apply.Enabled = _term.CanApply;
            _apply.Label = changes > 0 ? $"Apply ({changes})" : "Apply";
        }

        /// <summary>
        /// The button that asks the AI for the word: greyed WITH its reason when the door would refuse (the one decision, <see cref="AiAsk"/>),
        /// greyed while an answer is on its way, and the line under it says what the last answer came to when it was not a word to keep.
        /// </summary>
        private void UpdateTranslate()
        {
            _translate.Visible = _term != null;
            if (_term == null) { _translateReason.Visible = false; return; }
            var why = TranslatorCore.WhyNotAsk(Open, isOwnUI: false, needsAnswer: true, explicitRequest: true);
            bool pending = string.Equals(_asked, Open, StringComparison.Ordinal);
            _translate.Enabled = why == AiRefusal.None && !pending;
            string line = pending ? AiAsk.Asking : AiAsk.Say(why, TranslatorCore.LanguageConflict) ?? _answerNote;
            _zone.Say("translateReason", line ?? string.Empty);
            _help?.Describe(_translate, AiAsk.Say(why, TranslatorCore.LanguageConflict) ?? AiAsk.AskedForTerm);
            _translateReason.Visible = line != null;
        }

        /// <summary>
        /// The width the zone wants to show its longest line whole: the widest of the word and the forms, each with the room around it that the
        /// layout gave it (measured on what is on screen, never a constant), never under the document's own floor. 0 for the floor alone —
        /// the zone is not laid out yet, which the screen answers by keeping the floor.
        /// </summary>
        public float WantedWidth()
        {
            float zone = _zone.Root != null ? _zone.Root.Width : 0f;
            if (zone <= 0f) return 0f;
            float wanted = 0f;
            // each field wants its words plus what ITS row spends beside it (a form's number and button, the card's own padding)
            void Take(FieldHandle field)
            {
                float inner = field.Width;
                if (inner <= 0f) return;
                wanted = Math.Max(wanted, field.ContentWidth + (zone - inner));
            }
            Take(_word);
            foreach (var row in _rows) Take(row.Input);
            return wanted;
        }
    }
}
