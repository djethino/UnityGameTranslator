using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    public sealed partial class TextRouter
    {
        // === A TEXT STILL HOLDING THE GAME'S OWN TOKENS: ANSWERED ONCE THE GAME HAS HAD ITS TURN ===
        //
        // A game may write its line with tokens of its own (`*Word* ({0}): Add {1} Strength.`) and resolve them on the
        // component, reading the text back each time, all in the same frame (TextRelations.SameAfterExpansion). An
        // answer written on one of those states is what the game reads back next: the keyword is one it does not know,
        // and the player reads the asterisks for good. The proof of an expansion (TextRouter.Templates) comes with the
        // second state, one write too late for the first one — and a file answers at once, where a model answered
        // seconds later, after the proof.
        //
        // So an answer to a text that still holds such tokens is written at the next tick, and only if the component
        // still shows that text: the game has finished its frame, and either resolved its tokens (the state was one on
        // the way — nothing written, the finished line answered on its own) or not (a line that holds them as text,
        // `*sigh*`, `Add {5} Max HP.` — written then).
        //
        // 🔴 **The event that lifts the hold, and why it is not a timer.** The event is the END OF THE GAME'S FRAME: the
        // scanner's tick runs after the game's own updates, so what the component shows then is what the game has made
        // of the text this frame. Nothing counts time or frames; no duration is written anywhere. A hold does not
        // "expire": it is looked at once, at that event, and either written or dropped. It is the family of « the text
        // has finished being written » (analyse/attentes-inventaire.md, the second family): the absence of a further
        // write in the game's own frame is the signal, the same one the stabiliser reads.
        //
        // ⚠ **What is NOT covered.** (1) A game that takes SEVERAL frames to fill its tokens: each state it writes
        // replaces the hold of the component (the text no longer matches at the tick, so it is dropped, not written);
        // the state still showing at a tick is answered, unless the game was already SEEN resolving that keyword or
        // those holes here (`_resolvedWords`, `FillsHoles`, learnt from the first expansion). The first sighting of a
        // slow game is therefore not covered: the prototype did not see it either. (2) A held text whose component is
        // gone or shows another text at the tick is forgotten, never written (IsGone, GetText); a scene change and
        // `Forget(id)` drop the holds too.

        /// <summary>The known template being answered at the tick because the game left it as it is (null otherwise).</summary>
        private string _settlingTemplate;

        // the answer null: a template the game expands elsewhere, looked up only if it is still shown at the tick
        private readonly Dictionary<long, (object Component, string Text, string Answer)> _heldForTokens =
            new Dictionary<long, (object, string, string)>();

        /// <summary>
        /// Whether this answer waits for the end of the game's frame (see above): a text of the game, on a component,
        /// with tokens of the game left in it. Remembered, and indexed as ours: its write comes back through the setter.
        /// </summary>
        private bool HeldForTokens(string text, string answer, object component, long compId, bool isOwnUI)
        {
            if (isOwnUI || component == null || compId == -1 || !TextRelations.HasUnresolvedTokens(text) || SettledHere(compId, text)) return false;
            // tokens the game resolves itself: it may write a text holding them and resolve it frames later (a tooltip put
            // back to its template as it closes) — left as the game wrote it, never answered; the finished line is
            // answered when it comes
            if (LeftToTheGame(compId, text)) return true;
            _heldForTokens[compId] = (component, text, answer);
            _host.Readback.Index(text, answer, isOwnUI, _host.NormalizeNumbers);
            return true;
        }

        /// <summary>
        /// The proof that a text was a state on the way: the next text on the SAME component is that text expanded
        /// (TextRelations.SameAfterExpansion). The reveal saw it only for a text it was following; a game resolving its
        /// tokens in one frame writes each state at once — the first state was answered (here, held), the second sent.
        /// Proved, the skeleton is refused at the queue, the store and the lookup, as the reveal's proof is.
        /// </summary>
        private void NoteExpansion(long compId, string text)
        {
            var state = StateFor(compId);
            string before = state.LastWithTokens;
            if (before != null && before != text && TextRelations.SameAfterExpansion(before, text))
            {
                ForgetTemplate(before);
                // what this step resolved: the words it took out of their asterisks, the holes it filled here
                var left = TextRelations.StarWords(text);
                foreach (var word in TextRelations.StarWords(before))
                    if (!left.Contains(word)) _resolvedWords.Add(word);
                if (TextRelations.HolesLeft(text) < TextRelations.HolesLeft(before)) state.FillsHoles = true;
            }
            state.LastWithTokens = TextRelations.HasUnresolvedTokens(text) ? text : null;
        }

        /// <summary>The words between asterisks the game has been seen to resolve (dressed), wherever it was. A fact about the game: kept across scenes.</summary>
        private readonly HashSet<string> _resolvedWords = new HashSet<string>(System.StringComparer.Ordinal);

        /// <summary>
        /// Whether a text still holds a token the game resolves itself: a word it has dressed somewhere, or a hole where
        /// it has filled holes on this component. The game reads the component back at each step, so an answer written
        /// over such a text is what it resolves next — its keyword no longer there, the asterisks stayed on screen. A word
        /// it never resolves (shown with its asterisks even once the numbers are in) and a hole on a component where it
        /// fills none are text, answered.
        /// </summary>
        private bool LeftToTheGame(long compId, string text)
        {
            if (_resolvedWords.Count > 0)
                foreach (var word in TextRelations.StarWords(text))
                    if (_resolvedWords.Contains(word)) return true;
            return compId != -1 && PeekState(compId)?.FillsHoles == true && TextRelations.HolesLeft(text) > 0;
        }

        /// <summary>
        /// This text was left as it is here at the end of a frame already: written again (a game that rewrites its
        /// label every frame), it is answered at once — held each time, it would lose to the game's next write.
        /// Never a text whose tokens the game resolves itself (LeftToTheGame).
        /// </summary>
        private bool SettledHere(long compId, string text) => compId != -1 && PeekState(compId)?.SettledTokens == text && !LeftToTheGame(compId, text);

        /// <summary>
        /// Once per tick, at the end of the game's frame: each answer held for its tokens written where the component
        /// still shows the text it answers. The holds are all spent here, written or dropped — none is kept for later.
        /// </summary>
        public void SettleTokenTexts()
        {
            if (_heldForTokens.Count == 0) return;
            var held = new List<(object Component, string Text, string Answer)>(_heldForTokens.Values);
            _heldForTokens.Clear();
            foreach (var h in held)
            {
                if (_host.IsGone(h.Component) || _host.GetText(h.Component) != h.Text) continue;
                string answer = h.Answer;
                if (answer == null)
                {
                    // a known template still shown as it is: not one the game expands here — answered now, never sent
                    _settlingTemplate = h.Text;
                    try { answer = TranslateSingle(h.Text, h.Component, isOwnUI: false, skipTypewriting: true, skipQueueing: true); }
                    finally { _settlingTemplate = null; }
                    if (answer == h.Text) continue;
                    _host.Readback.Index(h.Text, answer, false, _host.NormalizeNumbers);
                }
                _host.CountTranslated();
                long id = _host.IdOf(h.Component);
                if (id != -1) StateFor(id).SettledTokens = h.Text;
                _host.Showing(answer, h.Component);
                _host.Write(h.Component, answer);
            }
        }
    }
}
