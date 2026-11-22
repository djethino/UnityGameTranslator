using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The window of a term (Engine/EditorTerm): what it says, what it lets a person do and what Apply writes — all of it the socle's
    /// (<see cref="TermEdit"/>), asked through the window and said in the product's words. Read on invented files and on a file of the size
    /// of the heaviest game seen: a key press asks the window, so what one costs is held here.
    /// </summary>
    internal static class EditorTermChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            TheWordsAreTheSocles(check);
            WhatTheWindowSays(check);
            WhatApplyWrites(check);
            WhatAFormNeededByASentenceDoes(check);
            WhatItCosts(check);
            WhatTheFailuresTabSays(check);
            WhatTagAPersonsSaveTakes(check);
            WhatANewTermDoes(check);
        }

        private static TranslationEntry Line(string value, string tag, LineFields fields = null)
            => new TranslationEntry { Value = value, Tag = tag, Fields = fields };

        private static LineFields Forms(params string[] idAndText)
        {
            var forms = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < idAndText.Length; i += 2) forms.Add(new KeyValuePair<string, string>(idAndText[i], idAndText[i + 1]));
            return new LineFields(true, forms, null, null, null, null, null);
        }

        private static LineFields Links(params LineLink[] links) => new LineFields(false, null, null, null, null, links, null);

        private static LineLink Link(string to, string form, string was)
            => new LineLink { To = to, Form = form, By = "A", Was = was };

        private static Dictionary<string, TranslationEntry> Coins()
        {
            return new Dictionary<string, TranslationEntry>
            {
                ["Star Coin"] = Line("Pièce d'étoile", "V", Forms("f1", "pièces d'étoile", "f2", "de la pièce d'étoile")),
                ["Not enough Star Coins!"] = Line("Pas assez de [!g*0] !", "A", Links(Link("Star Coin", "f1", "pièces d'étoile"))),
                ["Hit [!v*0]"] = Line("Coup [!v*0]", "H", Forms()),
                ["Play"] = Line("Jouer", "A"),
            };
        }

        private static readonly KeyValuePair<string, IReadOnlyList<string>>[] NoLists = new KeyValuePair<string, IReadOnlyList<string>>[0];

        private static EditorTerm Open(string key, Dictionary<string, TranslationEntry> lines)
            => EditorTerm.Open(key, new LineWorld { Lines = lines }, NoLists);

        private static void TheWordsAreTheSocles(Action<bool, string, string> check)
        {
            string path = FormatTwoIndexChecks.Find(System.IO.Path.Combine("common", "spec", "wording.json"));
            if (path == null)
            {
                check(true, "the socle's wording file is not beside this repository: the term zone's words were not compared", "common/spec/wording.json");
                return;
            }
            var entries = (JObject)JObject.Parse(System.IO.File.ReadAllText(path))["entries"];
            string Text(string key) => (string)entries[key]["text"];
            var pairs = new[]
            {
                ("edit.texts_will_change", EditorTermWords.TextsWillChange), ("edit.to_review", EditorTermWords.ToReview),
                ("edit.changes_waiting", EditorTermWords.ChangesWaiting),
                ("edit.form_cited", EditorTermWords.FormCited), ("edit.form_in_template", EditorTermWords.FormInTemplate),
                ("edit.form_to_redo", EditorTermWords.FormToRedo), ("edit.problem_empty_word", EditorTermWords.ProblemEmptyWord),
                ("edit.problem_empty_form", EditorTermWords.ProblemEmptyForm), ("edit.problem_marker", EditorTermWords.ProblemMarker),
                ("edit.problem_slot_marker", EditorTermWords.ProblemSlotMarker),
                ("placeholder.sequence_missing", PlaceholderFaultWords.SequenceMissing), ("placeholder.count", PlaceholderFaultWords.Count),
                ("placeholder.invented", PlaceholderFaultWords.Invented),
            };
            var wrong = pairs.Where(p => Text(p.Item1) != p.Item2).Select(p => p.Item1).ToList();
            // the row of a sentence and the Failures tab say a placeholder fault in the same words (the door they share), never the model's
            string core = FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "TranslatorCore.cs"));
            if (core != null)
            {
                string source = System.IO.File.ReadAllText(core);
                int at = source.IndexOf("public static string ValidateEditedPlaceholders", StringComparison.Ordinal);
                string body = at < 0 ? "" : source.Substring(at, Math.Min(1400, source.Length - at));
                check(body.Contains("Placeholders.EditFaults(") && body.Contains("PlaceholderFaultWords.Say(") && body.Contains("Markup.KeptByEdit(") && body.Contains("AnswerFaultWords.Own(") && !body.Contains("AcceptsEdit(source") && !body.Contains("errors.AddRange(Markup"),
                    "what a person is told of a placeholder lost or invented in the row she types in is the site's sentence, from the socle's facts", "ValidateEditedPlaceholders says EditFaults and KeptByEdit as facts, in the shared words");
            }

            check(wrong.Count == 0, $"the {pairs.Length} sentences the term zone writes in code are the socle's, word for word" + (wrong.Count == 0 ? "" : "; differ: " + string.Join(", ", wrong)), "spec/wording.json");
        }

        private static void WhatTheWindowSays(Action<bool, string, string> check)
        {
            var lines = Coins();
            var term = Open("Star Coin", lines);
            check(term != null && term.Draft.Word == "Pièce d'étoile" && term.Draft.Forms.Count == 2 && term.Count == 0 && !term.CanApply && term.Write() == null,
                "the window opens on the term as the file holds it: nothing changed, Apply is not offered, nothing to write", "TermEdit.Open");
            check(Open("Play", lines) == null && Open("Nowhere", lines) == null && Open("Pause", new Dictionary<string, TranslationEntry> { ["Pause"] = Line("Pause", "A") }) == null,
                "a line that is no term of a file of the format 1, or no line at all, opens no window", "a term is a window of the format 2 only");

            term.SetForm("f2", "de la pièce d'étoile!");
            check(term.Count == 1 && term.CanApply && term.Problem == null && term.WordProblems() == null,
                "changing a form is one change: Apply (1)", "TermEdit.Count");
            term.SetForm("f2", "");
            check(!term.CanApply && term.NoteOf("f2").Kind == FormNoteKind.Problem && term.NoteOf("f2").Text == EditorTermWords.ProblemEmptyForm && term.WordProblems() == null,
                "an empty form says so under THAT form, not under the word, and Apply is not offered", EditorTermWords.ProblemEmptyForm);
            term.SetForm("f2", "de la pièce [!g*0]");
            check(term.NoteOf("f2").Text == EditorTermWords.ProblemMarker, "a term marker in a form is refused under the form", EditorTermWords.ProblemMarker);
            term.SetForm("f2", "de la pièce [!L*kinds]");
            check(term.NoteOf("f2").Text == EditorTermWords.ProblemSlotMarker, "a slot in a form is another sentence", EditorTermWords.ProblemSlotMarker);
            term.SetForm("f2", "de la pièce [!v*0]");
            check(term.NoteOf("f2").Text == PlaceholderFaultWords.Invented.Replace("{token}", "[!v*0]"), "a placeholder the source does not have is named", "[!v*0] is not in the source text");

            var leaving = Open("Star Coin", lines);
            bool nothing = !leaving.RefusesToLeave();
            leaving.SetWord("Jeton");
            bool first = leaving.RefusesToLeave(), second = !leaving.RefusesToLeave();
            leaving.SetWord("Jeton2");
            bool again = leaving.RefusesToLeave();
            check(nothing && first && second && again, "leaving a term with changes nobody applied is refused once, then goes through; an edit starts over; nothing changed is never refused",
                EditorTermWords.Count(EditorTermWords.ChangesWaiting, 1));

            // Apply (N) and what Apply writes never wait for the effect: a button pressed with « … » still on the lines writes what the window holds NOW
            var pressed = Open("Star Coin", lines);
            pressed.SetWord("Jeton");
            pressed.SetForm("f2", "de la pièce !");
            check(pressed.EffectPending && pressed.Count == 2 && pressed.Write().Value.Value == "Jeton" && pressed.CanApply,
                "Apply (N) and its write are the window's own, current while the effect is still « … »", "TermEdit.Count / Write read the draft, not the effect");

            // the AI's word: a proposal is the window's word and nothing is written until Apply; kept as it came it is validated (V), retouched the person's
            var ai = Open("Star Coin", lines);
            ai.ProposeWord("Jeton d'etoile");
            check(lines["Star Coin"].Value == "Pièce d'étoile" && ai.Count == 1 && ai.CanApply && ai.Write().Value.Tag == "V" && ai.Write().Value.ValueChanged,
                "the AI's word is the window's word, the file is untouched, and kept as it came it is written V", "TermEdit.ProposeWord, LineEditing.TagOfWords");
            ai.SetWord("Jeton d'etoile!");
            bool retouched = ai.Write().Value.Tag == "H";
            ai.SetWord("Jeton d'etoile");
            check(retouched && ai.Write().Value.Tag == "V", "retouched it is the person's (H); typed back to the proposal it is the machine's again, validated (V)", "the tag follows the words");
            var aiForm = Open("Star Coin", lines);
            aiForm.SetForm("f2", "de la pièce d'étoile !");
            check(aiForm.Write().Value.Tag == "V", "a form changed beside an unchanged word keeps the line's own tag", "TermWrite.Tag");

            // the zone reaches the AI by the one door every Retranslate (AI) uses, and answers only for the term it asked about
            string zoneFile = FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "UI", "Components", "TermZone.cs"));
            if (zoneFile != null)
            {
                string zone = System.IO.File.ReadAllText(zoneFile);
                check(zone.Contains("RemoveTranslationForRetranslate(Open, storeResult: false)") && !zone.Contains("QueueForTranslation(") && !zone.Contains("TranslateWithAI(")
                      && zone.Contains("WhyNotAsk(") && zone.Contains("string.Equals(_asked, key, StringComparison.Ordinal)") && zone.Contains("string.Equals(Open, key, StringComparison.Ordinal)"),
                    "the term zone asks the AI through the one door, as a proposal, grey with its reason, and ignores an answer for another term or a closed zone", "TermZone.AskAi / Answered");
            }

            var fresh = Open("Star Coin", lines);
            fresh.SetWord("");
            check(fresh.WordProblems() == EditorTermWords.ProblemEmptyWord && !fresh.CanApply, "an empty word is refused under the word", EditorTermWords.ProblemEmptyWord);
            fresh.SetWord("Pièce [!g*0]");
            check(fresh.WordProblems() == EditorTermWords.ProblemMarker, "a term marker in the word is refused under the word", EditorTermWords.ProblemMarker);

            var hit = Open("Hit [!v*0]", lines);
            hit.SetWord("Coup");
            string said = hit.WordProblems();
            check(said != null && said.Split('\n')[0] == PlaceholderFaultWords.SequenceMissing.Replace("{sequence}", "[!v*0]")
                  && said.Contains(PlaceholderFaultWords.Count.Replace("{token}", "[!v*0]").Replace("{found}", "0").Replace("{expected}", "1")),
                "a word that loses the source's placeholder says which and how many, one fact a line", said);
            hit.SetWord("Coup fort [!v*0]");
            check(hit.WordProblems() == null && hit.CanApply, "the word that keeps its placeholder is accepted", "TermEdit.Problem");

            var added = Open("Star Coin", lines);
            added.AddForm();
            check(added.Count == 1 && !added.CanApply, "a form added and left empty counts as a change and is refused until it is filled", "Apply (1) is not offered");
            string id = added.Draft.Forms.Last().Id;
            added.SetForm(id, "pièces");
            check(added.CanApply && added.CanRemove(id), "a form made in this window is needed by nobody and may be removed again", "TermEdit.Blockers");
            check(added.RemoveForm(id) && added.Count == 0, "removing it brings the window back to what it was: nothing to apply", "the count is a difference from the stored line");
        }

        private static void WhatAFormNeededByASentenceDoes(Action<bool, string, string> check)
        {
            var lines = Coins();
            var term = Open("Star Coin", lines);
            var f1 = term.NoteOf("f1");
            check(!term.CanRemove("f1") && f1.Kind == FormNoteKind.Blocked && f1.Text == EditorTermWords.Count(EditorTermWords.FormCited, 1),
                "a form a sentence cites cannot be removed, and the note says how many", f1.Text);
            check(!term.RemoveForm("f1") && term.Draft.Forms.Count == 2, "asking it anyway changes nothing", "the button is not offered; the door refuses too");
            check(term.CanRemove("f2") && term.NoteOf("f2").Kind == FormNoteKind.None, "a form nobody cites carries no note and may go", "TermEdit.Blockers");
            term.SetForm("f1", "pièces d'étoile !");
            check(term.Effect.Texts == 1 && term.TextsLine == EditorTermWords.Count(EditorTermWords.TextsWillChange, 1) && term.ReviewLine == EditorTermWords.Count(EditorTermWords.ToReview, 1),
                "the effect is said before Apply: one text changes, and is to be read again, when the form it cites does", term.TextsLine);

            var template = new Dictionary<string, TranslationEntry>(Coins())
            {
                ["Star Coin"] = Line("Pièce d'étoile", "V", new LineFields(true, new[] { new KeyValuePair<string, string>("f1", "pièces d'étoile") },
                    new[] { new KeyValuePair<string, LineUse>("kinds", new LineUse { Form = "f1" }) }, null, null, null, null)),
            };
            var inTemplate = Open("Star Coin", template);
            check(inTemplate != null && !inTemplate.CanRemove("f1") && inTemplate.NoteOf("f1").Text.Contains(EditorTermWords.FormInTemplate),
                "a form the term's own use of a template names cannot be removed either", EditorTermWords.FormInTemplate);
        }

        private static TermIndex TermsOf(Dictionary<string, TranslationEntry> lines)
            => TermIndex.Build(lines.Where(kv => kv.Value.Fields != null && kv.Value.Fields.Term).Select(kv => new KeyValuePair<string, TranslationLine>(kv.Key, kv.Value.ToLine())).ToList());

        /// <summary>What a selection in a key offers, and what making a term of it writes (the socle's rule, asked through the window).</summary>
        private static void WhatANewTermDoes(Action<bool, string, string> check)
        {
            var lines = Coins();
            var world = new LineWorld { Lines = lines };
            var terms = TermsOf(lines);
            string Offer(string words) { var c = EditorTerm.ChoiceFor(words, world, terms); return c.HasValue ? c.Value.Action + ":" + c.Value.Key : "-"; }

            check(Offer("Star Coin") == "open-term:Star Coin" && Offer("star Coin") == "open-term:Star Coin",
                "words that are a term, or its citation with the first letter in the other case, open that term", Offer("Star Coin") + " / " + Offer("star Coin"));
            check(Offer("  Play ") == "new-term:Play" && Offer("Brand new") == "new-term:Brand new",
                "words of a plain text, or of a text the file does not hold, can become a term", Offer("  Play ") + " / " + Offer("Brand new"));
            check(Offer("Not enough Star Coins!") == "-" && Offer("Hit [!v*0]") == "-" && Offer("") == "-",
                "a text that cites terms, a key with a marker and empty words offer nothing: no path that ends in a refusal", Offer("Not enough Star Coins!") + " / " + Offer("Hit [!v*0]"));
            var oldFile = new LineWorld { Lines = new Dictionary<string, TranslationEntry> { ["Play"] = Line("Jouer", "A") } };
            check(!EditorTerm.ChoiceFor("Play", oldFile, null).HasValue, "a file of the format 1 offers nothing", "no term in a format 1 file");

            // a line the file holds BECOMES the term: its translation is the word, nothing is created twice
            var becomes = EditorTerm.OpenNew("Play", null, world, terms, NoLists);
            check(becomes != null && becomes.IsNew && becomes.Draft.Becomes && becomes.Draft.Word == "Jouer" && becomes.Count == 1 && becomes.CanApply,
                "a text the file holds becomes the term with its translation as the word: making it one is the single act waiting", becomes?.Draft.Word + " / " + becomes?.Count);
            becomes.SetWord("Jouer (verbe)");
            var write = becomes.Write();
            check(becomes.CanApply && write.HasValue && write.Value.IsNew && write.Value.Key == "Play" && write.Value.Line.Term,
                "…and Apply writes that line as a term", write.HasValue ? write.Value.Key + " term=" + write.Value.Line.Term : "no write");
            var writing = LineWriter.Term(write.Value, world);
            check(writing.Refused == null, "…the file accepts it", writing.RefusedWords);
            LineWriter.Apply(lines, "Play", writing, write.Value.Tag, () => 1);
            check(lines["Play"].Fields != null && lines["Play"].Fields.Term && lines["Play"].Value == "Jouer (verbe)" && lines.Count == 4,
                "…the same line, not a second one, now a term", lines["Play"].Value + " / " + lines.Count + " lines");

            // a key the file does not hold: the word starts as what was selected in the translation, Apply creates the line
            var fresh = EditorTerm.OpenNew("Brand new", "Neuf", world, terms, NoLists);
            check(fresh != null && fresh.Draft.Word == "Neuf" && !fresh.Draft.Becomes && fresh.CanApply,
                "a key the file does not hold starts from the words selected in the translation, and can be applied at once", fresh?.Draft.Word);
            var freshWrite = fresh.Write();
            var freshWriting = LineWriter.Term(freshWrite.Value, world);
            LineWriter.Apply(lines, "Brand new", freshWriting, freshWrite.Value.Tag, () => 2);
            check(freshWriting.Refused == null && lines.ContainsKey("Brand new") && lines["Brand new"].Fields != null && lines["Brand new"].Fields.Term && lines["Brand new"].Value == "Neuf",
                "…and Apply creates the term", freshWriting.RefusedWords);
            check(EditorTerm.OpenNew("Star Coin", null, world, terms, NoLists) == null && EditorTerm.OpenNew("Not enough Star Coins!", null, world, terms, NoLists) == null,
                "a new term is never opened on a term, nor on a text that cites terms", "the selection decides");
        }

        private static void WhatApplyWrites(Action<bool, string, string> check)
        {
            var lines = Coins();
            var world = new LineWorld { Lines = lines };
            var term = Open("Star Coin", lines);
            term.SetForm("f2", "de la pièce d'étoile !");
            var write = term.Write();
            check(write.HasValue && write.Value.Tag == "V" && !write.Value.ValueChanged,
                "a change of forms alone keeps the tag the line has, a changed word is a person's (H)", "TermEdit.Write");
            var writing = LineWriter.Term(write.Value, world);
            check(writing.Refused == null && writing.Terms.Count == 0 && writing.Value == "Pièce d'étoile", "the file takes it, and writes no other line", writing.Refused ?? "accepted");
            LineWriter.Apply(lines, "Star Coin", writing, writing.Tag, () => 99);
            check(lines["Star Coin"].Fields.Term && lines["Star Coin"].Fields.Forms.Single(f => f.Key == "f2").Value == "de la pièce d'étoile !"
                  && lines["Star Coin"].Fields.Forms.Single(f => f.Key == "f1").Value == "pièces d'étoile" && lines["Not enough Star Coins!"].Value == "Pas assez de [!g*0] !",
                "the line keeps its mark and its other forms, and no sentence is written", "Apply puts the writing where a correction lands");

            var word = Open("Star Coin", Coins());
            word.SetWord("Jeton");
            check(word.Write().Value.Tag == "H" && word.Write().Value.ValueChanged, "a changed word is written as a person's", "TermEdit.Write");

            // 🔴 the defect of the site's editor: a term whose word is changed, the sentence that cites it — open — still showed the OLD word
            var cited = Coins();
            cited["You found a Star Coin."] = Line("Vous avez trouvé une [!g*0].", "A", Links(Link("Star Coin", "0", "Pièce d'étoile")));
            var index = new LinkIndex(Casing.UpperFirst, Casing.LowerFirst);
            index.Rebuild(cited);
            string before = cited["You found a Star Coin."].ShownOrValue;
            var changing = Open("Star Coin", cited);
            changing.SetWord("Jeton d'étoile");
            check(changing.Effect.Texts == 1 && changing.TextsLine == EditorTermWords.Count(EditorTermWords.TextsWillChange, 1),
                "before Apply the window says that one text changes with the word", changing.TextsLine);
            var changingWrite = changing.Write().Value;
            var changed = LineWriter.Term(changingWrite, new LineWorld { Lines = cited });
            LineWriter.Apply(cited, "Star Coin", changed, changed.Tag, () => 99);
            index.LineChanged(cited, "Star Coin");
            check(before == "Vous avez trouvé une Pièce d'étoile." && cited["You found a Star Coin."].ShownOrValue == "Vous avez trouvé une Jeton d'étoile."
                  && cited["You found a Star Coin."].Value == "Vous avez trouvé une [!g*0].",
                "after Apply the sentence that cites the term shows its NEW word, and the file still holds the marker", cited["You found a Star Coin."].ShownOrValue);

            // what the window refuses before the click is refused at the door as well
            var bad = word.Write().Value;
            bad.Value = "Jeton [!g*0]";
            bad.Line.Value = bad.Value;
            check(LineWriter.Term(bad, new LineWorld { Lines = Coins() }).Refused != null, "a word that holds a term marker is refused by the file even when the window did not stop it", "LineWrites");
        }

        // Who wrote what a person saves: the socle's ONE rule, read by the row of a sentence, the Failures tab and the term zone.
        private static void WhatTagAPersonsSaveTakes(Action<bool, string, string> check)
        {
            check(LineEditing.TagOfWords("A", "Bonjour", "Bonjour") == "V", "an AI proposal kept as it came is written V: seen and accepted", "TagOfWords");
            check(LineEditing.TagOfWords("A", "Bonjour!", "Bonjour") == "H", "retouched, it is the person's: H", "TagOfWords");
            check(LineEditing.TagOfWords("S", "Bonjour", null) == "S" && LineEditing.TagOfWords("M", "Bonjour", null) == "M",
                "a line the mod's own (M) or skipped (S), retouched by a person, stays what it is", "as every save of the site keeps them");
            check(LineEditing.TagOfWords(null, "Bonjour", null) == "H" && LineEditing.TagOfWords("V", "Bonjour", null) == "H", "any other line a person writes is H", "TagAfterPerson");
            check(LineEditing.TagOfWords("S", "Bonjour", "Bonjour") == "S", "a skipped line stays skipped even when the words are the proposal", "stored M and S win");

            // A line that holds a translation is never saved empty (decided by the user for every editor, 2026-11-22); the row says why
            check(LineEditing.EmptiesALine("Bonjour", "") && !LineEditing.EmptiesALine("", "") && !LineEditing.EmptiesALine(null, "") && !LineEditing.EmptiesALine("Bonjour", "Salut"),
                "emptying a translated line is refused; an empty line left empty, or no line, is not a change", "LineEditing.EmptiesALine");
            string checksFile = FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "UI", "Components", "EditChecks.cs"));
            check(checksFile != null && System.IO.File.ReadAllText(checksFile).Contains("LineEditing.EmptyLineRefused"),
                "the row says the refusal in the site's words, under the field, while Save is greyed", "EditChecks.Problem");

            foreach (var panel in new[] { "InspectorPanel.cs", "TranslationParametersPanel.cs" })
            {
                string panelFile = FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "UI", "Panels", panel));
                string text = panelFile == null ? "" : System.IO.File.ReadAllText(panelFile);
                check(text.Contains("LineEditing.TagOfWords(") && !text.Contains("? \"A\" : \"H\"") && !text.Contains("SetTranslationFromEditor(_failure.Key, value, \"H\")"),
                    $"{panel} takes the tag of a save from the one rule, with no rule of its own", "LineEditing.TagOfWords");
            }
        }

        // The Failures tab keeps the sentences a MODEL was told; a person reads the site's, worked out again from what the file keeps.
        private static void WhatTheFailuresTabSays(Action<bool, string, string> check)
        {
            string source = "Take [!v*0] and [!nl]now";
            string answer = "Prends maintenant";
            Placeholders.Accepts(Backends.Prepare(source).ToSend, answer, Placeholders.FrozenSequences(Backends.Prepare(source).ToSend), out var stored);
            var attempt = new FailedAttempt { Value = answer, Errors = new List<string>(stored) };
            attempt.Errors.Add("the server answered 500");
            var kept = new List<string>(attempt.Errors);
            var said = FailureWords.Lines(source, attempt);
            string joined = string.Join(" | ", said);
            check(said.Count == kept.Count && joined.Contains(PlaceholderFaultWords.Count.Replace("{token}", "[!v*0]").Replace("{found}", "0").Replace("{expected}", "1"))
                  && !joined.Contains("the exact sequence") && !joined.Contains("appears 0 time(s) instead of 1 ") && !joined.Contains("does not exist in the source") && said[said.Count - 1] == "the server answered 500",
                "a refused proposal says each placeholder fault in the site's sentence, and what is not one keeps its words", joined);
            check(attempt.Errors.SequenceEqual(kept), "what the file keeps is never rewritten: the same stored sentences, so an older file reads the same", "translations.json.failures");
            var empty = new FailedAttempt { Value = "", Errors = new List<string>(stored) };
            check(FailureWords.Lines(source, empty).SequenceEqual(stored), "a proposal with no text keeps its stored words (an empty answer is every fault to a model, none to a person)", "Placeholders.EditFaults says nothing of an empty edit");
            var foreign = new FailedAttempt { Value = answer, Errors = new List<string> { "character '[' appears 1 time(s) instead of 2" } };
            check(FailureWords.Lines("Hello", foreign).SequenceEqual(foreign.Errors), "a sentence that is not exactly a placeholder fault is left as it was", "bracket count: for a model only");
            // each KIND of fact the socle names is said in the product's words, the tags as the game writes them, and what is stored is never rewritten
            List<string> StoredFor(string src, string ans) => AnswerFaults.Of(src, ans).Select(AnswerFaults.ModelSentence).ToList();
            List<string> PersonFor(string src, string ans) => FailureWords.Lines(src, new FailedAttempt { Value = ans, Errors = StoredFor(src, ans) });
            string years = "[!v*0]\u5E74[!v*1]\u6708[!v*2]\u65E5";
            var kinds = new (string Name, string Source, string Answer, string Expected)[]
            {
                ("brackets", "Save", "Save [F5]", "\"[\": found 1, expected 0"),
                ("labels", "[Att] Strike", "Att Strike", "Brackets missing around [Att]"),
                ("letters added", "v[!v*0].[!v*1]f[!v*2]", "v[!v*0].v[!v*1]f[!v*2]", "Extra letters between [!v*0] and [!v*1]: \".v\""),
                ("values run together", years, "[!v*2] [!v*1] [!v*0]", "Nothing between [!v*0] and [!v*1]. The source has \"\u5E74\"."),
                ("tag out of order", "Say <color=red>Hi</color> now", "Dis [!t*1]Salut[!t*0] maintenant", "</color> comes before <color=red>"),
                ("tag emptied", "A <b>x</b> B <i>y</i> C", "A [!t*0][!t*1] B [!t*3]y[!t*2] C", "Nothing between <b> and </b>. The source has words there."),
                ("tag invented", "Chief", "<b>Chef</b>", "<b> is not in the source text"),
            };
            var unsaid = new List<string>();
            foreach (var kind in kinds)
            {
                var storedHere = StoredFor(kind.Source, kind.Answer);
                var person = PersonFor(kind.Source, kind.Answer);
                if (storedHere.Count == 0 || person.Count != storedHere.Count || !person.Contains(kind.Expected) || person.Any(line => line.Contains("[!t*")))
                    unsaid.Add(kind.Name + " -> " + string.Join(" | ", person));
            }
            check(unsaid.Count == 0, "every kind of refusal is said in the product's words, with the game's own tags and no token of ours" + (unsaid.Count == 0 ? "" : "; wrong: " + string.Join("; ", unsaid)), "AnswerFaults.Of -> AnswerFaultWords");

            // the markup an edit loses, said as the placeholders are: one fact, one sentence, the game's own tags
            string FromEdit(string src, string edited) => string.Join(" | ", Markup.KeptByEdit(src, edited).Select(AnswerFaultWords.Own));
            check(FromEdit("<u>Save</u> now", "Enregistrer maintenant") == "<u>: found 0, expected 1 | </u>: found 0, expected 1" && FromEdit("<u>Save</u> <u>now</u>", "Enregistrer maintenant") == "<u>: found 0, expected 2 | </u>: found 0, expected 2"
                  && FromEdit("<b>Hi</b>", "</b>Salut<b>") == "</b> comes before <b>" && FromEdit("<b>Hi</b>", "<b></b> Salut").StartsWith("Nothing between <b> and </b>."),
                "what an edit lost of the markup is said in the same words as a placeholder: a count, an order, an emptied pair", FromEdit("<u>Save</u> now", "Enregistrer maintenant"));

            // what a person reads of her OWN typing (the row of a sentence, the term zone) is judged against the key, whose tags are still the game's:
            // no token of ours (« [!t*N] ») can be in a sentence there, so none needs the game's words put back
            string tagged = "<color=red>Take [!v*0]</color> and <b>go</b>[!nl]";
            var typed = Placeholders.EditFaults(tagged, "Prends <color=red>tout</color>");
            string typedSaid = string.Join(" | ", typed.Select(PlaceholderFaultWords.Say));
            check(typed.Count > 0 && !typedSaid.Contains("[!t*") && AnswerFaults.GameWords(tagged, typedSaid) == typedSaid,
                "a placeholder fault in what a person types never shows a token of ours, so the row and the zone need no GameWords", typedSaid);

            string wordingFile = FormatTwoIndexChecks.Find(System.IO.Path.Combine("common", "spec", "wording.json"));
            if (wordingFile != null)
            {
                var entries = (Newtonsoft.Json.Linq.JObject)Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(wordingFile))["entries"];
                string Text(string key) => (string)entries[key]["text"];
                var five = new[] { ("answer.labels_lost", AnswerFaultWords.LabelsLost), ("answer.letters_added", AnswerFaultWords.LettersAdded), ("answer.values_joined", AnswerFaultWords.ValuesJoined),
                                   ("answer.tag_order", AnswerFaultWords.TagOrder), ("answer.tag_emptied", AnswerFaultWords.TagEmptied) };
                var differ = five.Where(pair => Text(pair.Item1) != pair.Item2).Select(pair => pair.Item1).ToList();
                check(differ.Count == 0, "the five sentences about an answer of the AI are the socle's, word for word" + (differ.Count == 0 ? "" : "; differ: " + string.Join(", ", differ)), "spec/wording.json answer.*");
            }
            string panel = System.IO.File.ReadAllText(FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "UI", "Panels", "TranslationParametersPanel.cs")));
            check(panel.Contains("FailureWords.Lines(") && !panel.Contains("string.Join(\"; \", attempt.Errors)"),
                "the Failures tab reads the reasons through FailureWords, never the stored sentences straight", "TranslationParametersPanel.ShowAttempt");
        }

        private static void WhatItCosts(Action<bool, string, string> check)
        {
            var report = new System.Text.StringBuilder();
            double worstOpen = 0, worstKey = 0; long worstKb = 0;
            var lists = new List<KeyValuePair<string, IReadOnlyList<string>>> { new KeyValuePair<string, IReadOnlyList<string>>("kinds", new[] { "Sword", "Axe" }) };
            foreach (int size in new[] { 20000, 118000 })
            {
                var big = new Dictionary<string, TranslationEntry>(size);
                for (int i = 0; i < size - 2400; i++) big["word " + i] = Line("mot " + i, "A");
                for (int i = 0; i < 2000; i++) big["Sentence " + i + " of [!g*0]"] = Line("Phrase " + i + " de [!g*0]", "A", Links(Link("Sword", "f1", "epees")));
                for (int i = 0; i < 400; i++) big["Take [!L*kinds] " + i] = Line("Prendre [!L*kinds] " + i, "A");
                big["Sword"] = Line("Epee", "V", Forms("f1", "epees", "f2", "de l'epee"));
                GC.Collect();
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var term = EditorTerm.Open("Sword", new LineWorld { Lines = big }, lists);
                bool blockedF1 = !term.CanRemove("f1"), freeF2 = term.CanRemove("f2");
                double open = watch.Elapsed.TotalMilliseconds;
                // a key press: the word changes, then what the window says is asked again
                watch.Restart();
                int texts = 0;
                bool pendingKept = true;
                string typed = "Epee";
                for (int key = 0; key < 5; key++)
                {
                    typed += (char)('a' + key);
                    term.SetWord(typed);
                    term.SetForm("f1", typed + "s");
                    var lines = term.TextsLine + term.ReviewLine;
                    pendingKept &= !term.EffectCurrent && lines.Contains(EditorTerm.Pending);
                    var note = term.NoteOf("f1");
                    var words = term.WordProblems();
                }
                double perKey = watch.Elapsed.TotalMilliseconds / 5;
                // the effect, asked once when the typing has stopped
                watch.Restart();
                term.Settle();
                double effectMs = watch.Elapsed.TotalMilliseconds;
                texts = term.Effect.Texts;
                long kb = (GC.GetAllocatedBytesForCurrentThread() - a0) / 1024;
                worstOpen = Math.Max(worstOpen, open); worstKey = Math.Max(worstKey, perKey); worstKb = Math.Max(worstKb, kb);
                report.Append($"[{big.Count} lines] open {open:F0} ms, a key {perKey:F1} ms, the effect once {effectMs:F0} ms, {kb / 1024} MB, texts {texts}, blocked {blockedF1}/{freeF2}; ");
                check(pendingKept, "a key pressed never works the effect out: its two lines say « … » until the typing has stopped", "TextsLine / ReviewLine while EffectPending");
                check(blockedF1 && freeF2 && texts >= 2000, $"on {big.Count} lines the window finds who needs a form and what changes ({texts} texts)", "TermEdit.Blockers and Effect");
            }
            check(true, "MEASURED opening the window of a term and a key pressed in it: " + report, "the click that opens the zone, then each key");
            check(worstKb < 400 * 1024, $"opening a window and typing five keys on 118 000 lines allocates under 400 MB (worst {worstKb / 1024} MB)", "bytes, the same on every machine");
        }
    }
}
