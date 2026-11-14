using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    public sealed partial class TextRouter
    {
        /// <summary>
        /// Decides what happens to one incoming text: an assembly in parts, a reveal in flight,
        /// something already translated — or an ordinary line to send.
        ///
        /// 🔴 **Split out of the setter prefix so it is not welded to the font work.** Those two
        /// were tressed together in one ~500-line method, so reusing the routing meant dragging the
        /// whole font pipeline with it — and every text framework added since simply copied the
        /// one line it could (the call to the lookup) and inherited none of this. That is why
        /// procedural text, input mirrors and the already-written check existed for TMP, UI.Text
        /// and TextMesh alone.
        ///
        /// ⚠ The player's typing is the caller's to rule out first (it reads the engine's input
        /// fields); it hands the component over to <see cref="ForgetTyped"/> when it does.
        /// </summary>
        public RouteOutcome Route(object comp, long compId, bool isOwnUI, ref string textValue)
        {
            // Own UI (UI-specific translation prompt) — computed once near the top.
            string preTranslateText = textValue;

            // 🔴 === A LAYOUT PASS: the game places its own line breaks — leave it alone ===
            // A game that cannot rely on its text component to wrap (a legacy TextMesh has no
            // wrapping at all) writes the whole text, then rebuilds it from its first word, word
            // by word, reading the component back and breaking the line where it overflows.
            // Its input is what the component HOLDS — so if the whole was translated, the game
            // lays out the translation itself, with its own measure: exactly what its developer
            // meant. Every step of that pass is the start of a text we already decided about.
            // Routed like new text, each word was translated and sent on its own, and the game
            // built on our mixture ("sewage into le rivière à night"). Recorded in a game on
            // 2026-09-26; analyse/banc-routage-texte.md, "remise en page".
            //
            // ⚠ First, before every early answer below: the whole the pass starts from may be
            // one of them (our translation written back by the game), and a pass is recognised
            // from what the component holds and the frame it was written in — not from what the
            // branches below happened to record.
            bool writtenThisFrame = false;   // a previous write of this component in this frame
            if (compId != -1)
            {
                var written = StateFor(compId);
                writtenThisFrame = written.WriteFrame == _host.Frame;
                written.WriteFrame = _host.Frame;
                if (FollowLayoutPass(written, comp, compId, textValue, writtenThisFrame)) return RouteOutcome.Translated;
                // A line of a text the game laid out on another component (TextRouter.Spread).
                if (FollowSpreadLine(comp, compId, ref textValue)) return RouteOutcome.Translated;
            }
            if (_layoutResults.TryGetValue(textValue, out string laidOutSource))
            {
                // The game redraws its layout of a text: once that text has a translation, the
                // translation goes up in its place, wrapped the way the game wraps (TextRouter.Fit)
                // — otherwise every redraw would put the source back over it.
                string wrapped = compId != -1 && PeekState(compId)?.LastLayoutSource == laidOutSource
                    ? WrapTranslationOf(comp, compId, laidOutSource, null) : null;
                if (wrapped != null) textValue = wrapped;
                return RouteOutcome.Translated;
            }

            // Check concat assembled cache: if this exact text was already assembled
            // by the concat system, apply the cached translation immediately.
            // This prevents scanner refresh from re-queuing assembled texts.
            bool concatCacheHit = false;
            string concatCached;
            if (_concatAssembledCache.TryGetValue(textValue, out concatCached))
            {
                // CN text matched → apply FR translation, skip all translate logic
                textValue = concatCached;
                concatCacheHit = true;

                // 🔴 A page we assembled, written again whole in its source language: this
                // component now shows it, and the next part the game appends builds on it. Left
                // unrecorded, the append met a component still following an older text and went on
                // top of the English — a page every piece of which was in the file stayed in
                // English until the model answered (capture, 2026-09-26).
                if (compId != -1 && _assembledSources.Contains(preTranslateText))
                    FollowAssembledPage(compId, preTranslateText, concatCached);
            }
            else if (_concatTranslatedValues.Contains(textValue)
                     || (_host.Readback.PresentedLogical(textValue) is string shownLogical
                         && _concatTranslatedValues.Contains(shownLogical)))
            {
                // Text IS already a translated result → keep as-is
                // ⚠ Its presented form too (shaped right-to-left, word breaks): that is what the
                // component holds, and what a scanner refresh sets again. Unrecognised, that echo
                // of our own assembly was taken for a new text, reset the component's parts, and a
                // translation arriving late had nothing left to be put back into.
                concatCacheHit = true;
            }

            if (concatCacheHit) return RouteOutcome.Translated;

            // Everything below follows this one component. Created here rather than looked up
            // five times: from this point on every branch either reads or writes it.
            ComponentTextState state = compId != -1 ? StateFor(compId) : null;

            // Skip if text is exactly our last translated output (scanner refresh, etc.)
            if (state != null)
            {
                if (state.LastTranslated != null && textValue == state.LastTranslated)
                {
                    // Nothing to translate, but the font work already ran on this component —
                    // leaving without the scale left it at the unscaled size while neighbours that
                    // took the full path were scaled, so a menu or a scoreboard ended up with
                    // mismatched line sizes. The size is idempotent (derived from the cached true
                    // original), so re-asserting it is free.
                    return RouteOutcome.StopButRescale;
                }

                // 🔴 **Our translation of what the component showed is OUR output, never the game
                // growing its text.** A late answer is applied through the setter, often in the very
                // frame the game wrote the source: `Text` written by the game, `Texte` by us. A
                // translation that begins with its source then read as the game appending `e` —
                // two writes in one frame, the second growing the first — so the component was
                // flagged as an assembly, showed the translation plus `e` ("Textee", seen in a
                // capture, 2026-09-27) and sent `e` to the model. Asked of the file, not of a size
                // or a language: the text is exactly what the file translates the last one into.
                //
                // ⚠ Asked only of a write that GROWS the last one — the shape that is mistaken —
                // so a lookup is not added to every write: our translation that does not begin
                // with its source is recognised further on, as a text already translated.
                string heldSource = state.LastRaw;
                if (!string.IsNullOrEmpty(heldSource) && TextRelations.Grows(heldSource, textValue)
                    && TranslationOf(heldSource, isOwnUI, isOwnUI ? _host.OwnUiStore : _host.GameStore) == textValue)
                {
                    if (comp != null) _host.StoreOriginal(comp, heldSource);
                    TrackTranslation(compId, heldSource, textValue);
                    state.LastTranslated = textValue;
                    return RouteOutcome.Translated;
                }
            }

            // === Frame tracking for concat detection ===
            // Count set_text calls per component per frame.
            // 2+ calls in same frame → concat mode (procedural text building).
            if (state != null)
            {
                int currentFrame = _host.Frame;
                if (state.LastFrame == currentFrame)
                {
                    state.FrameCallCount++;

                    // Flag as concat ONLY if the text is GROWING (prefix match).
                    // Without this, game init (default→real value = 2 set_text) false-positives.
                    if (state.FrameCallCount >= 2 && _host.ConcatDetection && state.Mode != TextMode.Concat)
                    {
                        string prevRaw = state.LastRaw;
                        // The delta must carry more than layout whitespace: a lone appended
                        // "\n" at start-up is not procedural assembly (see LooksLikeConcatGrowth).
                        if (!string.IsNullOrEmpty(prevRaw)
                            && TextRelations.LooksLikeConcatGrowth(prevRaw, textValue))
                        {
                            EnterConcat(state, compId);
                            _host.LogDebug($"[CONCAT-DETECT] comp={compId} flagged (text grew {prevRaw.Length}c→{textValue.Length}c in frame {currentFrame})");
                        }
                    }
                }
                else
                {
                    state.LastFrame = currentFrame;
                    state.FrameCallCount = 1;

                    // A concat-flagged component growing again in a frame of its own: parts built in
                    // one frame are an assembly, growth frame after frame is a reveal — the FRAME
                    // tells them apart. It used to also ask for a growth of at most three
                    // characters, a guess at a game's speed: a reveal of a clause at a time (eight
                    // characters, measured 2026-09-27) or a tag counted in the length stayed in
                    // concat and was sent piece by piece. What was added is held and settled whole.
                    if (state.Mode == TextMode.Concat)
                    {
                        string prevRaw2 = state.LastRaw;
                        if (!string.IsNullOrEmpty(prevRaw2)
                            && TextRelations.Grows(prevRaw2, textValue))
                        {
                            LeaveConcat(state);
                            _host.LogDebug($"[CONCAT-UNFLAG] comp={compId} reverted to TW (grew by {textValue.Length - prevRaw2.Length} chars in separate frame)");
                        }
                    }
                }

                // Raw text update happens AFTER the concat handling block below,
                // so the concat block can compare against the PREVIOUS raw text.
            }

            // === Concat handling ===
            // For concat components: track raw text, extract deltas, translate each separately.
            // For non-concat: use existing flow (Translate with TW detection).
            bool handledAsConcat = false;
            bool isConcatComp = state != null && state.Mode == TextMode.Concat;

            if (isConcatComp)
            {
                string lastRaw = state.LastRaw;

                if (!string.IsNullOrEmpty(lastRaw)
                    && TextRelations.Grows(lastRaw, textValue))
                {
                    // Text grew — extract delta (pure source language)
                    string delta = textValue.Substring(lastRaw.Length);
                    string priorPairSource = state.ReadBackSource;
                    string priorPairTranslated = state.ReadBackTranslated;

                    // Store delta for re-assembly later (when AI translations arrive)
                    List<string> deltas = state.Deltas;
                    if (deltas == null)
                    {
                        deltas = new List<string>();
                        // First delta: also store the base text
                        deltas.Add(lastRaw);
                        state.Deltas = deltas;
                    }
                    deltas.Add(delta);

                    // Preserve leading/trailing newlines: AI may strip them during translation.
                    // Extract \n before/after, translate the core, then re-add.
                    SplitNewlines(delta, out string leadingNL, out string deltaCore, out string trailingNL);

                    // Build display: previous translated + translated delta
                    string lastTrans = state.LastTranslated;

                    // What the text on screen was made from — the tracked pair, when it IS what is
                    // on screen; the raw base when nothing was translated yet.
                    string lastSource = string.IsNullOrEmpty(lastTrans) ? lastRaw
                        : priorPairTranslated != null && priorPairTranslated == lastTrans ? priorPairSource
                        : null;
                    string whole = lastSource != null ? lastSource + delta : null;

                    // 🔴 The whole text first, as CONCAT-FR does: a file holding it as one entry
                    // (a page written sentence by sentence and captured whole) translates it as one.
                    // Neither part is queued then — the whole answered.
                    string wholeTranslated = whole != null
                        ? Translate(whole, comp, isOwnUI, skipTypewriting: true, skipQueueing: true)
                        : null;

                    bool missing;
                    if (whole != null && wholeTranslated != whole)
                    {
                        textValue = wholeTranslated;
                        missing = false;
                    }
                    else
                    {
                        // Translate core delta directly (skip TW — concat deltas are immediate)
                        bool deltaMissing = false;
                        string translatedCore = string.IsNullOrEmpty(deltaCore) ? "" : KeepBreaks(deltaCore, TranslateUnit(deltaCore, comp, isOwnUI, skipQueueing: false, out deltaMissing));
                        string translatedDelta = leadingNL + translatedCore + trailingNL;

                        // What came before: still missing a part if it was (a first part the reveal
                        // was holding counts as missing when its lookup leaves it as it came).
                        bool baseMissing = state.AssemblyMissing;
                        if (string.IsNullOrEmpty(lastTrans))
                        {
                            // First part wasn't translated yet (TW was capturing it before concat was detected).
                            // Translate it now.
                            lastTrans = Translate(lastRaw, comp, isOwnUI, skipTypewriting: true);
                            if (string.IsNullOrEmpty(lastTrans)) lastTrans = lastRaw;
                            baseMissing = StillSource(lastRaw, lastTrans, isOwnUI);
                        }
                        missing = baseMissing || deltaMissing;

                        // joined as shown when the appended part was translated (DisplayMatch.JoinShown); a part left
                        // in the source language keeps the source's glue
                        textValue = translatedDelta != delta && !isOwnUI && _host.GameDisplay != null
                            ? _host.GameDisplay.JoinShown(lastTrans, translatedDelta) : lastTrans + translatedDelta;
                        // What this assembled text was made from, so the next append can try the
                        // whole again — the parts' own translations just replaced the tracked pair.
                        if (whole != null) TrackTranslation(compId, whole, textValue);
                    }
                    state.AssemblyMissing = missing;
                    state.LastRaw = preTranslateText; // full raw text so far
                    state.LastTranslated = textValue;
                    // Cache the assembled result: raw source → assembled target (runtime only)
                    RememberAssembledRaw(preTranslateText, textValue, missing);
                    _concatTranslatedValues.Add(textValue);
                    if (whole != null) RememberAssembledSource(whole, textValue, missing);
                    handledAsConcat = true;

                    if (_host.DebugMode)
                        _host.LogDebug($"[CONCAT] comp={compId} delta({delta.Length}c)='{Clip(delta, 40)}'");
                }
                // ⚠ Ordinal for the same reason as TextRelations.Grows, which this mirrors: it is
                // the negative half of the very same question, on the very same game text.
                else if (!string.IsNullOrEmpty(lastRaw) && textValue.Length <= lastRaw.Length
                         && !textValue.StartsWith(lastRaw, StringComparison.Ordinal))
                {
                    // Text shrunk or changed completely — component likely reused for different content.
                    // Unflag concat so the new text is treated normally (queued for AI if cache miss).
                    // If the game does concat again (2+ set_text same frame), it'll be re-flagged.
                    state.LastRaw = null;
                    LeaveConcat(state);
                    isConcatComp = false; // update local flag for rest of this call
                    _host.LogDebug($"[CONCAT-RESET] comp={compId} unflagged, text changed from {lastRaw.Length}c to {textValue.Length}c");
                }

                // Raw text tracking is done in the frame tracking block above
            }

            // Also detect concat for non-flagged components (the game appending source text to
            // the translation we already wrote)
            // 🔴 Against what the component HOLDS as well as against the translation: when
            // presenting changed it (shaped right-to-left, word breaks), the game reads that form
            // back and appends to it. Matched against the logical translation alone, such an append
            // was never seen — our shaped text plus the game's new sentence reached the screen as
            // one untranslatable string, the sentence reading backwards under the right-to-left flag.
            string lastTranslatedTarget = state?.LastTranslated;
            string lastShown = !string.IsNullOrEmpty(lastTranslatedTarget) ? ShownFormOf(state, lastTranslatedTarget) : null;
            // 🔴 A « translation » that is its own source proves no read-back: the game growing its own text grows from it just
            // the same. A text whose first characters were answered as themselves (a date, a name) was taken for our text appended
            // to, and its reveal was translated two characters at a time.
            // ⚠ No case turns this red (the path it guards is reached only by a text the file keeps as it is, then grown by the game): it
            // fires 4 times on the blueprince trace of 2026-11-12 and on none of the four other traces replayed, and what holds it is that count — replay a
            // trace with a counter on the line below before removing it as redundant.
            if (lastTranslatedTarget != null && state.ReadBackTranslated == lastTranslatedTarget && state.ReadBackSource == lastTranslatedTarget)
                lastShown = null;
            string appendedTo = handledAsConcat || lastShown == null ? null
                              : TextRelations.Grows(lastTranslatedTarget, textValue) ? lastTranslatedTarget
                              : TextRelations.Grows(lastShown, textValue) ? lastShown
                              : null;
            if (appendedTo != null)
            {
                // Game appended untranslated text to our translation → extract that delta
                string delta = textValue.Substring(appendedTo.Length);

                // Preserve leading/trailing newlines
                SplitNewlines(delta, out string leadNL, out string dCore, out string trailNL);

                // 🔴 The WHOLE text first, when its source is known: what the translation on
                // screen was made from, plus what the game appended. A file holding the page as one
                // entry (a book written sentence by sentence and captured whole) had it, and the
                // sentence alone was not in it — the appended part stayed in the source language
                // beside a translated page until the game happened to rewrite the whole.
                // ⚠ The source is known only when the tracked pair IS what is on screen.
                string priorSource = state.ReadBackTranslated != null && state.ReadBackTranslated == lastTranslatedTarget
                    ? state.ReadBackSource : null;
                string whole = priorSource != null ? priorSource + delta : null;
                // Appended in a frame of its own: a reveal going on after our text, or a sentence added whole (below).
                bool revealing = !writtenThisFrame && !isOwnUI;
                // 🔴 **The beginning of a longer text of the file is not answered while it may still be typing** — the
                // text so far, nor its last step alone (`o`, `a`, `i`, each an entry of its own, were answered one by
                // one inside the words being typed). It is held as any addition is, and answered once the component
                // stops (SettleAppend) — which needs the source of what it grew from: without it, only a reveal
                // already seen growing is held, never a first addition nothing would come back for.
                bool typedBeginning = revealing && whole != null && BeginsLongerText(whole);
                bool stepOfBeginning = typedBeginning
                    || revealing && BeginsLongerText(dCore)
                       && (whole != null || state.Mode == TextMode.Typewriter && state.TypewritingGrew && !state.TypewritingQueued);
                string wholeTranslated = whole == null ? null
                    : typedBeginning ? whole
                    : Translate(whole, comp, isOwnUI, skipTypewriting: true, skipQueueing: true);

                bool missing = false;
                if (whole != null && wholeTranslated != whole)
                {
                    // A hit: tracked inside, so the next append starts from this page. Nothing is
                    // left to settle.
                    textValue = wholeTranslated;
                    state.AppendBaseShown = state.AppendBaseTranslated = state.AppendBaseSource = null;
                }
                else
                {
                    // 🔴 The appended part is QUEUED when its source is known, as the concat
                    // branch queues its parts. It was never sent: a sentence the file did not hold
                    // stayed in the source language on a translated page for good, since nothing
                    // would ever ask for it. With an unknown source the part may be a fragment of
                    // something else, so it is still only looked up.
                    // 🔴 **Appended in a frame of its own, it is HELD — whatever its size.** It may be
                    // a reveal going on after our text (sent at each state, "e", "ig", "ht 4" went
                    // to the model) or a sentence the game added whole; only what follows tells, and
                    // both end the same way: what was added since our text, sent alone once the
                    // component stops (SettleAppend). This used to be decided on the size of the
                    // write — at most three characters for a reveal — which a clause revealed at
                    // once (eight characters, measured) or a tag counted in the length broke.
                    // Appended in the SAME frame, it is a part of an assembly and goes at once.
                    // What is known is shown now either way.
                    if (revealing)
                    {
                        // A component flagged as an assembly (its first parts came in one frame)
                        // now growing frame after frame: the frame decides, as it does above — it
                        // leaves concat, or the reveal refuses to follow it and the addition is
                        // never held, never settled, never sent (a book whose opening came in one
                        // frame and its sentences one by one after).
                        if (state.Mode == TextMode.Concat) LeaveConcat(state);

                        // ⚠ The reveal FIRST: telling it may settle the addition before this one
                        // (the game replaced it by this text), which sends it and clears its base.
                        // A base set before that was cleared with it, and this addition had none.
                        IsTypewritingInProgress(compId, preTranslateText, comp);

                        // The text the additions grow from, kept until they are settled: every
                        // write of a reveal appends to the one before, and what goes out is all
                        // of it, not the last step. ⚠ Only a text entirely translated is a base:
                        // one still holding a part of the game's own (a line of ours with the
                        // game's first letter after it) would cut the addition in the middle of
                        // a word — that text is left to the finalisation by lines.
                        bool baseStillOurs = state.AppendBaseShown != null && appendedTo.StartsWith(state.AppendBaseShown, StringComparison.Ordinal);
                        if (!baseStillOurs && !state.AssemblyMissing)
                        {
                            state.AppendBaseShown = appendedTo;
                            state.AppendBaseTranslated = lastTranslatedTarget;
                            state.AppendBaseSource = priorSource;
                        }
                    }
                    bool deltaMissing = stepOfBeginning;
                    string transCore = string.IsNullOrEmpty(dCore) ? ""
                        : stepOfBeginning ? dCore
                        : KeepBreaks(dCore, TranslateUnit(dCore, comp, isOwnUI, skipQueueing: whole == null || revealing, out deltaMissing));
                    string translatedDelta = leadNL + transCore + trailNL;
                    textValue = translatedDelta != delta && !isOwnUI && _host.GameDisplay != null
                        ? _host.GameDisplay.JoinShown(lastTranslatedTarget, translatedDelta) : lastTranslatedTarget + translatedDelta;
                    // Our text before it was complete unless it was itself an assembly still waiting.
                    bool continued = state.Deltas != null && priorSource != null && string.Join("", state.Deltas) == priorSource;
                    missing = deltaMissing || (continued && state.AssemblyMissing);

                    if (whole != null)
                    {
                        // What this assembled text was made from, so the next append can try the
                        // whole again — the delta's own translation just replaced the tracked pair.
                        TrackTranslation(compId, whole, textValue);

                        // And its parts, so a translation arriving late for one of them is put
                        // back into the page (HasShownParts → ReassembleConcat) — the same record
                        // the concat branch keeps. Continued when the parts already make the
                        // source this append grows from; started over otherwise.
                        var parts = state.Deltas;
                        if (parts == null || string.Join("", parts) != priorSource)
                            parts = state.Deltas = new List<string> { priorSource };
                        parts.Add(delta);
                    }
                }
                state.LastTranslated = textValue;
                state.AssemblyMissing = missing;
                // Also cache with the raw text as key (for scanner refresh lookups)
                RememberAssembledRaw(preTranslateText, textValue, missing);
                _concatTranslatedValues.Add(textValue);
                // ⚠ And under its SOURCE when known: the raw text here is our shown form plus the
                // game's part, which the game never writes again — the page in its own language is
                // what it writes when it redraws.
                if (whole != null) RememberAssembledSource(whole, textValue, missing);
                handledAsConcat = true;

                if (_host.DebugMode)
                    _host.LogDebug($"[CONCAT-FR] comp={compId} delta({delta.Length}c)='{Clip(delta, 40)}'");
            }

            // === A TEXT THAT GROWS BY WHOLE LINES (TextRouter.Lines) ===
            // An event log adding entries at its head, a list adding lines at its end, in writes
            // of their own: the block added is translated alone, what was there keeps its
            // translation. Sent whole, a log went back to the model at every event (2026-09-26).
            // The appending half generalises CONCAT-FR above to a text not yet translated.
            if (!handledAsConcat && state != null && !isConcatComp && !writtenThisFrame
                && GrowsByLines(state, textValue, out string keptLines, out string keptTranslation,
                                out string addedLines, out bool addedAtHead))
            {
                textValue = AssembleGrowth(state, comp, compId, isOwnUI, preTranslateText,
                                           keptLines, keptTranslation, addedLines, addedAtHead);
                handledAsConcat = true;
            }

            // 🔴 A text of several lines holding a line of ours, written whole: the game built it
            // from lines it read back and lines of its own. Looked up whole, it went to the model
            // with our lines in it (TextRouter.Lines) — only its own lines go.
            // ⚠ While a reveal is typing it, its LAST line is still being written: never looked up. The `I` of « I only hope… »
            // was a known line and showed its translation for a frame, then the game typed on after it. It stays as written.
            bool revealTyping = state != null && state.Mode == TextMode.Typewriter && !state.TypewritingQueued && state.TypewritingGrew
                                && state.TypewritingText != null && TextRelations.GrowsShown(state.TypewritingText, textValue);
            int typing = revealTyping && !textValue.EndsWith("\n", StringComparison.Ordinal) ? textValue.LastIndexOf('\n') + 1 : textValue.Length;
            string settledLines = textValue.Substring(0, typing);
            if (!handledAsConcat && compId != -1 && settledLines.IndexOf('\n') >= 0
                && AssembleLines(compId, comp, settledLines, isOwnUI, skipQueueing: true) is string byLines)
            {
                // What is known goes up now; the text itself is left to the reveal, which sends
                // what is still unknown once it has settled — never a line still being written.
                if (!isOwnUI) IsTypewritingInProgress(compId, preTranslateText, comp);
                textValue = byLines + textValue.Substring(typing);
                handledAsConcat = true;
            }

            if (!handledAsConcat)
            {
                // For concat components: check cache but do NOT queue full text to AI.
                // Deltas are already queued individually by the concat handler above.
                // For non-concat: normal flow (cache check + queue if miss).
                textValue = Translate(textValue, comp, isOwnUI, skipQueueing: isConcatComp);

                // Track translated text for concat detection (target-language prefix matching)
                if (state != null && textValue != preTranslateText)
                {
                    state.LastTranslated = textValue;
                    // For concat components: also remember the translated text so the
                    // different target versions (AI vs concat-assembled) are all recognized.
                    if (isConcatComp)
                        _concatTranslatedValues.Add(textValue);
                }
                else if (state != null && textValue == preTranslateText)
                {
                    state.LastTranslated = null;
                    // For concat components: the unchanged text might be an AI translation
                    // (from Apply OK) that we don't recognize. Remember it to prevent re-queue.
                    if (isConcatComp && textValue.Length > 20)
                        _concatTranslatedValues.Add(textValue);
                }
            }

            // Update raw text tracking AFTER concat/translate blocks
            // (so next set_text can compare against this value)
            if (state != null)
                state.LastRaw = preTranslateText;

            return RouteOutcome.Translated;
        }

        /// <summary>Leading and trailing newlines apart from the core: a model may strip them.</summary>
        private static void SplitNewlines(string text, out string leading, out string core, out string trailing)
        {
            leading = "";
            trailing = "";
            core = text;
            while (core.Length > 0 && core[0] == '\n') { leading += "\n"; core = core.Substring(1); }
            while (core.Length > 0 && core[core.Length - 1] == '\n') { trailing = "\n" + trailing; core = core.Substring(0, core.Length - 1); }
        }

        /// <summary>
        /// The line breaks a part opened or closed with, put back around its translation when the
        /// translation lost them.
        ///
        /// ⚠ A part a game appends often starts with a paragraph break written "\r\n\r\n", which
        /// <see cref="SplitNewlines"/> leaves in the core (it only takes "\n" apart). Found through
        /// the trimmed rung — the file stored the sentence bare — its translation came back without
        /// the break and two paragraphs were glued into one (recorded in a game, 2026-09-26).
        /// A translation that already carries its breaks (an entry stored with them) is untouched,
        /// and so is a text that was not translated.
        /// </summary>
        private static string KeepBreaks(string core, string translated)
        {
            if (string.IsNullOrEmpty(core) || string.IsNullOrEmpty(translated) || translated == core) return translated;

            int start = 0;
            while (start < core.Length && (core[start] == '\n' || core[start] == '\r')) start++;
            int end = core.Length;
            while (end > start && (core[end - 1] == '\n' || core[end - 1] == '\r')) end--;

            if (start > 0 && translated[0] != '\n' && translated[0] != '\r')
                translated = core.Substring(0, start) + translated;
            char last = translated[translated.Length - 1];
            if (end < core.Length && last != '\n' && last != '\r')
                translated += core.Substring(end);
            return translated;
        }

        /// <summary>
        /// Follows a layout pass on this component: true when <paramref name="text"/> is one of its
        /// steps, which then goes on screen exactly as the game wrote it.
        ///
        /// ⚠ The pass lays out what the component HOLDS: our translation when the whole was
        /// translated (the game then lays out the translation — the result is ours, remembered as
        /// such so its redraws are recognised), the game's own text otherwise (the whole was held
        /// or sent as ONE line, never its words; its layout is remembered so the game's redraws of
        /// it are not sent as a line of their own).
        ///
        /// ⚠ Steps are compared line breaks set aside and trailing spaces trimmed: the game inserts
        /// the breaks, and a step ends with the space before the next word the whole may not have.
        ///
        /// 🔴 The whole is what the component HOLDS when the first step arrives, read from it —
        /// not what this router last recorded. A whole our lookup answered early (our translation
        /// written back by the game, an assembly already known) left no record, and the pass the
        /// game ran on it went word by word to the model, in the target language (2026-09-26).
        /// </summary>
        private bool FollowLayoutPass(ComponentTextState state, object comp, long compId, string text, bool sameFrame)
        {
            int frame = _host.Frame;
            if (state.LayoutWhole != null && state.LayoutFrame != frame) state.LayoutWhole = null;

            if (state.LayoutWhole == null)
            {
                // A pass starts in the frame its whole was written in.
                if (!sameFrame) return false;
                string held = _host.GetText(comp);
                if (held != null) held = _host.Readback.PresentedLogical(held) ?? held;
                // ⚠ The records as well, and on the first game this ran in they are the ONLY
                // witness: it empties the component before rebuilding it (read back: '', a write
                // no setter passes on — an empty text is never routed). What it lays out is then
                // the last whole written, our translation or its own text. Measured in a trace
                // carrying `held`, 2026-09-26. Any OTHER disagreement is said, once per case.
                string whole = IsLayoutPassStart(held, text) ? held
                             : IsLayoutPassStart(state.LastTranslated, text) ? state.LastTranslated
                             : IsLayoutPassStart(state.LastRaw, text) ? state.LastRaw
                             : null;
                if (whole == null) return false;
                if (whole != held && !string.IsNullOrEmpty(held)
                    && DiagnosticOnce.First("LAYOUT-HELD", compId + "\u0001" + whole + "\u0001" + held))
                {
                    _host.Log($"[LAYOUT-HELD] comp={compId} a layout pass starts from '{Clip(whole, 60)}' but the component reads back '{Clip(held, 60)}'");
                }
                state.LayoutWhole = StripBreaks(whole).TrimEnd();
                state.LayoutHeld = whole;
                state.LayoutFrame = frame;
                state.LayoutReachedFull = false;
                state.LayoutSteps = 0;
                state.LayoutOffset = 0;
                state.LayoutLastStep = null;
                state.LayoutStarts.Clear();
                state.LayoutStarts.Add(0);
                state.LayoutSpread = null;
                state.LayoutOurs = whole == state.LastTranslated || _concatTranslatedValues.Contains(whole);
                _host.LayoutPassSeen(comp, whole);
            }

            // The whole itself, written again as it was: not a step. The pass is over (a game
            // that lays out every frame starts the next one from here) and this write is routed
            // like any other — translated, or held until it can be. A text that fits on one line
            // also ends this way: its last step IS the whole.
            if (text == state.LayoutHeld)
            {
                // A pass that never reached the full length before the whole came back: the
                // text fits on one line, and that line is what the game kept — the only width it
                // said anything about ("It's messed up!", 2026-09-26: its translation went up on
                // one line and ran out of the bubble).
                if (!state.LayoutReachedFull && state.LayoutSteps > 0)
                    NoteLayout(state, comp, text, text, state.LayoutOurs);
                state.LayoutWhole = null;
                state.LayoutHeld = null;
                // ⚠ Routed as the whole it is, not as the growth of the last step: left
                // pointing at "It's messed ", "It's messed up!" read as a part appended.
                state.LastRaw = text;
                return false;
            }

            string step = StripBreaks(text).TrimEnd();
            // A step is the text from where the line being built begins — or, when the game puts
            // each line on a component of its own, a new line started at the word the one before
            // pushed out (TextRouter.Spread).
            if (!ContinuesLayout(state, step))
            {
                // Not a step of it: the pass is over, and this text is routed as any other.
                state.LayoutWhole = null;
                state.LayoutHeld = null;
                return false;
            }

            state.FrameCallCount++;
            state.LayoutSteps++;
            state.LastRaw = text;
            state.LayoutLastStep = step;
            if (state.LayoutOffset + step.Length < state.LayoutWhole.Length) return true;

            // The end reached on a line that is not the first: the lines were cut for other
            // components, and this one only measured them. ⚠ Not necessarily the last line: when
            // the step reaching the end overflows, the game starts one more from its last word —
            // noted again then, with that line (TextRouter.Spread).
            if (state.LayoutOffset > 0)
            {
                NoteSpread(state, comp, compId);
                state.LayoutReachedFull = true;
                return true;
            }

            // The whole, laid out by the game — not necessarily for the last time: reaching the
            // full length is only the last word APPENDED; if it overflows, the game rewrites it
            // with a break before that word, then trims the trailing space. So the pass stays
            // open, and every full-length form is remembered: the one that stays on screen is
            // whichever came last (2026-09-26, the break before the last word went to the model).
            if (state.LayoutOurs)
            {
                state.LastTranslated = text;
                _concatTranslatedValues.Add(text);
            }
            else
            {
                _layoutResults[text] = state.LayoutHeld;
            }
            // The game's own measure, read later from the LAST of these (TextRouter.Fit): an
            // earlier one may still carry the word that overflows.
            NoteLayout(state, comp, state.LayoutHeld, text, state.LayoutOurs);
            state.LayoutReachedFull = true;
            if (_host.DebugMode)
                _host.LogDebug($"[LAYOUT] comp={compId} the game laid out {(state.LayoutOurs ? "our translation" : "its own text")} — left as it wrote it: '{Clip(text, 60)}'");
            return true;
        }

        /// <summary>
        /// Whether <paramref name="next"/>, written in the same frame as <paramref name="whole"/>,
        /// starts a layout pass over it: strictly shorter, and its start once the line breaks the
        /// game inserts are set aside. Only a text of several words qualifies — a label written
        /// twice is not laid out.
        /// </summary>
        internal static bool IsLayoutPassStart(string whole, string next)
        {
            if (string.IsNullOrEmpty(whole) || string.IsNullOrEmpty(next)) return false;
            if (whole.IndexOf(' ') < 0) return false;
            string w = StripBreaks(whole), n = StripBreaks(next);
            return n.Length > 0 && n.Length < w.Length && w.StartsWith(n, StringComparison.Ordinal);
        }

        private static string StripBreaks(string text) => text.Replace("\r", "").Replace("\n", "");

        /// <summary>At most <paramref name="max"/> characters of a text, for a log line.</summary>
        private static string Clip(string text, int max)
            => text == null || text.Length <= max ? text : text.Substring(0, max) + "...";

        // === A TRANSLATION ARRIVING LATE ===

        /// <summary>What becomes of a translation that comes back after its text was queued.</summary>
        public enum LateOutcome
        {
            /// <summary>The component still shows the text it was asked for: write the translation.</summary>
            Write,
            /// <summary>It shows a page built from parts, one of which this was: write the page rebuilt.</summary>
            Reassembled,
            /// <summary>It shows something else now: leave it alone.</summary>
            Skip,
        }

        /// <summary>
        /// Decide what a late translation does to one component, from what that component shows
        /// now. The engine does the writing (and whatever its renderer needs afterwards).
        ///
        /// ⚠ Never a write over a text the game has since replaced: only the exact text that was
        /// queued, or a page still made of the parts it belongs to (<see cref="HasShownParts"/>).
        /// </summary>
        /// <param name="current">What the component shows at this instant.</param>
        /// <param name="toWrite">The text to put on the component, or null on <see cref="LateOutcome.Skip"/>.</param>
        public LateOutcome Late(long compId, object component, string current, string original, string translation, out string toWrite)
        {
            // A line component of a spread layout: its line of the translation, not the whole
            // (TextRouter.Spread). Written like a rebuilt page — the original it keeps is its line.
            if (compId != -1 && LateSpread(compId, component, current, original, translation, out toWrite))
                return toWrite != null ? LateOutcome.Reassembled : LateOutcome.Skip;

            // 🔴 This component is one the game lays out itself, and that text is the one it laid
            // out last: the translation goes up wrapped the way the game wraps (TextRouter.Fit),
            // whether the component shows the game's layout or the whole again. Decided with the
            // user on 2026-09-26 — left alone, the line stayed in the source language for as long
            // as it was on screen; written as it came, it ran out of the bubble on one line.
            bool shownIsTheSource = current == original
                || (current != null && _layoutResults.TryGetValue(current, out string laidOutSource) && laidOutSource == original);
            if (shownIsTheSource && compId != -1 && PeekState(compId)?.LastLayoutSource == original)
            {
                toWrite = WrapTranslationOf(component, compId, original, translation);
                if (toWrite != null) return LateOutcome.Write;
            }

            if (current == original)
            {
                toWrite = translation;
                return LateOutcome.Write;
            }

            // For concat components: the delta doesn't match the full text.
            // Re-assemble using stored deltas + current cache translations.
            if (compId != -1 && HasShownParts(compId, component))
            {
                toWrite = ReassembleConcat(compId, component);
                if (toWrite != null) return LateOutcome.Reassembled;
            }

            toWrite = null;
            return LateOutcome.Skip;
        }

        // === CONCAT CACHES AND REASSEMBLY ===

        /// <summary>
        /// Whether this component's text was built from parts it still shows — so a translation
        /// arriving late for one of them can be put back into the whole (<see cref="ReassembleConcat"/>).
        ///
        /// ⚠ Parts, not the concat MODE: a game appending to a text we translated (CONCAT-FR) builds
        /// a page in parts too without ever being flagged, and asking about the mode left its late
        /// translations with nowhere to go — the page stayed half in the source language.
        /// </summary>
        public bool HasShownParts(long compId, object component)
        {
            var state = PeekState(compId);
            if (state?.Deltas == null || state.Deltas.Count == 0 || state.LastTranslated == null) return false;

            // The parts must be what the text on screen was made from: a component in concat
            // mode, or one whose tracked source IS those parts joined. A text translated normally
            // since then tracks its own source, and its leftover parts are not its own.
            if (state.Mode != TextMode.Concat && state.ReadBackSource != string.Join("", state.Deltas)) return false;

            // ⚠ Only while the component still shows what the parts made: a page the game has
            // replaced since must never be overwritten by the rebuild of the one before it.
            string current = _host.GetText(component);
            return current == state.LastTranslated || current == ShownFormOf(state, state.LastTranslated);
        }

        /// <summary>Look up a text in the concat assembled cache. Returns the translation or null.</summary>
        public string GetConcatCacheResult(string rawText)
        {
            if (string.IsNullOrEmpty(rawText)) return null;
            string result;
            return _concatAssembledCache.TryGetValue(rawText, out result) ? result : null;
        }

        /// <summary>
        /// Re-assemble a concat component's text using stored deltas and current cache.
        /// Returns the assembled text, or null if no deltas stored.
        /// </summary>
        public string ReassembleConcat(long compId, object component)
        {
            var state = PeekState(compId);
            List<string> deltas = state?.Deltas;
            if (deltas == null || deltas.Count == 0)
                return null;

            // The whole text first: a file holding it as one entry translates it as one, rather
            // than as parts glued together (or parts still in the source language).
            string rawKey = string.Join("", deltas);

            // 🔴 The previous assembly goes first: this is what it is rebuilt to replace, and the
            // lookup below answers from it before the file — the old mix of translated and source
            // parts came back as "the whole page's translation" and was written again, so a late
            // translation never reached the screen.
            InvalidateConcatCache(rawKey);
            string whole = Translate(rawKey, component, false, skipTypewriting: true, skipQueueing: true);
            if (whole != rawKey)
            {
                RememberAssembledSource(rawKey, whole, missing: false);
                state.LastTranslated = whole;
                state.AssemblyMissing = false;
                return whole;
            }

            var result = new System.Text.StringBuilder();
            bool missing = false;
            foreach (string part in deltas)
            {
                // Preserve newlines
                SplitNewlines(part, out string leading, out string core, out string trailing);

                bool partMissing = false;
                string translated = string.IsNullOrEmpty(core) ? "" :
                    KeepBreaks(core, TranslateUnit(core, component, false, skipQueueing: true, out partMissing));
                if (partMissing) missing = true;
                result.Append(leading);
                result.Append(translated);
                result.Append(trailing);
            }

            string assembled = result.ToString();

            // What the component now shows, and what it was made from: the next append builds on
            // THIS text, not on the one assembled before the late translation arrived.
            state.LastTranslated = assembled;
            state.AssemblyMissing = missing;
            TrackTranslation(compId, rawKey, assembled);

            // Update caches
            RememberAssembledSource(rawKey, assembled, missing);

            return assembled;
        }

        /// <summary>Invalidate a concat cache entry so it gets re-assembled with fresh translations.</summary>
        public void InvalidateConcatCache(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string oldValue;
            if (_concatAssembledCache.TryGetValue(text, out oldValue))
            {
                _concatAssembledCache.Remove(text);
                _concatTranslatedValues.Remove(oldValue);
            }
            _assembledSources.Remove(text);
        }

        /// <summary>
        /// A page we assembled, remembered under its SOURCE: the text in the game's own language
        /// that it stands for — what the game writes when it redraws the page whole.
        /// </summary>
        private void RememberAssembledSource(string source, string assembled, bool missing)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(assembled) || source == assembled) return;
            _concatTranslatedValues.Add(assembled);
            // ⚠ Remembered as THE translation of that page only when none of its parts is still
            // waiting for an answer: a page assembled while one was on its way came back AS IT WAS
            // at every later showing — the answer had arrived, but the remembered page was served
            // before any lookup, and a tooltip seen translated went back to half its source
            // language (2026-09-26). Incomplete, it is assembled again at its next showing.
            if (missing)
            {
                _concatAssembledCache.Remove(source);
                _assembledSources.Remove(source);
                return;
            }
            _concatAssembledCache[source] = assembled;
            _assembledSources.Add(source);
        }

        /// <summary>
        /// An assembly remembered under the raw text the game wrote — the same rule as
        /// <see cref="RememberAssembledSource"/>, for the raw form.
        /// </summary>
        private void RememberAssembledRaw(string raw, string assembled, bool missing)
        {
            if (!missing) _concatAssembledCache[raw] = assembled;
            else _concatAssembledCache.Remove(raw);
        }

        /// <summary>
        /// The game wrote a page we assembled, whole, in its source language: the component now
        /// shows the assembly, and is followed from it — the frame counted like any write (a part
        /// appended in the same frame is an assembly in parts), the pair tracked so the next
        /// append can find the page's source.
        /// </summary>
        private void FollowAssembledPage(long compId, string source, string assembled)
        {
            var state = StateFor(compId);
            int frame = _host.Frame;
            if (state.LastFrame == frame) state.FrameCallCount++;
            else { state.LastFrame = frame; state.FrameCallCount = 1; }
            state.LastRaw = source;
            state.LastTranslated = assembled;
            TrackTranslation(compId, source, assembled);
        }

        /// <summary>Check if a text is a known concat translated value.</summary>
        public bool IsConcatTranslatedValue(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return _concatTranslatedValues.Contains(text);
        }

        /// <summary>
        /// This component builds its text in parts. Cancels any reveal in flight — the two are
        /// exclusive, and this is now the ONE place that says so.
        /// </summary>
        private void EnterConcat(ComponentTextState state, long compId)
        {
            ForgetTypewriting(state);
            _typewritingPending.Remove(compId);
            state.Mode = TextMode.Concat;
        }

        /// <summary>
        /// This component is no longer building its text in parts. The stored parts go with it:
        /// keeping them would let a later assembly resume from a text that is gone.
        /// </summary>
        private static void LeaveConcat(ComponentTextState state)
        {
            if (state.Mode == TextMode.Concat) state.Mode = TextMode.Normal;
            state.Deltas = null;
        }

        // === READ-BACK DETECTION ===

        /// <summary>
        /// Record the translation applied to a component (called after successful translation).
        /// Read back by <see cref="DetectReadBack"/> when the game appends to what we wrote.
        /// </summary>
        public void TrackTranslation(long compId, string original, string translated)
        {
            if (compId == -1 || string.IsNullOrEmpty(original) || string.IsNullOrEmpty(translated)) return;
            var state = StateFor(compId);
            state.ReadBackSource = original;
            state.ReadBackTranslated = translated;
        }

        /// <summary>
        /// Record the form a component is displayed in when presenting changed our text. Called by
        /// the presenter for every form it writes. The logical text is found by walking back the
        /// stages (word breaks, then right-to-left, then a reflow's final lines): each one
        /// registered what it came from, so the chain is followed rather than guessed.
        /// </summary>
        public void NotePresented(long compId, string logical, string presented)
        {
            if (compId == -1 || string.IsNullOrEmpty(logical) || string.IsNullOrEmpty(presented)) return;
            // Bounded by the number of presentation stages there are (syllabic, right-to-left,
            // reflow) — each step back is one stage.
            string root = logical;
            for (int stage = 0; stage < 3; stage++)
            {
                string before = _host.Readback.PresentedLogical(root);
                if (before == null) break;
                root = before;
            }
            var state = StateFor(compId);
            state.Presented = presented;
            state.PresentedFrom = root;
        }

        /// <summary>
        /// The form this component shows for <paramref name="logical"/> when presenting changed it,
        /// or <paramref name="logical"/> itself. What a game that reads the component back holds.
        /// </summary>
        private static string ShownFormOf(ComponentTextState state, string logical) =>
            state.Presented != null && state.PresentedFrom == logical ? state.Presented : logical;

        /// <summary>
        /// Detect if incoming text is a game read-back of translated text with appended content.
        /// If so, reconstruct the source-language equivalent and VERIFY it exists in cache.
        /// Returns null if not a read-back or if reconstructed text has no cache hit.
        /// </summary>
        public string DetectReadBack(long compId, string incomingText)
        {
            if (compId == -1 || string.IsNullOrEmpty(incomingText)) return null;
            var state = PeekState(compId);
            if (state == null || state.ReadBackSource == null || state.ReadBackTranslated == null) return null;

            string original = state.ReadBackSource;
            string translated = state.ReadBackTranslated;

            // 🔴 What the component HOLDS, which is not the translation when presenting changed it
            // (shaped right-to-left, word breaks): that form is what the game reads back and
            // appends to. Matching the logical translation alone missed every such append.
            string shown = ShownFormOf(state, translated);

            // The incoming text must START WITH the translated text but be LONGER
            // (the game appended something to the read-back).
            // ⚠ The SAME question the typewriting and concat detectors ask, so it asks it with the
            // same words — it was written out separately here and kept the linguistic comparison
            // when the other six moved to ordinal, which would have cut the suffix in the wrong
            // place on any text carrying a soft hyphen or a joiner.
            string prefix = TextRelations.Grows(translated, incomingText) ? translated
                          : TextRelations.Grows(shown, incomingText) ? shown
                          : null;
            if (prefix != null)
            {
                // Reconstruct: original source text + the appended suffix
                string suffix = incomingText.Substring(prefix.Length);
                string reconstructed = original + suffix;

                // SAFETY: only accept the reconstruction if it produces a cache hit.
                // If the reconstructed text doesn't match any known key, this is NOT
                // a read-back — it's a legitimate new text that happens to start with
                // a previous translation. Return null to let normal flow handle it.
                //
                // 🔴 And not only against false positives: every caller takes what comes back as a
                // TRANSLATION (Translate indexes it as our own output). Returned without a key
                // behind it, the source text was learnt as "already translated" and the page
                // stayed in the source language for good. An append the file has no whole key for
                // is the concat path's job (CONCAT-FR in Route), which translates the appended
                // part on its own.
                string normalizedReconstructed = NormalizeForCacheLookup(reconstructed);
                if (!_host.GameStore.ContainsKey(normalizedReconstructed))
                {
                    if (_host.DebugMode)
                        _host.LogDebug($"[READBACK-REJECT] comp={compId} reconstructed text has no cache hit, treating as new text\n  reconstructed({reconstructed.Length}c)='{reconstructed}'");
                    return null;
                }

                if (_host.DebugMode)
                    _host.LogDebug($"[READBACK] comp={compId} detected read-back+append → cache hit!\n  incoming({incomingText.Length}c)='{incomingText}'\n  reconstructed({reconstructed.Length}c)='{reconstructed}'");

                return reconstructed;
            }

            return null;
        }

        /// <summary>
        /// Our answer read back by the game with one piece of ITS OWN resolved in it: a tag of the game's (`<UNIT>80804|2</UNIT>`)
        /// our answer carried untouched, replaced by a name from its data (`<color=#FFFE51>Gingin's Pocket Watch+</color>`).
        /// The sentence around is ours; the new piece is answered by the ladder, and put in its place. Null when the
        /// component holds no answer of ours, when what changed is not a piece the game's own text held as it is (the
        /// proof it is the game's to resolve, not a word we translated), or when the file does not answer the new piece.
        /// (LONESTAR, 2026-10-31: held as a new text, the line stayed half in English.)
        /// </summary>
        private string ResolvedInOurs(long compId, string incoming, IDictionary<string, TranslationEntry> store)
        {
            var state = PeekState(compId);
            if (state?.ReadBackSource == null || state.ReadBackTranslated == null) return null;
            // the same line written again after it was resolved here (the game rewrites it every frame): the same answer —
            // without it, the second write found its own answer as « ours » and showed the name in English again
            if (state.ResolvedSource != null && incoming == state.ResolvedSource && incoming == state.ReadBackSource) return state.ReadBackTranslated;
            string ours = ShownFormOf(state, state.ReadBackTranslated);
            // the game's own text written again over ours is no read-back (a save slot rewritten every frame: its date
            // taken for a piece resolved, « 1Nian 1 Lune 3 jours » by turns with « 1/1/3 », LongYin replay 2026-10-31)
            if (ours == incoming || incoming == state.ReadBackSource) return null;
            // …and our answer as the game DRESSED it before resolving its tag (a number coloured, `<color=#F4FF58>20</color>`):
            // the same text without tags, last written here — compared with ours as written, the change ran from the tag to
            // the number and was no element (`Build Scholar` shown in English until the line was sent, LONESTAR 2026-11-01)
            string dressed = state.LastRaw;
            if (dressed != null && dressed != ours && dressed != incoming && UnityGameTranslator.Common.Markup.Strip(dressed) == UnityGameTranslator.Common.Markup.Strip(ours)
                && ResolvedIn(state, dressed, incoming, compId, store) is string fromDressed) { state.ResolvedSource = incoming; return fromDressed; }
            string resolved = ResolvedIn(state, ours, incoming, compId, store);
            if (resolved != null) state.ResolvedSource = incoming;
            return resolved;
        }

        /// <summary><see cref="ResolvedInOurs"/> against one form of our answer.</summary>
        private string ResolvedIn(ComponentTextState state, string ours, string incoming, long compId, IDictionary<string, TranslationEntry> store)
        {
            int p = 0;
            while (p < ours.Length && p < incoming.Length && ours[p] == incoming[p]) p++;
            int s = 0;
            while (s < ours.Length - p && s < incoming.Length - p && ours[ours.Length - 1 - s] == incoming[incoming.Length - 1 - s]) s++;
            // the cut out of any tag: a prefix ending inside one gives it to the piece, a suffix starting inside one too
            if (p > 0)
            {
                int lt = ours.LastIndexOf('<', p - 1);
                if (lt >= 0 && ours.IndexOf('>', lt) is var gt && (gt < 0 || gt >= p)) p = lt;
            }
            if (s > 0)
            {
                string tail = incoming.Substring(incoming.Length - s);
                int close = tail.IndexOf('>'), open = tail.IndexOf('<');
                if (close >= 0 && (open < 0 || close < open)) s -= close + 1;
            }
            if (p + s == 0) return null;
            string ourPiece = ours.Substring(p, ours.Length - p - s);
            string newPiece = incoming.Substring(p, incoming.Length - p - s);
            // the piece replaced is a whole element of the game's markup (`<UNIT>…</UNIT>`) its text held as it is — never a
            // run of a sentence (a save slot's lines, the source tracked there being ours already: LongYin replay) — and
            // what stands there now is NOT of that text: the game made it (a name from its data), not its own words back
            if (ourPiece.Length < 2 || newPiece.Length == 0 || ourPiece[0] != '<' || ourPiece[ourPiece.Length - 1] != '>'
                || ourPiece.IndexOf('\n') >= 0
                || state.ReadBackSource.IndexOf(ourPiece, StringComparison.Ordinal) < 0
                || state.ReadBackSource.IndexOf(newPiece, StringComparison.Ordinal) >= 0) return null;
            var look = TextGate.Lookup(newPiece, false, store, _host.NormalizeNumbers, _host.Variables, _host.MatchPattern, _host.GameDisplay);
            if (look.Outcome != GateOutcome.Hit || look.Value == newPiece) return null;
            if (_host.DebugMode && DiagnosticOnce.First("Router.resolvedInOurs", incoming))
                _host.LogDebug($"[READBACK-RESOLVED] comp={compId} the game put '{Head40(newPiece)}' in place of '{Head40(ourPiece)}' in our answer — answered '{Head40(look.Value)}'");
            return incoming.Substring(0, p) + look.Value + incoming.Substring(incoming.Length - s);
        }

        /// <summary>
        /// The key shape of a text, as the file stores its keys.
        /// ⚠ isOwnUI is false on purpose: this probe has always lifted the variables out whichever
        /// side asked.
        /// </summary>
        public string NormalizeForCacheLookup(string text)
            => TextGate.KeyShape(text, isOwnUI: false, _host.Variables, _host.NormalizeNumbers, out _, out _);
    }
}
