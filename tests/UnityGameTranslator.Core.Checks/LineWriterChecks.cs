using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The two writers that used to lose a line's fields: a person's correction and a machine's retranslation. Sequences on a
    /// small file — the rules themselves (editing, finding, what a writer owes) are the socle's and held there; what is held
    /// HERE is that the mod calls them, keeps what they hand back, and refuses as they say.
    /// </summary>
    internal static class LineWriterChecks
    {
        private static TranslationEntry Line(string value, string tag, LineFields fields = null)
            => new TranslationEntry { Value = value, Tag = tag, Fields = fields, Index = 1 };

        private static LineFields Term(params string[] idAndText)
        {
            var forms = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < idAndText.Length; i += 2) forms.Add(new KeyValuePair<string, string>(idAndText[i], idAndText[i + 1]));
            return new LineFields(true, forms, null, null, null, null, null);
        }

        private static LineFields Links(params LineLink[] links) => new LineFields(false, null, null, null, null, links, null);

        private static LineLink Link(string by, string form, string was, string to = "Star Coin")
            => new LineLink { To = to, Form = form, By = by, Was = was };

        private static LineWorld World()
        {
            var lines = new Dictionary<string, TranslationEntry>
            {
                ["Star Coin"] = Line("Pièce d'étoile", "V", Term("f1", "pièces d'étoile")),
                ["Not enough Star Coin!"] = Line("Pas assez de [!g*0] !", "A", Links(Link("A", "f1", "pièces d'étoile"))),
                ["Collect the Star Coin."] = Line("Ramassez [!g*0].", "H", Links(Link("H", null, "la pièce d'étoile"))),
                ["Play"] = Line("Jouer", "A"),
            };
            return new LineWorld { Lines = lines };
        }

        public static void Run(Action<bool, string, string> check)
        {
            WhenAPersonCorrects(check);
            WhenAWordNoTermKnowsIsTyped(check);
            WhenTwoWordsAskTwoQuestions(check);
            WhenAFileIsOfTheFormat1(check);
            WhatTheRowDrawsOfALinkedSentence(check);
            WhereATermIsWrittenAndNotLinked(check);
            WhenTheMachineRetranslates(check);
            WhatTheMachineMayNotChange(check);
            WhereTheCorrectionLands(check);
            TheDoorsUseThem(check);
        }

        // The in-place edit it replaced, replayed on a file of the format 1: what it did, this does.
        private static void WhereTheCorrectionLands(Action<bool, string, string> check)
        {
            var lines = new Dictionary<string, TranslationEntry>
            {
                ["Play"] = new TranslationEntry { Value = "Jouer", Tag = "A", Index = 7 },
                ["Quit"] = new TranslationEntry { Value = "Quitter", Tag = "A" },
            };
            var world = new LineWorld { Lines = lines };
            var play = lines["Play"];
            var quit = lines["Quit"];
            long counter = 100;

            var edited = LineWriter.Correct("Play", play, "Lancer", world);
            var grown = LineWriter.Apply(lines, "Play", edited, "H", () => ++counter);
            check(ReferenceEquals(lines["Play"], play) && play.Value == "Lancer" && play.Tag == "H" && play.Index == 7 && play.Fields == null
                  && grown.Count == 0 && counter == 100,
                "a correction of a line of a file of the format 1 edits the very same entry: words and tag set, capture order kept, no field, nothing counted",
                "the content hash, the read-back and the router hold lines by reference");

            var noIndex = LineWriter.Correct("Quit", quit, "Sortir", world);
            LineWriter.Apply(lines, "Quit", noIndex, "H", () => ++counter);
            check(ReferenceEquals(lines["Quit"], quit) && quit.Value == "Sortir" && quit.Index == 101 && counter == 101,
                "a line with no capture order is given the next one, and only it", "the same defensive step as before");

            var fresh = LineWriter.Correct("New", null, "Nouveau", world);
            LineWriter.Apply(lines, "New", fresh, "H", () => ++counter);
            check(lines["New"].Value == "Nouveau" && lines["New"].Tag == "H" && lines["New"].Index == 102 && lines["New"].Fields == null && lines.Count == 3,
                "a text the file did not hold becomes a line of its own, with the next capture order", "an editor may save a text nobody captured");

            // What a person is told when the writer will not write: ONE sentence, said where the panel says its other refusals.
            string core = FindCore();
            string panels = Path.Combine(core, "UI", "Panels");
            string inspector = File.ReadAllText(Path.Combine(panels, "InspectorPanel.cs")).Replace("\r\n", "\n");
            string failures = File.ReadAllText(Path.Combine(panels, "TranslationParametersPanel.cs")).Replace("\r\n", "\n");
            check(Regex.IsMatch(inspector, @"if \(saved\.NotSaved != null\)\s*\{\s*_statusLabel\.Say\(saved\.NotSaved\);")
                  && Regex.IsMatch(failures, @"string notSaved = TranslatorCore\.SetTranslationFromEditor\([^;]*;\s*if \(notSaved != null\)\s*\{\s*_failStatus\.Say\(notSaved\);"),
                "both panels that save a correction say a refusal in their status line and stop — never « Saved »",
                "Inspector.Status (screens/inspector.json) and Failures.FailStatus (screens/tools.json): the lines the screens already say their other refusals in");
        }

        private static void WhenAPersonCorrects(Action<bool, string, string> check)
        {
            var world = World();
            var sentence = world.Lines["Not enough Star Coin!"];
            string shown = "Pas assez de pièces d'étoile !";

            var same = LineWriter.Correct("Not enough Star Coin!", sentence, shown, world);
            check(!same.Changed && same.Refused == null, "a sentence saved as it was shown writes nothing", "typing nothing is not a change of the file");

            var outside = LineWriter.Correct("Not enough Star Coin!", sentence, "Pas assez de pièces d'étoile, désolé !", world);
            check(outside.Changed && outside.Refused == null && outside.Value == "Pas assez de [!g*0], désolé !"
                  && outside.Fields.Links.Count == 1 && outside.Fields.Links[0].To == "Star Coin" && outside.Fields.Links[0].By == "H"
                  && outside.Fields.Links[0].Was == "pièces d'étoile",
                "a correction outside the linked words keeps the link, now set by a person, and the marker where the words are",
                "the fields used to be left on a line whose words had moved under them (or dropped by a rebuilt line)");

            var known = LineWriter.Correct("Not enough Star Coin!", sentence, "Pas assez de pièce d'étoile !", world);
            check(known.Refused == null && known.Value == "Pas assez de [!g*0] !" && known.Fields.Links[0].To == "Star Coin"
                  && known.Fields.Links[0].Form != "f1" && known.Fields.Links[0].Case == LinkReading.LowerFirst,
                "the words retyped as another writing the term already has: the link follows it", "no question, no new form");

            var erased = LineWriter.Correct("Not enough Star Coin!", sentence, "Pas assez de  !", world);
            check(erased.Refused == null && erased.Value == "Pas assez de  !" && erased.Fields == null,
                "the linked words erased: the link goes with them, and the line holds no field", "a marker with nothing behind it is what the writer's rule refuses");

            var typed = LineWriter.Correct("Not enough Star Coin!", sentence, "Pas [!g*1] assez de pièces d'étoile !", world);
            check(typed.Refused == "text-has-link-marker", "a marker typed into the clear text is refused", "a person never writes one");

            // The person edits the term itself: its words change, nothing else on the line.
            var term = world.Lines["Star Coin"];
            var termEdit = LineWriter.Correct("Star Coin", term, "Pièce stellaire", world);
            check(termEdit.Refused == null && termEdit.Value == "Pièce stellaire" && termEdit.Fields.Term
                  && termEdit.Fields.Forms.Count == 1 && termEdit.Fields.Forms[0].Value == "pièces d'étoile",
                "a term's words corrected keep its mark and its written forms", "the line used to be rebuilt as {v, t, i}");
        }

        private static void WhenAWordNoTermKnowsIsTyped(Action<bool, string, string> check)
        {
            var world = World();
            var sentence = world.Lines["Not enough Star Coin!"];
            string typedWords = "Pas assez de jetons !";

            var asked = LineWriter.Correct("Not enough Star Coin!", sentence, typedWords, world);
            check(asked.Refused == LineWriter.NeedsAnswer && asked.Question.HasValue && asked.Question.Value.Entry == "Star Coin"
                  && asked.Question.Value.Text == "jetons" && sentence.Value == "Pas assez de [!g*0] !",
                "words that are no known writing of the term are a QUESTION, and nothing is written until it is answered",
                "no panel asks it yet: the writer refuses rather than guess, and the line is untouched");

            var forAll = LineWriter.Finish(LineWriter.Answer(asked.Edit.Value, EditAnswer.AllTexts, world), world);
            check(forAll.Refused == null && forAll.Value == "Pas assez de [!g*0] !" && forAll.Terms.Count == 1 && forAll.Terms[0].Key == "Star Coin"
                  && forAll.Terms[0].Value.Forms.Any(f => f.Value == "jetons") && forAll.Terms[0].Value.Term
                  && forAll.Fields.Links[0].Form == forAll.Terms[0].Value.Forms.First(f => f.Value == "jetons").Key,
                "« All texts »: the words become a written form of the term, and the link points at it",
                "the term's line grows — what reads it must be told (the caller does)");

            var onlyHere = LineWriter.Finish(LineWriter.Answer(asked.Edit.Value, EditAnswer.OnlyThisText, world), world);
            check(onlyHere.Refused == null && onlyHere.Terms.Count == 0 && onlyHere.Fields.Links[0].Own == "jetons" && onlyHere.Fields.Links[0].To == "Star Coin",
                "« Only this text »: the link keeps its term and gets a writing of its own, the term is not touched", "it never follows the term");
        }

        // The panel keeps the edit between its calls: the first answer is not lost when the second question comes. (The writer used to take
        // the answer as a parameter of one more call, so a second question asked the first again, for ever.)
        private static void WhenTwoWordsAskTwoQuestions(Action<bool, string, string> check)
        {
            var world = World();
            world.Lines["Key"] = Line("Clé", "V", Term("f1", "clés"));
            world.Lines["Take the Key and the Star Coin."] = Line("Prenez la [!g*0] et la [!g*1].", "A",
                Links(Link("A", null, "Clé", "Key"), Link("A", null, "Pièce d'étoile", "Star Coin")));
            var sentence = world.Lines["Take the Key and the Star Coin."];
            // two keystrokes' worth of change, one after the other (the socle's diff is ONE hunk a step: a paste over both words would be one
            // change straddling the words between, which loses both links)
            var typing = LineWriter.Open("Take the Key and the Star Coin.", sentence, world);
            typing = LineEditing.Type(typing, "Prenez la clef et la Pièce d'étoile.");
            typing = LineEditing.Type(typing, "Prenez la clef et la pièce stellaire.");

            var first = LineWriter.Finish(typing, world);
            check(first.Refused == LineWriter.NeedsAnswer && first.Question.HasValue && first.Question.Value.Entry == "Key" && first.Edit.HasValue,
                "two groups of words that are no writing of their terms: the first is asked, and the edit to keep comes with it", $"one question at a time, in the order of the text (refused {first.Refused}, question for {first.Question?.Entry}, edit kept {first.Edit.HasValue})");

            var second = LineWriter.Finish(LineWriter.Answer(first.Edit.Value, EditAnswer.AllTexts, world), world);
            check(second.Refused == LineWriter.NeedsAnswer && second.Question.HasValue && second.Question.Value.Entry == "Star Coin" && second.Edit.HasValue,
                "the first answered, the SECOND is asked — not the first again", "the answer stays in the edit the panel keeps");

            var done = LineWriter.Finish(LineWriter.Answer(second.Edit.Value, EditAnswer.OnlyThisText, world), world);
            check(done.Refused == null && done.Question == null && done.Value == "Prenez la [!g*0] et la [!g*1]."
                  && done.Terms.Count == 1 && done.Terms[0].Key == "Key" && done.Terms[0].Value.Forms.Any(f => f.Value == "clef")
                  && done.Fields.Links[0].To == "Key" && done.Fields.Links[1].To == "Star Coin" && done.Fields.Links[1].Own == "pièce stellaire",
                "both answered: the first words become a form of their term for all texts, the second stay this sentence's own",
                "two answers, two effects, one write");
            check(done.Tag == "H", "and the tag a person's writing takes is H", "LineEditing.TagAfterPerson");
        }

        private static void WhenAFileIsOfTheFormat1(Action<bool, string, string> check)
        {
            var lines = new Dictionary<string, TranslationEntry> { ["Play"] = Line("Jouer", "A"), ["Note"] = Line("Voir [!g*0] (jeu)", "A") };
            var world = new LineWorld { Lines = lines };
            string typed = "Lancer [!g*0]";
            var result = LineWriter.Correct("Play", lines["Play"], typed, world);
            check(result.Refused == null && ReferenceEquals(result.Value, typed) && result.Fields == null,
                "a line of a file of the format 1 goes through as the very same string, a marker-like text included", "it is the game's text there");
            var gameText = LineWriter.Correct("Note", lines["Note"], "Voir [!g*0] (jeu) encore", world);
            check(gameText.Refused == null && gameText.Value == "Voir [!g*0] (jeu) encore" && gameText.Fields == null,
                "and so is a line whose words spell the marker, in a file with no field", "a marker alone makes no file of the format 2");
            var again = LineWriter.Retranslated("Play", lines["Play"], "Jouer encore", TermIndex.Build(new KeyValuePair<string, TranslationLine>[0]), world);
            check(again.Refused == null && again.Value == "Jouer encore" && again.Fields == null,
                "a retranslation of such a line is the model's text, as it was", "no field, nothing to find");

            // What a player of today sees of the question the editor row can now ask: NOTHING. Many corrections, of many shapes, of many lines
            // of a file of the format 1 — none of them asks, none is refused for want of an answer, each is written as the string it was.
            var random = new Random(1114);
            var keys = new[] { "Play", "Collect the Star Coin.", "Not enough Star Coins!", "[!v*0] coins", "<b>Hold</b> to run", "Note [!g*0] (jeu)" };
            var bank = new[] { "Jouer", "Ramassez la pièce d'étoile.", "pièces d'étoile", "Pas assez de [!g*0] !", "<b>Maintenez</b>", "", " ", "x", "[!g*3]", "[!L*a]", "[!T*0]", "a b c d e f g h i j k l m n o p" };
            int asked = 0, refused = 0, written = 0, tried = 3000;
            for (int t = 0; t < tried; t++)
            {
                var plain = new Dictionary<string, TranslationEntry>();
                foreach (string k in keys) plain[k] = Line(bank[random.Next(bank.Length)], random.Next(2) == 0 ? "A" : "H");
                string key = keys[random.Next(keys.Length)];
                string text = string.Join(random.Next(2) == 0 ? " " : "", Enumerable.Range(0, random.Next(0, 4)).Select(_ => bank[random.Next(bank.Length)]));
                var done = LineWriter.Correct(key, plain[key], text, new LineWorld { Lines = plain });
                if (done.Question.HasValue || done.Refused == LineWriter.NeedsAnswer) asked++;
                else if (done.Refused != null) refused++;
                else written++;
            }
            check(asked == 0 && written > tried / 2, $"no correction of a line of a file of the format 1 ever asks a question ({tried} tried: {written} written, {refused} refused for another reason, {asked} asked)",
                "the row's question is there for a sentence with a link; a player of today has none, so the row looks as it did");
            check(EditorQuestions.Words(new EditQuestion { Entry = "Star Coin", Text = "pièces stellaires" }) == "“pièces stellaires” is a new form of “Star Coin”. Apply to:"
                  && EditorQuestions.AllTexts == "All texts" && EditorQuestions.OnlyThisText == "Only this text",
                "the question and its two answers are said in the site's words (editor.question, editor.all_texts, editor.only_this_text)", "the same fact reads the same in every editor");
        }

        // What an editor row draws of a sentence that cites a term (Engine/EditorEdit, the preview, the pills, the act on a passage), on the socle's own
        // example: nothing is drawn by the panel that this does not say first.
        private static void WhatTheRowDrawsOfALinkedSentence(Action<bool, string, string> check)
        {
            var world = World();
            var edit = LineWriter.Open("Not enough Star Coin!", world.Lines["Not enough Star Coin!"], world);
            var preview = EditorEdit.Preview(edit, world);
            check(preview.Passages.Count == 1 && preview.Text == "Pas assez de pièces d'étoile !" && EditorEdit.Words(preview, preview.Passages[0]) == "pièces d'étoile",
                "the preview holds the sentence in clear and the words of each passage", "never a marker");
            string coloured = EditorEdit.Coloured(preview, p => "#6CB6FF");
            check(coloured == "Pas assez de <color=#6CB6FF>pièces d'étoile</color> !", "the words that come from a term are in colour, the rest as it is", coloured);
            check(!EditorEdit.Changed(edit, world), "a sentence just opened differs from the file in nothing", "Save stays grey");
            var unlinked = EditorEdit.Unlink(edit, 0, world);
            check(unlinked.Problem == null && unlinked.Edit.Text == edit.Text && EditorEdit.Changed(unlinked.Edit, world),
                "unlinking changes no word and still counts as a change", "the row's Save must wake for it");
            check(EditorEdit.Preview(unlinked.Edit, world).Passages.Count == 0 && EditorEdit.Coloured(EditorEdit.Preview(unlinked.Edit, world), p => "#6CB6FF") == "Pas assez de pièces d'étoile !",
                "…and the unlinked words are no passage any more, shown plain", "the colour goes with the link");
            var typed = LineEditing.Type(edit, "Pas assez de pièces ! (fin)");
            check(EditorEdit.Changed(typed, world), "a word typed is a change", "judged against the state at opening");
        }

        // A sentence whose SOURCE cites a term that the translation writes with no link: the places the editor proposes, each with its state, and the act that
        // makes one a link. Nothing is linked by guessing: a place is proposed, a person links it.
        private static void WhereATermIsWrittenAndNotLinked(Action<bool, string, string> check)
        {
            LineWorld WorldOf(string translation, LineFields fields = null)
                => new LineWorld
                {
                    Lines = new Dictionary<string, TranslationEntry>
                    {
                        ["Star Coin"] = Line("Pièce d'étoile", "V", Term("f1", "pièces d'étoile")),
                        ["Collect the Star Coin."] = Line(translation, "H", fields),
                    },
                };
            TermIndex TermsOf(LineWorld world) => TermIndex.Build(world.Lines.Select(kv => new KeyValuePair<string, TranslationLine>(kv.Key, kv.Value.ToLine())));
            List<EditorPlace> PlacesOf(LineWorld world, out LineEdit edit)
            {
                edit = LineWriter.Open("Collect the Star Coin.", world.Lines["Collect the Star Coin."], world);
                return EditorEdit.Places(edit, TermsOf(world), world);
            }

            var one = WorldOf("Ramassez la pièce d'étoile.");
            var places = PlacesOf(one, out var edit1);
            check(places.Count == 1 && places[0].Term == "Star Coin" && places[0].State == EditorEdit.FoundWord && edit1.Text.Substring(places[0].Start, places[0].Length).ToLowerInvariant() == "pièce d'étoile",
                "a term the source cites and the translation writes once is a place proposed (Found)", "the words as the term writes them, nothing linked");

            var twice = WorldOf("Ramassez la pièce d'étoile, puis une autre pièce d'étoile.");
            var several = PlacesOf(twice, out _);
            check(several.Count == 2 && several.All(p => p.State == EditorEdit.SeveralWord), "written twice: two places, each Found several times", "which one is the link is not known");

            var none = PlacesOf(WorldOf("Ramassez la monnaie."), out _);
            check(none.Count == 1 && none[0].Start < 0 && none[0].State == EditorEdit.NotFoundWord, "written nowhere: Not found, no place", "a pill that says so, no act");

            var refusedFields = new LineFields(false, null, null, null, null, null, new[] { "Star Coin" });
            var refused = PlacesOf(WorldOf("Ramassez la pièce d'étoile.", refusedFields), out _);
            check(refused.Count == 1 && refused[0].State == EditorEdit.RefusedWord && refused[0].Start < 0, "a term the sentence refuses (unlinked) is Not this term, never proposed", "a decision a person took");

            var preview = EditorEdit.Preview(edit1, one);
            var pills = EditorEdit.Pills(preview, places, -1, -1);
            check(pills.Count == 1 && pills[0].Kind == PillKind.Place && pills[0].Tip == EditorEdit.FoundWord, "the pills are the passages, then the places, each tipped with its state", "one place, one pill");

            var act = EditorEdit.LinkPlace(edit1, places[0], one);
            var linkedPreview = EditorEdit.Preview(act.Edit, one);
            check(act.Problem == null && linkedPreview.Passages.Count == 1 && linkedPreview.Passages[0].Term == "Star Coin" && !linkedPreview.Pending && EditorEdit.Changed(act.Edit, one),
                "Link to term on a place makes it a passage of that term, with no question (the words are a known writing), and Save wakes", "a link is a person's act");
            var finished = LineWriter.Finish(act.Edit, one);
            check(finished.Refused == null && finished.Question == null && finished.Fields != null && finished.Fields.Links != null && finished.Fields.Links.Count == 1 && finished.Value == "Ramassez la [!g*0].",
                "…and saving writes the link and the marker", "the line the file will hold");
            check(EditorEdit.Places(act.Edit, TermsOf(one), one).Count == 0,
                "once linked, the term is no place proposed any more", "it is a passage now");
        }

        private static TermIndex Terms(LineWorld world)
            => TermIndex.Build(world.Lines.Select(kv => new KeyValuePair<string, TranslationLine>(kv.Key, kv.Value.ToLine())));

        private static void WhenTheMachineRetranslates(Action<bool, string, string> check)
        {
            var world = World();
            var index = Terms(world);
            var sentence = world.Lines["Not enough Star Coin!"];
            sentence.Tag = "A";

            // The machine's own link, found again: once in the text.
            var again = LineWriter.Retranslated("Not enough Star Coin!", sentence, "Il manque des pièces d'étoile !", index, world);
            check(again.Refused == null && again.Value == "Il manque des [!g*0] !" && again.Fields.Links.Count == 1
                  && again.Fields.Links[0].To == "Star Coin" && again.Fields.Links[0].Form == "f1" && again.Fields.Links[0].By == "A",
                "a retranslation finds the link again where the term is written ONCE: the marker, the form, set by the machine",
                "the line used to be rebuilt without its link when a retranslation was taken");

            var none = LineWriter.Retranslated("Not enough Star Coin!", sentence, "Il manque de la monnaie !", index, world);
            check(none.Refused == null && none.Value == "Il manque de la monnaie !" && none.Fields == null,
                "the term not written in the new words: no link, and the words are the model's untouched", "a link is known, never guessed");

            var twice = LineWriter.Retranslated("Not enough Star Coin!", sentence, "Pièce d'étoile et pièces d'étoile !", index, world);
            check(twice.Fields == null || twice.Fields.Links == null, "the term written twice is no link", "which of the two is the link is not known");

            // A person's link: kept when its exact words are found once, named when not.
            var collect = world.Lines["Collect the Star Coin."];
            var kept = LineWriter.Retranslated("Collect the Star Coin.", collect, "Prenez la pièce d'étoile.", index, world);
            // (a line a person wrote is the machine's to change only where the socle allows: tag H is refused in the format 2)
            check(kept.Refused == LineWrites.MachineChangedPersonLine, "the machine does not rewrite a line a person wrote", "the socle's rule, as it is for every writer");

            collect.Tag = "A";
            var keptLink = LineWriter.Retranslated("Collect the Star Coin.", collect, "Ramassez la pièce d'étoile.", index, world);
            check(keptLink.Refused == null && keptLink.Value == "Ramassez [!g*0]." && keptLink.Fields.Links[0].By == "H" && keptLink.Fields.Links[0].Was == "la pièce d'étoile",
                "a link a person set is kept when its exact words are found once", "the machine never replaces a person's decision");

            // a term the retranslation wraps in a sign or a tag is still found (the socle's word edge, 0a7440c: a `*` or a `<b>` is no letter of the word)
            var starred = LineWriter.Retranslated("Collect the Star Coin.", collect, "Ramassez *la pièce d'étoile*.", index, world);
            var tagged = LineWriter.Retranslated("Collect the Star Coin.", collect, "Ramassez <b>la pièce d'étoile</b>.", index, world);
            check(starred.Refused == null && starred.Value == "Ramassez *[!g*0]*." && starred.Fields.Links.Count == 1 && starred.LinksLost.Count == 0
                  && tagged.Refused == null && tagged.Value == "Ramassez <b>[!g*0]</b>." && tagged.Fields.Links.Count == 1 && tagged.LinksLost.Count == 0,
                "a link a person set is found again when the new words wear `*` or a tag", "it was LOST before the word edge was Unicode's: UAX #14 stuck `*` and `<` to the letters");
            var machineStarred = LineWriter.Retranslated("Not enough Star Coin!", sentence, "Il manque des *pièces d'étoile* !", index, world);
            check(machineStarred.Refused == null && machineStarred.Value == "Il manque des *[!g*0]* !" && machineStarred.Fields.Links.Count == 1,
                "…and so is the machine's own", "the same word edge");

            var lost = LineWriter.Retranslated("Collect the Star Coin.", collect, "Prenez la monnaie.", index, world);
            check(lost.Refused == null && lost.Value == "Prenez la monnaie." && lost.LinksLost.Count == 1 && lost.LinksLost[0].To == "Star Coin",
                "a link a person set whose words are not found again is lost, and named", "said, never dropped in silence");

            // The FIRST translation of a line the game just showed (no line before): linked to what its source cites, in a file that has terms.
            var fresh = LineWriter.Retranslated("Buy a Star Coin", null, "Achetez une pièce d'étoile", index, world);
            check(fresh.Refused == null && fresh.Value == "Achetez une [!g*0]" && fresh.Fields != null && fresh.Fields.Links.Count == 1
                  && fresh.Fields.Links[0].To == "Star Coin" && fresh.Fields.Links[0].By == "A" && !fresh.Fields.Term,
                "a new line of the machine is linked to the term its source cites, as a retranslation is",
                "a line translated while playing came in bare: the file lost its links between two optimisations");
            var freshNone = LineWriter.Retranslated("Buy a Star Coin", null, "Achetez de la monnaie", index, world);
            check(freshNone.Refused == null && freshNone.Value == "Achetez de la monnaie" && freshNone.Fields == null,
                "…and stays bare when the term is not written in its words", "a link is known, never guessed");
            var noTerms = LineWriter.Retranslated("Buy a Star Coin", null, "Achetez une pièce d'étoile", TermIndex.Build(new KeyValuePair<string, TranslationLine>[0]), world);
            check(noTerms.Refused == null && noTerms.Value == "Achetez une pièce d'étoile" && noTerms.Fields == null,
                "a file with no term: the new line is the model's words, as before", "nothing of the format 2 is added to a file of the format 1");
        }

        private static void WhatTheMachineMayNotChange(Action<bool, string, string> check)
        {
            var world = World();
            var index = Terms(world);
            var star = world.Lines["Star Coin"];
            var term = LineWriter.Retranslated("Star Coin", star, "Pièce stellaire", index, world);
            check(term.Refused == LineWrites.MachineChangedPersonLine,
                "the machine does not retranslate a term a person validated (tag V)", "its words and forms are decided");

            star.Tag = "A";
            var machineTerm = LineWriter.Retranslated("Star Coin", star, "Pièce stellaire", index, world);
            check(machineTerm.Refused == null && machineTerm.Fields.Term && machineTerm.Fields.Forms.Count == 1 && machineTerm.Value == "Pièce stellaire",
                "a term of the machine's own is retranslated with its mark and its forms kept", "retranslating its words does not forget what it is");
        }

        private static void TheDoorsUseThem(Action<bool, string, string> check)
        {
            string core = FindCore();
            if (core == null) { check(false, "the Core's source is found", "this check reads it"); return; }
            string source = File.ReadAllText(Path.Combine(core, "TranslatorCore.cs")).Replace("\r\n", "\n");
            check(Regex.IsMatch(source, @"LineWriter\.Correct\("),
                "the in-game correction goes through LineWriter.Correct", "TranslatorCore is not linked here: its source is read");
            check(Regex.IsMatch(source, @"LineWriter\.Retranslated\("),
                "a retranslation taken goes through LineWriter.Retranslated", "the line it replaces held fields");
            check(!Regex.IsMatch(source, @"existing\.Value = newValue;"),
                "no door edits a line's words in place and leaves its fields behind", "that is how sixteen places lost them");
        }

        private static string FindCore()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "UnityGameTranslator.Core");
                if (Directory.Exists(Path.Combine(candidate, "UI"))) return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
