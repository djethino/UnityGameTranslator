using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// Whether a text may be asked of the backend, and why not (Engine/AiRefusal): ONE decision for the queue's door, the door of a retranslation and
    /// every button that asks the AI. Every reason is read once on its own, then the order they are asked in.
    /// </summary>
    internal static class AiRefusalChecks
    {
        private sealed class Facts : IAdmissionFacts
        {
            public readonly HashSet<string> Templates = new HashSet<string>(), Targets = new HashSet<string>(), GivenUp = new HashSet<string>();
            public bool IsExpandedInPlace(string text) => Templates.Contains(text);
            public bool IsAlreadyTarget(string text) => Targets.Contains(text);
            public bool IsReadback(string key, bool ownUi) => false;
            public bool WasGivenUp(string text, bool ownUi) => GivenUp.Contains(text);
            public bool IsWithdrawnHead(string key) => false;
        }

        private static AiAskState Ready() => new AiAskState { TranslationEnabled = true, OnlineMode = true };

        public static void Run(Action<bool, string, string> check)
        {
            var facts = new Facts();
            facts.Templates.Add("A template"); facts.Targets.Add("Deja traduit"); facts.GivenUp.Add("Given up");
            AiRefusal Why(AiAskState s, string text, bool needsAnswer = false, bool explicitRequest = false)
                => AiAsk.Why(s, needsAnswer, text, false, explicitRequest, facts);

            check(Why(Ready(), "Take the sword") == AiRefusal.None, "a text nothing refuses may be asked", "None");
            var off = Ready(); off.TranslationEnabled = false;
            check(Why(off, "Take the sword") == AiRefusal.Off, "translation switched off is a refusal", "Off");
            var conflict = Ready(); conflict.LanguageConflict = true;
            check(Why(conflict, "Take the sword") == AiRefusal.LanguageConflict, "a file not in its lineage's language is a refusal", "LanguageConflict");
            var offline = Ready(); offline.BackendRequiresOnline = true; offline.OnlineMode = false;
            check(Why(offline, "Take the sword") == AiRefusal.Offline, "Google or DeepL with the online mode off is a refusal", "Offline");
            check(Why(Ready(), "") == AiRefusal.Empty && Why(Ready(), null) == AiRefusal.Empty, "no text is a refusal", "Empty");
            check(Why(Ready(), "\uFE8D\uFEDF") == AiRefusal.PresentationForms, "right-to-left text already shaped for display is a refusal", "PresentationForms");
            check(Why(Ready(), "1234") == AiRefusal.NumericOrSymbol, "nothing but digits is a refusal", "NumericOrSymbol");
            check(Why(Ready(), "A template") == AiRefusal.Template, "a template the game expands in place is a refusal", "Template");
            check(Why(Ready(), new string('a', 100000)) == AiRefusal.TooLong, "a text longer than any backend accepts is a refusal", "TooLong");
            check(Why(Ready(), "Deja traduit") == AiRefusal.AlreadyTarget, "a translation of ours read back is a refusal", "AlreadyTarget");
            check(Why(Ready(), "Given up") == AiRefusal.GivenUp, "what the session gave up is a refusal to the queue", "GivenUp");
            check(Why(Ready(), "Given up", explicitRequest: true) == AiRefusal.None, "what the session gave up is asked again when a person asks", "an explicit request");

            // capture-only: the queue takes the text (it is stored empty), a retranslation needs an answer and is refused
            var capture = Ready(); capture.TranslationEnabled = false; capture.CaptureKeysOnly = true;
            check(Why(capture, "Take the sword") == AiRefusal.None && Why(capture, "Take the sword", needsAnswer: true) == AiRefusal.Off,
                "capture-only mode: the queue's door lets a text through, a retranslation is refused", "needsAnswer");

            // the order they have always been asked in
            var all = new AiAskState { LanguageConflict = true, BackendRequiresOnline = true };
            check(Why(all, "") == AiRefusal.Off, "switched off is said before the language", "Off first");
            all.TranslationEnabled = true;
            check(Why(all, "") == AiRefusal.LanguageConflict, "the language is said before offline", "LanguageConflict second");
            all.LanguageConflict = false;
            check(Why(all, "") == AiRefusal.Offline, "offline is said before the text is looked at", "Offline third");
            all.OnlineMode = true;
            check(Why(all, "") == AiRefusal.Empty, "an empty text is said before the text's own refusals", "Empty fourth");
            check(AiAsk.IsStateRefusal(AiRefusal.Off) && AiAsk.IsStateRefusal(AiRefusal.LanguageConflict) && AiAsk.IsStateRefusal(AiRefusal.Offline)
                  && AiAsk.IsStateRefusal(AiRefusal.Empty) && !AiAsk.IsStateRefusal(AiRefusal.TooLong) && !AiAsk.IsStateRefusal(AiRefusal.None),
                "the refusals of the mod's state are the four asked before the text is counted by the door", "IsStateRefusal");

            // what a person is told: one sentence for each refusal she can act on, none for the others
            var said = Enum.GetValues(typeof(AiRefusal)).Cast<AiRefusal>().Where(r => AiAsk.Say(r, "conflict") != null).ToList();
            check(said.Count == 8 && AiAsk.Say(AiRefusal.None, null) == null && AiAsk.Say(AiRefusal.GivenUp, null) == null && AiAsk.Say(AiRefusal.Empty, null) == null
                  && AiAsk.Say(AiRefusal.LanguageConflict, "The file is in French") == "The file is in French",
                "eight refusals have a sentence for the screen, the language one being the file's own; none, given up and empty say nothing", string.Join(", ", said));
            // every sentence said about asking the AI is the socle's, word for word (spec/wording.json `ai.*`)
            string wordingPath = FormatTwoIndexChecks.Find(System.IO.Path.Combine("common", "spec", "wording.json"));
            if (wordingPath != null)
            {
                var entries = (Newtonsoft.Json.Linq.JObject)Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(wordingPath))["entries"];
                string Text(string key) => (string)entries[key]["text"];
                var pairs = new[]
                {
                    ("ai.refusal_off", AiAsk.Say(AiRefusal.Off, null)), ("ai.refusal_offline", AiAsk.Say(AiRefusal.Offline, null)),
                    ("ai.refusal_presentation_forms", AiAsk.Say(AiRefusal.PresentationForms, null)), ("ai.refusal_numeric_or_symbol", AiAsk.Say(AiRefusal.NumericOrSymbol, null)),
                    ("ai.refusal_template", AiAsk.Say(AiRefusal.Template, null)), ("ai.refusal_too_long", AiAsk.Say(AiRefusal.TooLong, null)),
                    ("ai.refusal_already_target", AiAsk.Say(AiRefusal.AlreadyTarget, null)), ("ai.ask_hover", AiAsk.AskedForAnother), ("ai.ask_hover_term", AiAsk.AskedForTerm),
                    ("ai.asking", AiAsk.Asking), ("ai.same_answer", AiAsk.SameAgain), ("ai.nothing_usable", AiAsk.NothingCame), ("ai.door_refused", AiAsk.CouldNotAsk),
                };
                var wrong = pairs.Where(pair => Text(pair.Item1) != pair.Item2).Select(pair => pair.Item1).ToList();
                check(wrong.Count == 0, $"the {pairs.Length} sentences said about asking the AI are the socle's, word for word" + (wrong.Count == 0 ? "" : "; differ: " + string.Join(", ", wrong)), "spec/wording.json ai.*");
            }

            // the doors read the decision and no longer hold its conditions
            string coreFile = FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "TranslatorCore.cs"));
            if (coreFile == null) return;
            string source = System.IO.File.ReadAllText(coreFile).Replace("\r\n", "\n");
            int queue = source.IndexOf("public static bool QueueForTranslation(", StringComparison.Ordinal);
            int queueEnd = queue < 0 ? -1 : source.IndexOf("_queue.Submit(text", queue, StringComparison.Ordinal);
            string door = queue < 0 || queueEnd < 0 ? "" : source.Substring(queue, queueEnd - queue);
            check(door.Contains("WhyNotAsk(") && !door.Contains("ActiveBackendRequiresOnline") && !door.Contains("TextAdmission.ForQueue(") && !door.Contains("Config.IsTranslationEnabled"),
                "the queue's door asks the one decision and holds none of its conditions", "QueueForTranslation");
            // a button that asks the AI is greyed BEFORE the click, with the reason said when it is hovered: the row of the Inspector and the Failures tab
            foreach (var panel in new[] { "InspectorPanel.cs", "TranslationParametersPanel.cs" })
            {
                string panelFile = FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "UI", "Panels", panel));
                string text = panelFile == null ? "" : System.IO.File.ReadAllText(panelFile);
                check(text.Contains("TranslatorCore.WhyNotAsk(") && text.Contains("AiAsk.Say(why, TranslatorCore.LanguageConflict)"),
                    $"{panel}: its retranslation button is greyed with the reason before the click", "WhyNotAsk + AiAsk.Say");
            }
            int retranslate = source.IndexOf("public static bool RemoveTranslationForRetranslate(", StringComparison.Ordinal);
            string retranslateDoor = retranslate < 0 ? "" : source.Substring(retranslate, 1800);
            check(retranslateDoor.Contains("WhyNotAsk(") && !retranslateDoor.Contains("Config.IsTranslationEnabled"),
                "the door of a retranslation asks the same decision", "RemoveTranslationForRetranslate");
        }
    }
}
