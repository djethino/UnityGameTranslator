namespace UnityGameTranslator.Core
{
    /// <summary>Why a text cannot be asked of the translation backend right now; <see cref="None"/> when it can.</summary>
    public enum AiRefusal
    {
        None,
        /// <summary>Translation is switched off (the AI is off, or the backend is « none »).</summary>
        Off,
        /// <summary>The file is not in the language its lineage was published in: nothing new may be made.</summary>
        LanguageConflict,
        /// <summary>Google and DeepL need the mod's online mode, and it is off.</summary>
        Offline,
        /// <summary>No text.</summary>
        Empty,
        /// <summary>Right-to-left text already shaped for display (<see cref="Admission.PresentationForms"/>).</summary>
        PresentationForms,
        /// <summary>Nothing but digits, symbols and placeholders.</summary>
        NumericOrSymbol,
        /// <summary>A template the game expands in place.</summary>
        Template,
        /// <summary>Longer than any backend accepts.</summary>
        TooLong,
        /// <summary>Already a translation of ours, read back from the screen.</summary>
        AlreadyTarget,
        /// <summary>Given up this session (never a refusal of an explicit request: a person asking again is what reopens it).</summary>
        GivenUp,
    }

    /// <summary>What the mod's state says, handed in so the decision runs without a game.</summary>
    public struct AiAskState
    {
        /// <summary><c>Config.IsTranslationEnabled</c>.</summary>
        public bool TranslationEnabled;
        /// <summary>Capture-only mode: the queue takes a text and stores it empty, with no call.</summary>
        public bool CaptureKeysOnly;
        /// <summary><c>TranslatorCore.LanguageConflict != null</c>.</summary>
        public bool LanguageConflict;
        /// <summary><c>Config.ActiveBackendRequiresOnline</c>.</summary>
        public bool BackendRequiresOnline;
        /// <summary><c>Config.online_mode</c>.</summary>
        public bool OnlineMode;
    }

    /// <summary>
    /// ONE decision of whether a text may be asked of the backend, and why not — read by the queue's door (<c>QueueForTranslation</c>), by the
    /// door of a retranslation, and by every screen that has a button asking the AI, so that a button that cannot succeed says so BEFORE the
    /// click. It decides, it never logs and counts nothing: what is said once per text, and the tally of what the door met, stay with the door.
    ///
    /// The refusals that depend on the TEXT alone are <see cref="TextAdmission"/>'s (one rule for every engine and the replay); the ones that
    /// depend on the mod's state are asked first, in the order the door always asked them (switched off, then the language, then offline).
    /// The server being silent is NOT a refusal here: the line goes in the queue, which is held until an event lifts it (BackendHold), and a button is not greyed for it.
    /// Pure by contract (linked by Core.Checks).
    /// </summary>
    public static class AiAsk
    {
        /// <param name="needsAnswer">The caller wants an ANSWER (a retranslation): switched off is a refusal even in capture-only mode, where the queue would store the text empty.</param>
        /// <param name="explicitRequest">A person asked for this very text: what the session gave up is asked again.</param>
        public static AiRefusal Why(AiAskState state, bool needsAnswer, string text, bool ownUi, bool explicitRequest, IAdmissionFacts facts)
        {
            if (!state.TranslationEnabled && (needsAnswer || !state.CaptureKeysOnly)) return AiRefusal.Off;
            if (state.LanguageConflict) return AiRefusal.LanguageConflict;
            if (state.BackendRequiresOnline && !state.OnlineMode) return AiRefusal.Offline;
            if (string.IsNullOrEmpty(text)) return AiRefusal.Empty;

            switch (TextAdmission.ForQueue(text, ownUi, facts))
            {
                case Admission.Admitted: return AiRefusal.None;
                case Admission.PresentationForms: return AiRefusal.PresentationForms;
                case Admission.NumericOrSymbol: return AiRefusal.NumericOrSymbol;
                case Admission.Template: return AiRefusal.Template;
                case Admission.TooLong: return AiRefusal.TooLong;
                case Admission.AlreadyTarget: return AiRefusal.AlreadyTarget;
                case Admission.GivenUp: return explicitRequest ? AiRefusal.None : AiRefusal.GivenUp;
                default: return AiRefusal.None;
            }
        }

        // The sentences the screens say about asking the AI: the socle's (spec/wording.json `ai.*`), held to it by a check.

        /// <summary>What hovering a button that asks the AI says when it CAN be pressed, on a row that is saved (<c>ai.ask_hover</c>).</summary>
        public const string AskedForAnother = "Ask the AI for another translation. Nothing is written until you save.";

        /// <summary>The same, in the term zone, where the act is Apply (<c>ai.ask_hover_term</c>).</summary>
        public const string AskedForTerm = "Ask the AI for another translation. Nothing is written until you apply.";

        /// <summary>Said while an answer is on its way (<c>ai.asking</c>).</summary>
        public const string Asking = "Asking the AI for another translation...";

        /// <summary>Said when the backend kept answering what the line already holds (<c>ai.same_answer</c>, the site's words).</summary>
        public const string SameAgain = "The AI gave the same translation again. Nothing to change.";

        /// <summary>Said when nothing usable came back (<c>ai.nothing_usable</c>, the site's words).</summary>
        public const string NothingCame = "The AI returned nothing. The line is untouched.";

        /// <summary>Said when the door refused the request itself, the reason being in the log (<c>ai.door_refused</c>).</summary>
        public const string CouldNotAsk = "Could not ask the AI. Check the translation backend in Mod Options.";

        /// <summary>The refusals that depend on the mod's state, before the text is looked at (the door counts what it met only after these).</summary>
        public static bool IsStateRefusal(AiRefusal why)
            => why == AiRefusal.Off || why == AiRefusal.LanguageConflict || why == AiRefusal.Offline || why == AiRefusal.Empty;

        /// <summary>
        /// What a screen says when its button is greyed for this refusal — one short sentence of the interface's English. A refusal that is
        /// not one a person can act on (given up, empty) says nothing of its own.
        /// </summary>
        /// <param name="languageConflict">The sentence the file's language check wrote (<c>TranslatorCore.LanguageConflict</c>).</param>
        public static string Say(AiRefusal why, string languageConflict)
        {
            switch (why)
            {
                case AiRefusal.Off: return "Translations are off. Turn them on in Mod Options.";
                case AiRefusal.LanguageConflict: return languageConflict ?? "This file is not in the language of its translation";
                case AiRefusal.Offline: return "This translation backend needs Online Mode. Turn it on in Mod Options.";
                case AiRefusal.PresentationForms: return "This text is already shaped for display.";
                case AiRefusal.NumericOrSymbol: return "Nothing to translate. This text has only numbers and symbols.";
                case AiRefusal.Template: return "The game builds this text itself.";
                case AiRefusal.TooLong: return "This text is too long to translate.";
                case AiRefusal.AlreadyTarget: return "This text is already in the target language.";
                default: return null;
            }
        }
    }
}
