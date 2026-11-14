using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// What a sentence that cites a term SHOWS, and when that is worked out.
    ///
    /// 🔴 The file says « Pas assez de [!g*0] ! » and a link to « Star Coin »; the player reads the
    /// sentence with the term written as the link asks. That text is derived (<see cref="TranslationEntry.ShownText"/>),
    /// worked out when a file loads and when a line changes — never at a lookup, and never written
    /// back into a file, a request or a hash.
    /// </summary>
    internal static class LinkDisplayChecks
    {
        // The case of the first letter: the socle's, as the mod hands it to the index.
        private static string Upper(string s) => Casing.UpperFirst(s);
        private static string Lower(string s) => Casing.LowerFirst(s);

        public static void Run(Action<bool, string, string> check)
        {
            WhatASentenceShows(check);
            WhenATermChanges(check);
            WhenATermIsGone(check);
            WhenNothingIsLinked(check);
            WhatIsNeverWritten(check);
            TheOnlyWriter(check);
            WhatTheConsumersRead(check);
            TheDoorsSayWhatMoved(check);
            TheShowcaseIsShown(check);
            WhatTheTermZoneSays(check);
            WhatItCosts(check);
        }

        // The web site's showcase file (59 sentences that cite a term, written the way the editors write them): what each rung of the display
        // shows for a sentence that cites — read as the player's text is — and that no marker ever reaches the screen.
        private static void TheShowcaseIsShown(Action<bool, string, string> check)
        {
            string path = FormatTwoIndexChecks.Find(System.IO.Path.Combine("website", "tests", "Fixtures", "format-two", "showcase.json"));
            if (path == null)
            {
                check(true, "the web site's showcase fixture is not beside this repository: only the invented files were read", "the main folder holds it, never this repository");
                return;
            }
            var store = TranslationFileEntries.ReadAll(Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(path))).Entries;
            var index = new LinkIndex(s => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1), s => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s.Substring(1));
            index.Rebuild(store);
            var display = new DisplayMatch(store);
            int citing = 0, shown = 0, markers = 0, exact = 0, caseVariant = 0, composed = 0;
            string firstWrong = null;
            foreach (var kv in store)
            {
                if (kv.Value.Fields?.Links == null || kv.Value.Fields.Links.Count == 0) continue;
                citing++;
                if (kv.Value.ShownText != null) shown++;
                if (kv.Value.ShownOrValue.Contains("[!g*")) markers++;
                var look = TextGate.Lookup(kv.Key, false, store, false, null, null, display);
                if (look.Outcome == GateOutcome.Hit && look.Value == kv.Value.ShownOrValue) exact++; else firstWrong = firstWrong ?? kv.Key + " -> " + look.Value;
                // the game writes the sentence in capitals: the display recognises the line and shows what the line shows
                string upper = kv.Key.ToUpperInvariant();
                if (upper != kv.Key && !store.ContainsKey(upper))
                {
                    var other = TextGate.Lookup(upper, false, store, false, null, null, display);
                    if (other.Outcome == GateOutcome.Hit && other.Value != null && other.Value.IndexOf("[!g*", StringComparison.Ordinal) < 0) caseVariant++;
                }
            }
            check(citing >= 50 && shown == citing && markers == 0,
                $"every sentence of the showcase that cites a term shows its words and never a marker ({citing} sentences)", "LinkIndex read them when the file loaded");
            check(exact == citing, $"the exact rung gives each of them what the line shows ({exact} of {citing})" + (firstWrong == null ? "" : "; first: " + firstWrong), "the player reads the shown text, the file holds the marker");
            // two of them in one text, one under the other: each is a line of the file, shown as it is
            var two = TextGate.Lookup("Take the Key.\nKeys are rare.", false, store, false, null, null, display);
            check(two.Outcome == GateOutcome.Hit && two.Value == store["Take the Key."].ShownOrValue + "\n" + store["Keys are rare."].ShownOrValue,
                "two sentences that cite, one under the other, show the two shown texts", "the composition reads ShownOrValue of each line");
            check(caseVariant > 0, $"the same sentences written in capitals are still recognised and shown without a marker ({caseVariant} of them)", "the case rung answers with what the line shows");
        }

        // What the term zone and the question say, held to the files the site and the socle hold: the words (spec/wording.json) and the count
        // of « Used in (N) » (the socle's rule, the same one the site reads), on the showcase and on a file with a template.
        private static void WhatTheTermZoneSays(Action<bool, string, string> check)
        {
            string wordingPath = FormatTwoIndexChecks.Find(System.IO.Path.Combine("common", "spec", "wording.json"));
            if (wordingPath == null) check(true, "the socle's wording file is not beside this repository: the invented wording was not compared", "common/spec/wording.json");
            else
            {
                var entries = (Newtonsoft.Json.Linq.JObject)Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(wordingPath))["entries"];
                string Text(string key) => (string)entries[key]["text"];
                string question = Text("edit.question").Replace("{words}", "mots").Replace("{term}", "terme");
                check(EditorQuestions.Words(new EditQuestion { Text = "mots", Entry = "terme" }) == question,
                    "the question is written EXACTLY as the socle's wording says it (curly quotes)", question);
                check(EditorQuestions.AllTexts == Text("edit.all_texts") && EditorQuestions.OnlyThisText == Text("edit.only_this_text"),
                    "the two answers are the socle's words", Text("edit.all_texts") + " / " + Text("edit.only_this_text"));
                check(EditorEdit.LinkedWord == Text("edit.line_linked") && EditorEdit.FoundWord == Text("edit.line_found") && EditorEdit.SeveralWord == Text("edit.line_several")
                      && EditorEdit.NotFoundWord == Text("edit.line_not_found") && EditorEdit.RefusedWord == Text("edit.line_refused"),
                    "the five states of a place are the socle's words", string.Join(" / ", new[] { "edit.line_linked", "edit.line_found", "edit.line_several", "edit.line_not_found", "edit.line_refused" }.Select(Text)));
                // the two buttons that act on a place or on a selection are never offered without it: Link to term only on a place pressed, New term never
                string panel = System.IO.File.ReadAllText(FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "UI", "Panels", "InspectorPanel.cs")));
                var newTerm = System.Text.RegularExpressions.Regex.Matches(panel, @"NewTermBtn\.Visible\s*=\s*([^;]+);");
                var linkTo = System.Text.RegularExpressions.Regex.Matches(panel, @"\bLinkBtn\.Visible\s*=\s*([^;]+);");
                bool never = newTerm.Count >= 1 && newTerm.Cast<System.Text.RegularExpressions.Match>().All(m => m.Groups[1].Value.Trim() == "false");
                bool onlyOnAPlace = linkTo.Count >= 1 && linkTo.Cast<System.Text.RegularExpressions.Match>().All(m => m.Groups[1].Value.Trim() == "false" || m.Groups[1].Value.Trim() == "row.SelectedPlace >= 0");
                check(never && onlyOnAPlace, "New term is never shown and Link to term only when a place proposed is pressed", "a button that cannot succeed is not offered; they come with the selection of the field");
            }

            string showcasePath = FormatTwoIndexChecks.Find(System.IO.Path.Combine("website", "tests", "Fixtures", "format-two", "showcase.json"));
            if (showcasePath != null)
            {
                var store = TranslationFileEntries.ReadAll(Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(showcasePath))).Entries;
                int terms = 0, wrong = 0; string first = null;
                foreach (var kv in store)
                {
                    if (kv.Value.Fields == null || !kv.Value.Fields.Term) continue;
                    terms++;
                    // the site's own reading: the lines that link the term (showcase-fixture.test.js)
                    int linking = store.Values.Count(l => l.Fields?.Links != null && l.Fields.Links.Any(x => x.To == kv.Key));
                    int said = EditorEdit.UsedIn(kv.Key, store, new KeyValuePair<string, IReadOnlyList<string>>[0]);
                    if (said != linking) { wrong++; first = first ?? $"{kv.Key}: {said} against {linking}"; }
                }
                check(terms >= 4 && wrong == 0, $"« Used in (N) » of every term of the showcase is the number of lines that link it ({terms} terms)" + (first == null ? "" : "; first: " + first), "the same number the site shows for the same term");
            }

            // a template that takes the term from a list is a use too — the site counts it, so the mod does (the socle's rule, not ours)
            var lines = new Dictionary<string, TranslationEntry>
            {
                ["Sword"] = Line("Epee", "V", Forms("f1", "epees")),
                ["Axe"] = Line("Hache", "V", Forms("f1", "haches")),
                ["You found a [!L*kinds]."] = Line("Vous avez trouve [!L*kinds].", "A"),
                ["The Sword hums."] = Line("Le [!g*0] bourdonne.", "A", Links(Link("Sword", null, was: "Epee"))),
            };
            var lists = new List<KeyValuePair<string, IReadOnlyList<string>>> { new KeyValuePair<string, IReadOnlyList<string>>("kinds", new[] { "Sword", "Axe" }) };
            check(EditorEdit.UsedIn("Sword", lines, lists) == 2 && EditorEdit.UsedIn("Axe", lines, lists) == 1 && EditorEdit.UsedIn("Nowhere", lines, lists) == 0,
                "a term is used by the sentences that link it AND the templates that take it from a list", "Sword: one sentence and one template; Axe: the template");

            // what opening a term costs on a file of 118 000 lines (the socle measured 7.7 ms a call at 20 000)
            var report = new System.Text.StringBuilder();
            long worstKb = 0;
            foreach (int size in new[] { 20000, 118000 })
            {
                var big = new Dictionary<string, TranslationEntry>(size);
                for (int i = 0; i < size - 2400; i++) big["word " + i] = Line("mot " + i, "A");
                for (int i = 0; i < 2000; i++) big["Sentence " + i + " of [!g*0]"] = Line("Phrase " + i + " de [!g*0]", "A", Links(Link("Sword", null, was: "Epee")));
                for (int i = 0; i < 400; i++) big["Take [!L*kinds] " + i] = Line("Prendre [!L*kinds] " + i, "A");
                big["Sword"] = Line("Epee", "V", Forms("f1", "epees"));
                GC.Collect();
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                int used = EditorEdit.UsedIn("Sword", big, lists);
                double ms = watch.Elapsed.TotalMilliseconds;
                long kb = (GC.GetAllocatedBytesForCurrentThread() - a0) / 1024;
                worstKb = Math.Max(worstKb, kb);
                report.Append($"[{big.Count} lines] {ms:F0} ms {kb / 1024} MB, used in {used}; ");
            }
            check(true, "MEASURED opening a term, « Used in »: " + report, "the click that opens the zone");
            check(worstKb < 200 * 1024, $"opening a term of a file of 118 000 lines allocates under 200 MB (worst {worstKb / 1024} MB)", "bytes, the same on every machine");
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

        private static LineLink Link(string to, string form = null, string by = "A", string was = null, string @case = null, string own = null)
            => new LineLink { To = to, Form = form, By = by, Was = was, Case = @case, Own = own };

        private static Dictionary<string, TranslationEntry> Coins()
        {
            return new Dictionary<string, TranslationEntry>
            {
                ["Star Coin"] = Line("Pièce d'étoile", "V", Forms("f1", "pièces d'étoile", "f2", "de la pièce d'étoile")),
                ["Not enough Star Coins!"] = Line("Pas assez de [!g*0] !", "A", Links(Link("Star Coin", "f1", was: "pièces d'étoile"))),
                ["You found a Star Coin."] = Line("Vous avez trouvé une [!g*0].", "A", Links(Link("Star Coin", "0", was: "pièce d'étoile", @case: LinkReading.LowerFirst))),
                ["Play"] = Line("Jouer", "A"),
            };
        }

        private static void WhatASentenceShows(Action<bool, string, string> check)
        {
            var store = Coins();
            var said = new List<string>();
            var index = new LinkIndex(Upper, Lower, said.Add);
            index.Rebuild(store);

            check(store["Not enough Star Coins!"].ShownText == "Pas assez de pièces d'étoile !"
                  && store["Not enough Star Coins!"].Value.Contains("[!g*0]"),
                "a sentence shows its term in the form the link names; the file keeps the marker",
                "ShownText is what the player reads, Value what travels");
            check(store["You found a Star Coin."].ShownText == "Vous avez trouvé une pièce d'étoile.",
                "the term's own writing is read for form 0, its first letter lowered as the link asks",
                "the case is the sentence's own: « Pièce » at the head of a line, « pièce » inside one");
            check(store["Play"].ShownText == null && store["Play"].ShownOrValue == "Jouer" && store["Star Coin"].ShownText == null,
                "a line that cites nothing shows its own words, and holds no second text",
                "nothing is allocated for an ordinary line");
            check(index.CitingSentences == 2 && index.SentencesLinkingTo("Star Coin").Count == 2 && said.Count == 0,
                "the index knows who cites a term", "a changed term touches these sentences and no other");

            var noCase = new LinkIndex(null, null, said.Add);
            var plain = Coins();
            noCase.Rebuild(plain);
            check(plain["You found a Star Coin."].ShownText == "Vous avez trouvé une Pièce d'étoile." && said.Count == 1,
                "with no case function a case is not applied, the term is shown as written, and it is said once",
                "said, not hidden — and once per sentence, never a count of the first ten");
            noCase.Rebuild(plain);
            check(said.Count == 1, "reading the same file again says nothing more", "one diagnostic per distinct event");

            var own = Coins();
            own["Not enough Star Coins!"] = Line("Pas assez de [!g*0] !", "A",
                Links(Link("Star Coin", "f1", by: "H", was: "pièces d'étoile", own: "ces pièces")));
            new LinkIndex(Upper, Lower).Rebuild(own);
            check(own["Not enough Star Coins!"].ShownText == "Pas assez de ces pièces !",
                "« Only this text »: the sentence's own writing passes before every form",
                "it never follows the term");
        }

        private static void WhenATermChanges(Action<bool, string, string> check)
        {
            var store = Coins();
            store["Other sentence"] = Line("Rien à voir.", "A");
            var index = new LinkIndex(Upper, Lower);
            index.Rebuild(store);

            // The value of the term changes (the editor, a merge, a download put another line there).
            store["Star Coin"] = Line("Pièce stellaire", "H", store["Star Coin"].Fields);
            var moved = index.LineChanged(store, "Star Coin");
            check(moved.Count == 1 && moved[0] == "You found a Star Coin."
                  && store["You found a Star Coin."].ShownText == "Vous avez trouvé une pièce stellaire.",
                "a term whose own writing changes changes the sentences that read it, at once, with no model",
                "the sentence that reads form f1 does not move: only what the change touches is told");
            check(store["Not enough Star Coins!"].ShownText == "Pas assez de pièces d'étoile !",
                "a sentence that reads a named form keeps it while only the term's own words move", "the form is a writing of its own");

            // A written form changes: the sentence reading it follows.
            store["Star Coin"] = Line("Pièce stellaire", "H", Forms("f1", "pièces stellaires"));
            moved = index.LineChanged(store, "Star Coin");
            check(store["Not enough Star Coins!"].ShownText == "Pas assez de pièces stellaires !" && moved.Contains("Not enough Star Coins!"),
                "a form of the term changes: the sentence reading it follows", "the player sees it without waiting for anything");
            check(!moved.Contains("Other sentence") && !moved.Contains("Play"),
                "and a sentence that cites nothing is not touched", "no pass over the file");

            // The sentence itself changes: its own reading is made again, and its citations are followed.
            store["Not enough Star Coins!"] = Line("Plus de [!g*0] !", "H", Links(Link("Star Coin", "f1", was: "x")));
            moved = index.LineChanged(store, "Not enough Star Coins!");
            check(moved.SequenceEqual(new[] { "Not enough Star Coins!" }) && store["Not enough Star Coins!"].ShownText == "Plus de pièces stellaires !",
                "a sentence edited is read again on its own", "its words changed, not its term");

            store["Not enough Star Coins!"] = Line("Plus rien !", "H");
            moved = index.LineChanged(store, "Not enough Star Coins!");
            check(store["Not enough Star Coins!"].ShownText == null && index.SentencesLinkingTo("Star Coin").SequenceEqual(new[] { "You found a Star Coin." }),
                "a sentence that stops citing leaves the index", "or a term's change would go on touching a line that no longer cites it");

            // A line that was never a link is changed: nothing to tell.
            store["Play"] = Line("Lancer", "H");
            check(index.LineChanged(store, "Play").Count == 0, "an ordinary line changed tells nobody anything",
                "the screen is refreshed for what moved, not for every edit");
        }

        private static void WhenATermIsGone(Action<bool, string, string> check)
        {
            var store = Coins();
            var said = new List<string>();
            var index = new LinkIndex(Upper, Lower, said.Add);
            index.Rebuild(store);

            store.Remove("Star Coin");
            var moved = index.LineChanged(store, "Star Coin");
            check(store["Not enough Star Coins!"].ShownText == "Pas assez de pièces d'étoile !"
                  && store["You found a Star Coin."].ShownText == "Vous avez trouvé une pièce d'étoile."
                  && moved.Count == 0,
                "a term that is gone: the sentence shows the last writing it read, as it was — nothing moves on screen",
                "what the player saw a moment ago is what he sees; never a hole, never the marker");
            check(said.Count == 2 && said.All(s => s.Contains("gone")),
                "and it is said, once per sentence and term", "the person who edits must know the term no longer follows");

            // The link kept no writing: the term's key, the game's own word — never the marker.
            store["Bare"] = Line("Voir [!g*0]", "A", Links(Link("Nowhere")));
            index.LineChanged(store, "Bare");
            check(store["Bare"].ShownText == "Voir Nowhere", "no writing kept either: the term's key is shown, never the marker", "LinkReading's last answer");

            // A marker with no link.
            store["Broken"] = Line("A [!g*3] b", "A", Links(Link("Star Coin")));
            index.LineChanged(store, "Broken");
            check(store["Broken"].ShownText == "A  b" && !store["Broken"].ShownText.Contains("[!g*"),
                "a marker with no link is shown as nothing, never as the marker", "a file the writer rules refuse still must not put brackets on screen");

            // The shown text never holds a marker, whatever the link.
            bool none = store.Values.All(l => l.ShownText == null || !l.ShownText.Contains("[!g*"));
            check(none, "no shown text holds a marker, ever", "that is what 'never the marker' means");
        }

        private static void WhenNothingIsLinked(Action<bool, string, string> check)
        {
            // A game's own text that holds the marker's spelling, in a file of the format 1: shown as it is.
            var game = new Dictionary<string, TranslationEntry>
            {
                ["Note [!g*0]"] = Line("Note [!g*0] (jeu)", "A"),
                ["Tagged"] = Line("Marque [!g*1]", "H", new LineFields(true, null, null, null, null, null, null)),
            };
            new LinkIndex(Upper, Lower).Rebuild(game);
            var look = TextGate.Lookup("Note [!g*0]", false, game, false, null, null);
            check(game["Note [!g*0]"].ShownText == null && game["Tagged"].ShownText == null
                  && game["Note [!g*0]"].ShownOrValue == "Note [!g*0] (jeu)" && look.Value == "Note [!g*0] (jeu)",
                "a line with no link whose text holds the marker's spelling is shown as it is, to the byte",
                "a marker alone makes no file of the format 2: the resolver never touches it (a line holding a term mark but no link neither)");

            var store = new Dictionary<string, TranslationEntry>();
            for (int i = 0; i < 1000; i++) store["Line " + i] = Line("Ligne " + i, "A");
            var index = new LinkIndex(Upper, Lower);
            index.Rebuild(store);
            check(index.CitingSentences == 0 && store.Values.All(l => l.Fields == null && l.ShownText == null),
                "a file of the format 1 has an empty index and no shown text", "nothing is held for it");
            check(index.LineChanged(store, "Line 3").Count == 0 && index.LineChanged(store, "Nowhere").Count == 0,
                "a change in such a file tells nobody anything", "the cost is one lookup in an empty table");
        }

        private static void WhatIsNeverWritten(Action<bool, string, string> check)
        {
            // A file with links, loaded, read, saved: the same bytes, and the shown text is nowhere.
            string text = Format2FileChecks.Text(Format2FileChecks.Format2File());
            var loaded = TranslationFileEntries.ReadAll(JObject.Parse(text)).Entries;
            string before = LineHashing.ContentHash(loaded, null, "u");

            var index = new LinkIndex(Upper, Lower);
            index.Rebuild(loaded);
            var sentence = loaded["Not enough Star Coins!"];
            check(sentence.ShownText != null && sentence.ShownText != sentence.Value && !sentence.ShownText.Contains("[!g*"),
                "the file's sentence is resolved", "the fixture holds a link with an own writing");

            check(LineHashing.ContentHash(loaded, null, "u") == before,
                "resolving changes no hash", "the hash is of what the file holds");

            check(Format2FileChecks.LoadThenSave(text) == text,
                "a file with links, loaded and saved, comes out as it went in", "the saving path never reads ShownText");

            var output = new JObject();
            TranslationFileEntries.WriteInto(output, loaded);
            string written = output.ToString();
            check(!written.Contains("hown") && !written.Contains(sentence.ShownText),
                "the shown text is in no document written from the lines", "neither the file nor the upload");

            check(sentence.Clone().ShownText == null && sentence.Clone().Fields != null,
                "a copy of a line does not carry the shown text", "a snapshot or an ancestor must never hold what is derived");

            var ancestor = new LineSet();
            foreach (var kvp in loaded) ancestor[kvp.Key] = kvp.Value.Clone(false);
            check(ancestor.Values.All(l => l.ShownText == null), "an ancestor holds none", "it is compared with what the file holds");
        }

        /// <summary>
        /// The doors of TranslatorCore cannot be linked (they read the game's state), so what they must do is read
        /// from their source: every way a line of the game changes says so to LinkIndex, and the index of OUR output is
        /// fed with what is shown, never with the words of the file.
        /// </summary>
        private static void TheDoorsSayWhatMoved(Action<bool, string, string> check)
        {
            string core = FindCoreFolder();
            if (core == null) return;
            string source = File.ReadAllText(Path.Combine(core, "TranslatorCore.cs")).Replace("\r\n", "\n");

            check(Regex.Matches(source, @"Links\.Rebuild\(TranslationCache\)").Count >= 2,
                "a file loaded and a cache replaced (merge, download) are read again as a whole",
                "the two ways the whole set of lines changes");
            check(Regex.Matches(source, @"LineChangedForLinks\(").Count >= 5,
                "an editor save, a retranslation taken out and put back, and a line that arrives each tell the index",
                "a term whose writing changes must change the sentences that read it, whichever door changed it");
            var fedWithWords = Regex.Matches(source, @"IndexTranslatedValue\([^;\n]*\.Value(\.Value)?,\s*ownUi: false\)");
            check(fedWithWords.Count == 0,
                "the index of OUR output is fed with what is shown, never with the file's words",
                "otherwise a shown sentence read back by the game would be taken for fresh game text");
            string fonts = File.ReadAllText(Path.Combine(core, "FontManager.cs"));
            check(!Regex.IsMatch(fonts, @"entry\.Value\??\.Value\b"),
                "the glyphs a font must cover are those of the shown texts", "a term's writing is on screen and in no other line of the file");
        }

        private static void WhatTheConsumersRead(Action<bool, string, string> check)
        {
            var store = Coins();
            new LinkIndex(Upper, Lower).Rebuild(store);
            string key = "Not enough Star Coins!";
            string shown = store[key].ShownText;

            // The ladder answers with what the player reads, never with the marker.
            var found = TextGate.Lookup(key, false, store, false, null, null);
            check(found.Outcome == GateOutcome.Hit && found.Value == shown,
                "the lookup answers a sentence with what it shows",
                "an answer with the marker in it would put brackets on the screen");

            // Our own output coming back is recognised: it is the shown text that is on screen.
            var readback = new ReadbackIndex();
            foreach (var kvp in store) readback.Index(kvp.Key, kvp.Value.ShownOrValue, false, false);
            check(readback.IsAlreadyTarget(shown, shown, false),
                "what a sentence shows is recognised as OUR output when the game reads it back",
                "indexed by its words, it would look like fresh game text: sent to the model, filed under a French key, published");
            var wrong = new ReadbackIndex();
            foreach (var kvp in store) wrong.Index(kvp.Key, kvp.Value.Value, false, false);
            check(!wrong.IsAlreadyTarget(shown, shown, false),
                "(and indexed by its words it is NOT — the check can fail)", "the defect this guards against");

            // Patterns: a sentence with a number slot and a link answers with the term written.
            var withSlot = new Dictionary<string, TranslationEntry>
            {
                ["Star Coin"] = Line("Pièce d'étoile", "V", Forms("f1", "pièces d'étoile")),
                ["Coins: [!v*0]"] = Line("[!v*0] [!g*0]", "A", Links(Link("Star Coin", "f1", was: "x"))),
            };
            new LinkIndex(Upper, Lower).Rebuild(withSlot);
            var patterns = new PatternIndex();
            patterns.Rebuild(withSlot);
            check(patterns.Match("Coins: 12") == "12 pièces d'étoile",
                "a pattern answers with the term written", "the pattern index reads what is shown");

            // The reload's safety net: a text still on screen from the file just replaced is recognised.
            var outgoing = new Dictionary<string, TranslationEntry>(store);
            var snapshot = new StaleSnapshot();
            snapshot.Take(outgoing, false);
            var now = new Dictionary<string, TranslationEntry>
            {
                [key] = Line("Plus de [!g*0] !", "H", Links(Link("Star Coin", "f1", was: "x"))),
                ["Star Coin"] = store["Star Coin"],
            };
            new LinkIndex(Upper, Lower).Rebuild(now);
            var stale = snapshot.Resolve(shown, shown, now, false);
            check(stale.Kind == StaleKind.Refreshed && stale.NewText == "Plus de pièces d'étoile !",
                "a text still on screen from the file just replaced is refreshed from what the new file shows",
                "the old text on screen is the SHOWN one; the snapshot of the marker would never match it");
        }

        private static void TheOnlyWriter(Action<bool, string, string> check)
        {
            string core = FindCoreFolder();
            check(core != null, "the Core's source is found", "this check reads it");
            if (core == null) return;

            var writes = new Regex(@"\.ShownText\s*=(?!=)", RegexOptions.Compiled);
            var others = new List<string>();
            foreach (var path in Directory.GetFiles(core, "*.cs", SearchOption.AllDirectories))
            {
                if (path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
                string name = Path.GetFileName(path);
                if (name == "LinkIndex.cs") continue;
                int n = 0;
                foreach (string line in File.ReadLines(path))
                {
                    n++;
                    string code = line.TrimStart();
                    if (code.StartsWith("//") || code.StartsWith("///") || code.StartsWith("*")) continue;
                    if (writes.IsMatch(line)) others.Add(name + ":" + n);
                }
            }
            check(others.Count == 0, "LinkIndex is the only writer of a line's shown text" + (others.Count == 0 ? "" : ": " + string.Join(", ", others)),
                "a second writer is a second answer to what the player reads");
        }

        private static void WhatItCosts(Action<bool, string, string> check)
        {
            // A file of the size of the heaviest game seen (118 000 lines), built here: no real text.
            // 70 % of its lines cite (the study's range is 52 to 91 %), one to three terms each.
            const int lines = 118000, terms = 6000;
            var store = new Dictionary<string, TranslationEntry>(lines);
            for (int t = 0; t < terms; t++)
                store["Term " + t] = Line("Terme " + t, "V", Forms("f1", "termes " + t, "f2", "du terme " + t));
            var random = new Random(7);
            for (int i = terms; i < lines; i++)
            {
                string key = "Sentence " + i;
                if (random.Next(100) < 70)
                {
                    int cited = 1 + random.Next(3);
                    var links = new List<LineLink>();
                    string value = "Début";
                    for (int c = 0; c < cited; c++)
                    {
                        links.Add(Link("Term " + random.Next(terms), random.Next(2) == 0 ? "f1" : "f2", was: "x", @case: random.Next(3) == 0 ? LinkReading.LowerFirst : null));
                        value += " [!g*" + c + "] et";
                    }
                    store[key] = Line(value + " fin " + i, "A", Links(links.ToArray()));
                }
                else store[key] = Line("Phrase simple " + i, "A");
            }

            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long memoryBefore = GC.GetTotalMemory(true);
            var watch = Stopwatch.StartNew();
            var index = new LinkIndex(Upper, Lower);
            index.Rebuild(store);
            watch.Stop();
            long memoryAfter = GC.GetTotalMemory(true);
            double loadMs = watch.Elapsed.TotalMilliseconds;

            // One term changed: the sentences that cite it, and no more.
            var hot = store.Where(kvp => kvp.Value.Fields?.Links != null).Select(kvp => kvp.Value.Fields.Links[0].To).GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key;
            store[hot] = Line("Terme changé", "H", Forms("f1", "termes changés", "f2", "du terme changé"));
            watch.Restart();
            var moved = index.LineChanged(store, hot);
            watch.Stop();
            double editMs = watch.Elapsed.TotalMilliseconds;

            // The same file with no link at all (a file of the format 1).
            var plain = new Dictionary<string, TranslationEntry>(lines);
            for (int i = 0; i < lines; i++) plain["Line " + i] = Line("Ligne " + i, "A");
            var plainIndex = new LinkIndex(Upper, Lower);
            watch.Restart();
            plainIndex.Rebuild(plain);
            double plainMs = watch.Elapsed.TotalMilliseconds;

            // For scale: what a load ALREADY does to the same lines — the file read into lines, and each line put in the
            // index of our own output. The shown texts are one more pass of the same size, not a new kind of cost.
            var file = new JObject();
            TranslationFileEntries.WriteInto(file, store);
            string fileText = file.ToString(Newtonsoft.Json.Formatting.None);
            watch.Restart();
            var reread = TranslationFileEntries.ReadAll(JObject.Parse(fileText));
            double readMs = watch.Elapsed.TotalMilliseconds;
            var readback = new ReadbackIndex();
            watch.Restart();
            foreach (var kvp in reread.Entries) readback.Index(kvp.Key, kvp.Value.ShownOrValue, false, false);
            double indexMs = watch.Elapsed.TotalMilliseconds;

            int linked = store.Values.Count(l => l.ShownText != null);
            check(linked > 50000 && moved.Count > 0,
                $"MEASURED on {lines} synthetic lines ({linked} citing): load {loadMs:F0} ms, +{(memoryAfter - memoryBefore) / 1048576.0:F1} MB held; one term edited: {moved.Count} sentences re-read in {editMs:F2} ms (the same file in format 1: {plainMs:F1} ms); for scale, the same lines parsed from JSON {readMs:F0} ms, indexed for read-back {indexMs:F0} ms",
                "the cost of the shown texts and of the index, once per file load and once per edited term");
        }

        private static string FindCoreFolder()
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
