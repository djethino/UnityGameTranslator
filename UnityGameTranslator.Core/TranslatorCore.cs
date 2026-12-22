using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityGameTranslator.Common;
using UnityGameTranslator.Net.Http;
// The pure text rules moved to Engine/TextNormalization.cs on 2026-09-08 — placeholders,
// markup, line endings, and the two questions about letters. Imported unqualified so the
// cut stayed a MOVE: not one call site here changed, which is what makes it reviewable.
using static UnityGameTranslator.Core.TextNormalization;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Interface for mod loader abstraction (logging, paths, etc.)
    /// </summary>
    public interface IModLoaderAdapter
    {
        void LogInfo(string message);
        void LogWarning(string message);
        void LogError(string message);
        string GetPluginFolder();

        /// <summary>
        /// Mod loader type identifier for GitHub release asset selection.
        /// Values: "BepInEx5", "BepInEx6-Mono", "BepInEx6-IL2CPP", "MelonLoader-Mono", "MelonLoader-IL2CPP"
        /// </summary>
        string ModLoaderType { get; }

        /// <summary>
        /// Whether this mod loader is running on IL2CPP (vs Mono).
        /// Used to determine which UniverseLib variant to use and which scanning method to apply.
        /// </summary>
        bool IsIL2CPP { get; }

        /// <summary>
        /// A thread the mod started is about to run its own loop. Do whatever this runtime needs
        /// before it touches anything.
        ///
        /// 🔴 **On IL2CPP this is not housekeeping, it is the difference between running and a
        /// native abort.** The Boehm collector IL2CPP uses knows only the threads the engine made;
        /// collecting while one of ours holds a reference kills the process with "fatal error in
        /// GC: Collecting from unknown thread" — no exception to catch, no line in the log, and it
        /// happens whenever the collector happens to run.
        ///
        /// 🔴 **Here rather than in the Core, because only the adapter KNOWS.** The Core is
        /// compiled once for both runtimes and cannot reference Il2CppInterop at all, so it did
        /// this by walking every loaded assembly for a type name and reflecting two methods out of
        /// it — a guess that compiles on a runtime where it means nothing, and fails silently on
        /// the one where it matters if either name ever moves. Each IL2CPP adapter already
        /// references that assembly and calls the two functions directly, checked by its compiler.
        ///
        /// ⚠ Mono adapters do nothing here, and that is the whole answer for them: .NET threads
        /// are what their collector already tracks.
        /// </summary>
        void OnWorkerThreadStarted();

        /// <summary>
        /// What carries the mod's HTTP requests on this runtime (see
        /// <see cref="UnityGameTranslator.Net.Http.IHttpTransport"/>).
        ///
        /// 🔴 **Never a library of the game's** (issue #31): Mono adapters give
        /// <see cref="UnityGameTranslator.Net.Http.WebRequestTransport"/>, the mod's own client over the
        /// runtime's public HttpWebRequest; IL2CPP adapters give the loader's .NET HttpClient — the
        /// game's managed libraries are not what that runtime runs on.
        /// </summary>
        UnityGameTranslator.Net.Http.IHttpTransport HttpTransport { get; }
    }

    /// <summary>
    /// Main translation engine - shared across all mod loaders
    /// </summary>
    public class TranslatorCore
    {
        public static TranslatorCore Instance { get; private set; }
        public static IModLoaderAdapter Adapter { get; private set; }
        public static volatile bool ShuttingDown;

        /// <summary>
        /// Whoever hosts the engine on this machine — the interface, attached at its start, or
        /// nothing at all (the engine translates a game with no window). Every reach from the
        /// engine to a screen goes through it, as <c>Host?.</c> (Engine/EngineHost.cs).
        /// </summary>
        public static IEngineHost Host { get; private set; }

        /// <summary>
        /// The host is ready to be drawn on. Held HERE, not on the host: the patches can fire on
        /// the first scene before any host exists, and must still be able to wait for one.
        /// </summary>
        public static event Action HostReady;

        public static bool HostIsReady => Host != null && Host.IsReady;

        public static void AttachHost(IEngineHost host)
        {
            Host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// <summary>Said by the host once it is built. Raised at most once per attachment.</summary>
        public static void NotifyHostReady()
        {
            if (Host == null) throw new InvalidOperationException("No host is attached.");
            try { HostReady?.Invoke(); } catch (Exception e) { Adapter?.LogError($"[Host] A ready handler threw: {e.GetType().Name}: {e.Message}"); }
        }
        public static ModConfig Config { get; private set; } = new ModConfig();
        public static Dictionary<string, TranslationEntry> TranslationCache { get; private set; } = new Dictionary<string, TranslationEntry>();

        /// <summary>
        /// The mod's OWN interface, in its own file. Never the game's text, never uploaded, never
        /// downloaded — see <see cref="Common.ModUi"/> for what that separation buys.
        ///
        /// 🔴 **The two dictionaries never meet.** Which one a text belongs to is decided from the
        /// COMPONENT at the moment it is queued (see <see cref="QueuedText"/>), carried on the
        /// queued item, and turned into a tag by the worker; <see cref="AddToCache"/> then files it
        /// by that tag. So "is this ours" is asked once, where it can be answered, and never
        /// guessed from a string.
        /// </summary>
        public static Dictionary<string, TranslationEntry> ModUiCache { get; private set; } = new Dictionary<string, TranslationEntry>();

        /// <summary>The game's lines with number slots, as patterns (Engine/PatternIndex).</summary>
        internal static readonly PatternIndex Patterns = new PatternIndex();
        public static string CachePath { get; private set; }

        /// <summary>Beside <see cref="CachePath"/>, in the same folder, for the same game.</summary>
        public static string ModUiCachePath { get; private set; }

        public static string ConfigPath { get; private set; }
        public static string ModFolder { get; private set; }
        public static bool DebugMode { get; private set; } = false;
        public static string FileUuid { get => Store.Uuid; private set => Store.Uuid = value; }

        /// <summary>
        /// Per-font settings for translation and fallback.
        /// Stored in translations.json as _fonts for sharing.
        /// Key = font name (case-insensitive), Value = settings (enabled, fallback)
        /// </summary>
        public static Dictionary<string, FontSettings> FontSettingsMap { get; set; } = new Dictionary<string, FontSettings>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// What was DETECTED at launch (steam_appid.txt, Application.productName). Never the game
        /// the player confirmed — see <see cref="ConfirmedGame"/>.
        /// </summary>
        public static GameInfo CurrentGame { get; internal set; }

        /// <summary>
        /// The game the player confirmed for this installation (`config.json`, `game_choice`), or
        /// null when none was yet. What a publication sends (`game_pick`) and Community searches
        /// with; compared with the game the site files the translation under (common GameChoices).
        /// </summary>
        public static GameChoice ConfirmedGame => Config?.ConfirmedGame();

        /// <summary>
        /// Keeps the game the player confirmed — on the acts that confirm one: Change, Switch game,
        /// a publication (the game picked), taking a translation from the site when nothing was
        /// confirmed yet. Never on a move made on the site.
        /// </summary>
        public static void ConfirmGame(GameChoice choice)
        {
            if (choice == null) return;
            Config.game_choice = GameChoiceEntry.Of(choice);
            SaveConfig();
        }

        /// <summary>
        /// The site named the game the installed translation is filed under: when nothing was
        /// confirmed here yet, that game is taken as it stands — the translation was taken from the
        /// site, or published from here, before the choice existed. A game already confirmed is
        /// never replaced: a difference is asked about under the game's name (GameChoices.Adopt).
        /// </summary>
        public static void AdoptLineageGame(LineageGame game)
        {
            if (ConfirmedGame == null && GameChoices.Adopt(null, game) is GameChoice taken)
                ConfirmGame(taken);
            // The SAME game, with the names the site now gives it: written, as they are only shown
            // (GameChoices.WithNamesOf) — a different game is still only ever said, never taken.
            else if (GameChoices.WithNamesOf(ConfirmedGame, game) is GameChoice renamed)
                ConfirmGame(renamed);
        }

        /// <summary>
        /// What this machine read in the game's own files, as an upload states it (`game_read`) —
        /// the detection, never the game confirmed. Null when nothing was detected.
        /// </summary>
        public static GameReadFacts ReadFacts()
        {
            var game = CurrentGame;
            if (game == null) return null;

            return new GameReadFacts
            {
                ProductName = game.product_name,
                CompanyName = game.company_name,
                SteamId = game.steam_id,
                SteamIdFrom = game.detection_method,
                Engine = "Unity",
            };
        }

        /// <summary>
        /// Server state for current translation (populated via check-uuid, not persisted)
        /// </summary>
        public static ServerTranslationState ServerState { get; set; }

        /// <summary>
        /// Context for pending fork operation. Set before CreateFork() with source translation info.
        /// Used by UploadPanel to skip UploadSetupPanel since languages/game are already known.
        /// Cleared after successful upload.
        /// </summary>
        public static ForkContext PendingFork { get; set; }

        public static int LocalChangesCount => Store.LocalChanges;

        /// <summary>
        /// Translated lines this session has actually put on screen.
        /// </summary>
        private static int _translationsShownThisSession = 0;

        /// <summary>
        /// Enough of the translation seen for an opinion to be worth anything.
        ///
        /// A rating given seconds after installing measures nothing — Nexus Mods reached the
        /// same conclusion and only allows an endorsement fifteen minutes after the download.
        /// Lines shown beat elapsed time here: one can sit in a pause menu for a quarter of an
        /// hour without reading a single translated word.
        /// </summary>
        private const int TranslationsShownBeforeRating = 50;

        /// <summary>
        /// Has this player seen enough of the translation to judge it? Read by the settings
        /// panel to decide whether to offer the vote at all.
        /// </summary>
        public static bool HasUsedTranslationEnoughToRate
            => _translationsShownThisSession >= TranslationsShownBeforeRating;

        /// <summary>
        /// One translated line reached the screen. Called from the scanner's apply path, which
        /// runs on the main thread — Interlocked all the same, because IL2CPP has surprised us
        /// on which thread a Unity callback ends up.
        /// </summary>
        public static void NoteTranslationShown()
        {
            System.Threading.Interlocked.Increment(ref _translationsShownThisSession);
        }

        /// <summary>
        /// True when metadata (fonts, images, exclusions) has been modified locally since last upload.
        /// Included in sync direction calculation so metadata changes trigger an upload prompt.
        /// </summary>
        public static bool MetadataDirty { get; private set; } = false;
        public static Dictionary<string, TranslationEntry> AncestorCache => Store.Ancestor;

        /// <summary>
        /// The SETTINGS as they stood at the last sync, or null when unknown
        /// (ancestor written before settings travelled with it, or an ancestor
        /// built from a source whose settings we never saw).
        ///
        /// null is not a degraded value, it is an honest one: with no common
        /// baseline the mod cannot tell who changed a section, so it asks
        /// instead of guessing. See analyse/metadata-visibility-and-sync.md.
        /// </summary>
        public static TranslationSettings AncestorSettings { get; private set; }

        private static TranslationStore _store;

        /// <summary>
        /// The file's own facts — identity, sync stamps, ancestors — and the moments they move at
        /// (Engine/TranslationStore.cs, held by TranslationStoreChecks on real files). One per
        /// translation path, made fresh at every load so nothing of the previous file survives.
        /// The statics around it are its façade: same names, same callers.
        /// </summary>
        public static TranslationStore Store => _store ?? (_store = new TranslationStore(CachePath, LogDebug));

        /// <summary>The settings a stored sections object describes, or null when it describes none (no baseline).</summary>
        private static TranslationSettings SettingsFromSections(JObject sections)
        {
            if (sections == null) return null;
            var settings = TranslationSettings.FromFile(sections);
            return settings.HasAny() ? settings : null;
        }

        /// <summary>The sections a TranslationSettings writes, as the store stores them; null stays null (unknown).</summary>
        private static JObject SectionsOf(TranslationSettings settings)
        {
            if (settings == null) return null;
            var sections = new JObject();
            settings.WriteInto(sections);
            return sections;
        }

        /// <summary>
        /// Hash of the translation at last sync (download or upload).
        /// Used to detect if server has changed since our last sync.
        /// Stored in translations.json as _source.hash
        /// </summary>
        public static string LastSyncedHash
        {
            get => Store.SourceHash;
            set
            {
                Store.SourceHash = value;
                // A sync landed: what was counted against the published copy is no longer a
                // difference (ServerTranslationState.ForgetComparison).
                ServerState?.ForgetComparison();
            }
        }

        /// <summary>
        /// Hash of the MAIN as it stood the last time this branch merged from it.
        /// Stored in translations.json as _source.main_hash.
        ///
        /// Without it a branch cannot tell "the Main moved" from "I differ from the
        /// Main", which is true permanently and would notify forever. Distinct from
        /// LastSyncedHash on purpose: that one tracks this translation's own line on
        /// the site, this one tracks the upstream it derives from. Never mix them —
        /// see analyse/main-to-branch-sync.md §2.
        /// </summary>
        public static string LastMergedMainHash { get => Store.MainHash; set => Store.MainHash = value; }

        /// <summary>
        /// Site id of the translation this file came from, kept in
        /// translations.json as _source.site_id.
        ///
        /// Exists for the ONE case that had no way of hearing about an update:
        /// someone with no account. Searching and downloading need no account,
        /// but every update path went through the authenticated sync state, so
        /// they installed a translation and were never told it had moved again.
        /// With the id, the public check endpoint answers them.
        ///
        /// Public identifier of a public translation: nothing to protect here,
        /// and the endpoint already refuses branches to anyone but their Main.
        /// </summary>
        public static int? SourceSiteId { get => Store.SiteId; set => Store.SiteId = value; }

        /// <summary>
        /// Where this file came from when it was forked, and how much of it was already written
        /// at that moment. Set once by CreateFork(), never touched again.
        ///
        /// Kept APART from SourceSiteId on purpose. That one drives synchronisation, and a fork
        /// must forget it — otherwise the mod keeps offering to merge from a lineage it has just
        /// left. But detaching the sync is not the same as erasing where the work came from, and
        /// one variable used to carry both: forking wiped the provenance as a side effect, so a
        /// fork arrived on the site as a brand-new translation and whoever wrote the first three
        /// thousand lines lost every trace of it.
        ///
        /// The line count is measured here rather than asked of the server later: the original
        /// keeps growing, so the question only has an answer at the instant of the fork.
        /// </summary>
        public static int? ForkedFromSiteId => Store.ForkedFromSiteId;
        public static string ForkedFromHash => Store.ForkedFromHash;
        public static int? ForkedFromResolvedLines => Store.ForkedFromResolvedLines;

        /// <summary>
        /// The forked file as it stood at the fork — lines, tags and the settings that travel
        /// with them — fingerprinted, so that "have I made anything of my own yet" has an answer.
        ///
        /// 🔴 **ForkedFromHash cannot answer it.** That is the server's hash of the source, and
        /// ContentHash hashes the uuid alongside the lines — a fork gets a new uuid, so the two
        /// differ from the first instant whatever the content. Comparing them would report work
        /// nobody did.
        ///
        /// ⚠ So the fingerprint deliberately hashes the lines with the uuid held CONSTANT. It is
        /// not a file_hash and must never be sent as one: it answers one question, here.
        /// </summary>
        public static string ForkedFromContentHash => Store.ForkedFromContentHash;

        /// <summary>
        /// A fork that is still, line for line, the copy it was made from.
        ///
        /// 🔴 **Publishing that is publishing somebody else's file under one's own name.** A fork
        /// is free to publish whenever it likes — no account gate, no waiting — but not before it
        /// holds something of its own, and the site would otherwise carry two identical entries
        /// competing for the same readers.
        ///
        /// ⚠ False when the fingerprint is absent: a file forked before this existed, or one that
        /// never was a fork. Unknown is not "identical", and refusing on a question nobody answered
        /// would take publishing away from people who have every right to it.
        /// </summary>
        public static bool ForkIsStillTheCopy =>
            !string.IsNullOrEmpty(ForkedFromContentHash)
            && string.Equals(ComputeContentFingerprint(), ForkedFromContentHash, StringComparison.Ordinal);

        // ── Where this file came from, as a chip ─────────────────────────────────

        /// <summary>
        /// Which row the name below was learnt for, written as <c>&lt;site id&gt;@&lt;api base&gt;</c>.
        ///
        /// ⚠ Keyed rather than cleared, for the reason the public check's ETag is
        /// (TranslatorUIManager): a name learnt for row 12 on one server says nothing about row 12
        /// on another, and a file swapped under us must not inherit the previous one's credit. A
        /// key that no longer matches IS the reset, so no load path has to remember to do it.
        /// </summary>
        private static string _forkOriginKey;

        /// <summary>Whether the site answered about that row at all — as opposed to it being gone.</summary>
        private static bool _forkOriginFound;
        private static string _forkOriginAuthor;

        private static string ForkOriginKeyFor(int siteId) => siteId + "@" + (Config?.api_base_url ?? "");

        /// <summary>
        /// Remember whose work this file was forked from, as the site has just stated it.
        /// </summary>
        /// <param name="author">
        /// The account's name, or null when the site holds the row and names nobody — the account
        /// went. That is the same fact a published fork's card already states.
        /// </param>
        public static void NoteForkOrigin(int siteId, string author)
        {
            _forkOriginKey = ForkOriginKeyFor(siteId);
            _forkOriginFound = true;
            _forkOriginAuthor = author;
        }

        /// <summary>
        /// The site answered and holds no such row: the translation this was forked from is gone.
        ///
        /// 🔴 **Not the same as "the account was removed", and it must not say so.** A row can go
        /// while its account stays, so naming a cause here would invent a fact about somebody. The
        /// chip goes on saying only "Forked"; what this records is that asking again is pointless.
        /// </summary>
        public static void NoteForkOriginMissing(int siteId)
        {
            _forkOriginKey = ForkOriginKeyFor(siteId);
            _forkOriginFound = false;
            _forkOriginAuthor = null;
        }

        /// <summary>True once the site has been asked about this file's source, whatever it said.</summary>
        public static bool ForkOriginAsked =>
            ForkedFromSiteId.HasValue
            && _forkOriginKey == ForkOriginKeyFor(ForkedFromSiteId.Value);

        /// <summary>
        /// The origin chip for the translation this game holds, or null when it is not a fork.
        ///
        /// 🔴 **A fork that has never been published said NOTHING about itself.** The site records
        /// provenance in its own columns and shows it on every published row, and the mod's card
        /// read it from there — so the credit appeared at the exact moment it stopped being the
        /// only trace, and a fork living in a game folder credited nobody. The file has carried
        /// <c>_forked_from</c> all along; only its name was missing, and that is one public call.
        ///
        /// ⚠ **The server's answer about OUR row wins.** Once this fork is published, the site
        /// holds the origin as an inscription of its own — with the account read live, so a rename
        /// follows — and that is the authority. This local composition is what fills the gap
        /// before then, and offline.
        /// </summary>
        public static Origin? ForkOrigin
        {
            get
            {
                var published = ServerState?.Origin;
                if (published.HasValue) return published;

                if (!ForkedFromSiteId.HasValue) return null;

                // The count comes from the file either way: it was measured at the fork and the
                // original has gone on growing, so no server can answer it later.
                return ForkOriginAsked && _forkOriginFound
                    ? new Origin(_forkOriginAuthor, ForkedFromResolvedLines)
                    : Origin.NotAsked(ForkedFromResolvedLines);
            }
        }

        /// <summary>
        /// If true, UniverseLib won't override the game's EventSystem.
        /// Enable this if the game's UI animations or navigation don't work with the mod.
        /// Stored in translations.json as _settings.disable_eventsystem_override
        /// Requires game restart to take effect.
        /// </summary>
        public static bool DisableEventSystemOverride { get; set; } = false;

        /// <summary>
        /// While a mod panel is open, stop the game from reading input under it.
        /// </summary>
        /// <remarks>
        /// ⚠ In config.json, NOT in translations.json — these say how the person working wants the
        /// interface to behave around them, which is a preference and not a property of the game.
        /// translations.json is uploaded when a translation is shared: putting them there would
        /// publish somebody's habits with their work, and impose them on everyone who downloads it.
        ///
        /// The one that DOES belong in the translation is "let the game handle its own interface
        /// input": it answers a defect of a particular game, so it is worth carrying to whoever
        /// installs that translation next.
        /// </remarks>
        public static bool CaptureKeyboard
        {
            get { return Config == null || Config.capture_keyboard; }
            set { if (Config != null) Config.capture_keyboard = value; }
        }
        /// <inheritdoc cref="CaptureKeyboard"/>
        /// <summary>
        /// Take the keyboard only while our interface holds the keyboard focus.
        /// </summary>
        /// <remarks>
        /// Measured on the selection, not on a panel being open: "a panel is open" would mean
        /// capturing all the time, which is the parent option. And not on "a text field is active"
        /// either — that would send Tab and the arrow keys to the game and break our own keyboard
        /// navigation.
        /// </remarks>
        public static bool CaptureKeyboardFocusOnly
        {
            get { return Config == null || Config.capture_keyboard_focus_only; }
            set { if (Config != null) Config.capture_keyboard_focus_only = value; }
        }

        /// <summary>Stop the game's own menus and buttons from answering the pointer.</summary>
        public static bool CaptureGameMenus
        {
            get { return Config != null && Config.capture_game_menus; }
            set { if (Config != null) Config.capture_game_menus = value; }
        }

        /// <summary>Stop the game from reading clicks for itself — shooting, interacting.</summary>
        /// <remarks>
        /// Separate from <see cref="CaptureGameMenus"/> because they are separate paths: a menu is
        /// reached by a raycast, a gameplay click is a read. One switch for both meant that giving
        /// the game's menus back also gave it every click.
        /// </remarks>
        public static bool CaptureGameClicks
        {
            get { return Config != null && Config.capture_game_clicks; }
            set { if (Config != null) Config.capture_game_clicks = value; }
        }
        /// <inheritdoc cref="CaptureKeyboard"/>
        public static bool CaptureMouseAxes
        {
            get { return Config != null && Config.capture_mouse_axes; }
            set { if (Config != null) Config.capture_mouse_axes = value; }
        }
        /// <inheritdoc cref="CaptureKeyboard"/>
        public static bool PauseGame
        {
            get { return Config != null && Config.pause_game; }
            set { if (Config != null) Config.pause_game = value; }
        }

        /// <summary>
        /// What a settings screen may ask the runtime to take from the game — mirrors
        /// UniverseLib.Input.InputCapture.CaptureKind, so that a panel (which may name nothing of
        /// UniverseLib, see UI/Components/Handles.cs) can ask for one without naming it.
        /// </summary>
        public enum InputIntent { Keyboard, GameMenus, GameClicks, MouseAxes }

        private static UniverseLib.Input.InputCapture.CaptureKind ToCaptureKind(InputIntent intent)
        {
            switch (intent)
            {
                case InputIntent.GameMenus: return UniverseLib.Input.InputCapture.CaptureKind.GameMenus;
                case InputIntent.GameClicks: return UniverseLib.Input.InputCapture.CaptureKind.GameClicks;
                case InputIntent.MouseAxes: return UniverseLib.Input.InputCapture.CaptureKind.MouseAxes;
                default: return UniverseLib.Input.InputCapture.CaptureKind.Keyboard;
            }
        }

        /// <summary>Whether this game can be made to hand over one kind of input — each strategy
        /// probed itself at startup; this only asks, per intention.</summary>
        public static bool CanCaptureInput(InputIntent intent) => UniverseLib.Input.InputCapture.CanCapture(ToCaptureKind(intent));

        /// <summary>Why <see cref="CanCaptureInput"/> answered no, in words a settings screen can show.</summary>
        public static string WhyInputCaptureUnavailable(InputIntent intent) => UniverseLib.Input.InputCapture.WhyNot(ToCaptureKind(intent));

        /// <summary>
        /// Keep UniverseLib's own copy of the EventSystem-override flag in step with
        /// <see cref="DisableEventSystemOverride"/> — its EventSystem patches read it live, so this
        /// is what makes toggling the option in Options take effect at once instead of only at the
        /// next launch. Kept here (never called as UniverseLib.Config… from a panel) so a panel can
        /// hold handles only.
        /// </summary>
        public static void SyncEventSystemOverrideLive()
        {
            UniverseLib.Config.ConfigManager.Disable_EventSystem_Override = DisableEventSystemOverride;
        }

        /// <summary>Opacity of a mod window, focused and unfocused. Floored so it stays readable.</summary>
        public static float PanelOpacityFocused
        {
            get { return Config == null ? 1f : Clamp01Floor(Config.panel_opacity_focused); }
            set { if (Config != null) Config.panel_opacity_focused = Clamp01Floor(value); }
        }
        /// <inheritdoc cref="PanelOpacityFocused"/>
        public static float PanelOpacityUnfocused
        {
            get { return Config == null ? 0.75f : Clamp01Floor(Config.panel_opacity_unfocused); }
            set { if (Config != null) Config.panel_opacity_unfocused = Clamp01Floor(value); }
        }

        /// <summary>
        /// ⚠ Floor at 0.4: uGUI applies the alpha to the whole subtree, text included, so below
        /// that a window is not translucent — it is unreadable, and somebody would conclude the
        /// mod is broken rather than that they moved a slider too far.
        /// </summary>
        private static float Clamp01Floor(float value)
        {
            if (value < 0.4f) return 0.4f;
            if (value > 1f) return 1f;
            return value;
        }

        /// <summary>Detect typewriting effects (text appearing letter by letter). Stored in translations.json.</summary>
        public static bool TypewritingDetection { get; set; } = true;
        /// <summary>Detect procedural text building (tooltips, item descriptions). Stored in translations.json.</summary>
        public static bool ConcatDetection { get; set; } = true;
        /// <summary>
        /// A game that reads its text back is given the original, the screen keeping the translation
        /// (GameReads). Stored in translations.json.
        /// </summary>
        public static bool ReturnOriginalText { get; private set; }

        internal static void SetReturnOriginalText(bool on)
        {
            ReturnOriginalText = on;
            GameReads.Follow();
        }


        // What this provider+model turned out to need, negotiated from refusals rather than guessed
        // from a URL or a model name — see UnityGameTranslator.Common.Negotiation, shared with the
        // bench so it stops scoring models on a request shape their server would not take.
        private static readonly Negotiation _negotiation = new Negotiation();

        /// <summary>Forget what we learned when the provider or the model changes.</summary>
        private static void EnsureProviderQuirks() =>
            _negotiation.ForgetIfChanged($"{Config?.ai_url}|{Config?.ai_model}");

        // 🔴 What two pure files cannot answer on their own, handed to them once — and it cannot
        // be missed: reaching Config or a token forces this type's static initialisation, which is
        // this. Both would otherwise have to name UnityEngine or this class, and neither the
        // config.json contract nor the secret handling could be checked outside a game.
        static TranslatorCore()
        {
            ModConfig.SystemLanguage = LanguageHelper.GetSystemLanguageName;
            TokenProtection.Info = LogInfo;
            TokenProtection.Warning = LogWarning;
        }

        // Which languages this translation is in, and what happens when the file, the machine and
        // the server disagree. ⚠ The sequence lives in LanguageState, with its log sinks handed in,
        // so a restored backup or a late server answer can be replayed without a game.
        private static readonly LanguageState _languages = new LanguageState
        {
            Info = message => Adapter?.LogInfo(message),
            Warning = message => Adapter?.LogWarning(message),
        };

        /// <inheritdoc cref="LanguageState.FileSource"/>
        public static string FileSourceLanguage => _languages.FileSource;

        /// <inheritdoc cref="LanguageState.FileTarget"/>
        public static string FileTargetLanguage => _languages.FileTarget;

        /// <summary>
        /// The translation file on disk could not be read at the last load — the cache runs empty
        /// beside it. Asset packs add no image setting then (AssetPlanner.DamagedTranslation), as
        /// UGT Manager refuses to write into a file it cannot read.
        /// </summary>
        public static bool TranslationFileUnreadable { get; private set; }

        /// <summary>
        /// The translation file on disk is written in a format past what this mod reads
        /// (common/TranslationFormat) — made by a newer UGT Mod. It is neither loaded nor ever
        /// written: loaded, its placeholders would be read wrong, and the next save would write it
        /// back in this mod's format, damaged without a word. Said once, at the load.
        /// </summary>
        public static bool TranslationFileTooNew { get; private set; }

        /// <summary>
        /// The name the translation file was set aside under at the last load, because it was not a
        /// translation file any more (damaged JSON, a value of the wrong kind) — null when it was not.
        /// A new file was started beside it. Said in the corner notification until put away.
        /// </summary>
        public static string TranslationFileSetAside { get; private set; }

        /// <summary>
        /// Whether the translation file on disk must not be written over: written by a newer mod, or
        /// left unread for a reason that is not its content (a lock, a permission) — in both cases it
        /// may hold work this session does not have.
        /// </summary>
        internal static bool TranslationFileProtected => TranslationFileTooNew || TranslationFileUnreadable;

        /// <summary>
        /// The languages in force for this translation, resolved from the server, then the file,
        /// then the configuration. Null on either side when nobody has settled it yet.
        /// </summary>
        public static string EffectiveSourceLanguage =>
            _languages.EffectiveSource(ServerState?.SourceLanguage, Config?.source_language);

        /// <inheritdoc cref="EffectiveSourceLanguage"/>
        public static string EffectiveTargetLanguage =>
            _languages.EffectiveTarget(ServerState?.TargetLanguage, Config?.target_language);

        /// <inheritdoc cref="LanguageState.Conflict"/>
        public static string LanguageConflict => _languages.Conflict;

        /// <summary>
        /// Whether the translation's language is written right to left — the language catalogue's
        /// answer (Common.Languages.IsRightToLeft, from CLDR), never a guess from the letters a
        /// translation holds. False while no target is settled or for a name the catalogue does
        /// not hold. Asked for every text presented: the answer is kept per language name.
        /// </summary>
        public static bool TargetIsRightToLeft
        {
            get
            {
                string target = EffectiveTargetLanguage;
                if (!string.Equals(target, _rtlTargetOf, StringComparison.Ordinal))
                {
                    _rtlTarget = UnityGameTranslator.Common.Languages.IsRightToLeft(target) == true;
                    _rtlTargetOf = target;
                }
                return _rtlTarget;
            }
        }

        private static string _rtlTargetOf;
        private static bool _rtlTarget;

        /// <inheritdoc cref="TranslationLanguages.TargetLocked"/>
        public static bool TargetLanguageLocked =>
            TranslationLanguages.TargetLocked(LanguagesLockedByPublishing, TranslationCache.Count);

        /// <inheritdoc cref="TranslationLanguages.SourceLocked"/>
        public static bool SourceLanguageLocked =>
            TranslationLanguages.SourceLocked(LanguagesLockedByPublishing, TranslationCache.Count, EffectiveSourceLanguage);

        /// <inheritdoc cref="TranslationLanguages.SettlesSource"/>
        public static bool SettlesSourceLanguage(string chosen) =>
            TranslationLanguages.SettlesSource(LanguagesLockedByPublishing, TranslationCache.Count, EffectiveSourceLanguage, chosen);

        /// <summary>Which of the two reasons applies, so the panel can say the right one.</summary>
        public static bool LanguagesLockedByPublishing => ServerState != null && ServerState.Exists;

        /// <inheritdoc cref="LanguageState.AlignFromServer"/>
        public static void AlignLanguagesFromServer()
        {
            if (Config == null) return;

            var write = _languages.AlignFromServer(
                ServerState?.SourceLanguage, ServerState?.TargetLanguage,
                ServerState != null && ServerState.Exists,
                Config.source_language, Config.target_language);

            ApplyLanguageWriteBack(write);
        }

        /// <summary>
        /// Take what the decision settled into the configuration and the translation file.
        ///
        /// ⚠ One place, because forgetting either half is silent: an unsaved configuration reverts
        /// at the next launch, and an unflagged file keeps stating what it no longer holds.
        /// </summary>
        private static void ApplyLanguageWriteBack(LanguageWriteBack write)
        {
            if (write.ConfigChanged)
            {
                Config.source_language = write.Source;
                Config.target_language = write.Target;
                SaveConfig();
            }

            if (_languages.FileChanged)
            {
                cacheModified = true;
                _languages.FileWritten();
            }
        }

        /// <inheritdoc cref="LanguageState.SettleFromFile"/>
        private static void SettleLanguagesFromFile()
        {
            if (Config == null) return;

            bool everPublished = SourceSiteId.HasValue || !string.IsNullOrEmpty(LastSyncedHash);
            ApplyLanguageWriteBack(_languages.SettleFromFile(
                Config.source_language, Config.target_language,
                TranslationCache.Count, everPublished));
        }

        /// <summary>
        /// The translation has just been given its first line — settle what it IS, and write it
        /// down.
        ///
        /// 🔴 **Two halves, and only the first existed** (found on a real install, 2026-09-09). A
        /// configuration set to "auto" resolves here, which is
        /// <see cref="LanguageState.SettleTargetOnFirstLine"/>. But a configuration that already
        /// NAMES a language has nothing to resolve, so that call returns at once — and nothing else
        /// ever told the file. <see cref="LanguageState.SettleFromFile"/> is the rule that adopts
        /// the machine's setting into the file, and it refuses while the file has no line, which is
        /// exactly what a new translation is when it is created. It was asked once, at load, and
        /// never again.
        ///
        /// **What that produced**: a fresh translation whose configuration said English → French
        /// carried neither <c>_source_language</c> nor <c>_target_language</c> — for the whole of
        /// its life, since a file states its languages only if it already states them. It worked on
        /// the machine that made it, because the configuration answered in its place, and nowhere
        /// else: restored, downloaded, or opened after the setting moved, it says nothing about
        /// what it is. That is precisely what the identity work of 2026-09-08 exists to prevent.
        ///
        /// ⚠ The order is the fix: resolve first, state second. A configuration on "auto" becomes a
        /// value in the first call, and the second writes THAT value into the file rather than the
        /// mode. Both are idempotent, and the second carries its own guard — a lineage already
        /// published takes its languages from the server, never from this machine.
        /// </summary>
        private static void SettleTargetLanguageOnFirstLine()
        {
            if (Config == null) return;

            ApplyLanguageWriteBack(_languages.SettleTargetOnFirstLine(
                Config.source_language, Config.target_language, Config.GetTargetLanguage()));

            // The file has a line now, so the rule that was waiting for one applies.
            SettleLanguagesFromFile();
        }

        /// <inheritdoc cref="LanguageState.NoteConflict"/>
        private static void NoteLanguageConflict()
        {
            _languages.NoteConflict(ServerState?.SourceLanguage, ServerState?.TargetLanguage);
        }

        /// <summary>
        /// Returns true if a remote translation's UUID matches our local FileUuid.
        /// Used to highlight translations from the same lineage in the community list.
        /// </summary>
        public static bool IsUuidMatch(string remoteUuid)
        {
            return !string.IsNullOrEmpty(remoteUuid) &&
                   !string.IsNullOrEmpty(FileUuid) &&
                   remoteUuid == FileUuid;
        }

        private static float lastSaveTime = 0f;
        private static int translatedCount = 0;
        private static int aiTranslationCount = 0;
        private static int cacheHitCount = 0;
        private static readonly Dictionary<int, string> lastSeenText = ForgetByNumber.Tracked(new Dictionary<int, string>());
        // The texts waiting for a backend. ⚠ It carries its OWN lock — it used to share lockObj
        // with the caches, the order counter and the retranslation requests; no critical section
        // ever spanned both sides, so the split changes no ordering and lets the queue be replayed
        // on its own.
        private static readonly TranslationQueue _queue = new TranslationQueue();

        /// <summary>
        /// The lines the AI could not translate this session, with what it proposed and why each
        /// proposal was refused — to be settled one by one from Translation Tools (Failures).
        /// The queue's give-up list keeps them from being asked again; this keeps them in sight.
        /// </summary>
        public static readonly FailureLedger Failures = new FailureLedger();

        /// <summary>The ledger's file beside the translation (FailureStore); rebuilt at every load.</summary>
        private static FailureStore _failureStore;

        /// <summary>
        /// The failed lines beside the file, read back at every load — so a text that failed
        /// yesterday is skipped today at once, instead of costing its attempts again while the
        /// lines that would translate wait behind it. Reconciled first: a key the file now
        /// translates is settled and dropped. Then the queue's give-up list is rebuilt from what
        /// is left, and the ledger writes itself on every change from here on.
        /// </summary>
        private static void LoadFailures()
        {
            Failures.Changed -= SaveFailures;
            _failureStore = new FailureStore(CachePath);
            int read = 0;
            try
            {
                read = _failureStore.Load(Failures);
            }
            catch (Exception e)
            {
                // Not the translation: said, and gone on without — the lines will fail again and
                // be written afresh.
                Adapter?.LogWarning($"[Failures] Could not read {_failureStore.Path}: {e.Message}");
                Failures.Clear();
            }

            int settled = Failures.Settle(key => TranslationCache.TryGetValue(key, out var entry) && entry != null && !entry.IsEmpty);
            foreach (var line in Failures.All) _queue.NoteRefused(line.Key);
            if (read > 0)
                Adapter?.LogInfo($"[Failures] {Failures.Count} line(s) kept from earlier launches, skipped until settled" + (settled > 0 ? $" ({settled} settled since)" : ""));

            Failures.Changed += SaveFailures;
            if (settled > 0) SaveFailures();
        }

        /// <summary>The ledger to its file, on every change, from whichever thread changed it.</summary>
        private static void SaveFailures()
        {
            try { _failureStore?.Save(Failures); }
            catch (Exception e) { Adapter?.LogWarning($"[Failures] Could not write {_failureStore?.Path}: {e.Message}"); }
        }

        /// <summary>What was learnt about the game's elements, beside the translation (ElementStore); rebuilt at every load.</summary>
        private static ElementStore _elementStore;

        /// <summary>
        /// Where this game resumed a reveal from a text already sent, read back at every load
        /// (TextRouter.Heads) — so a finding paid for once is not paid again at the next launch.
        /// Local only; a finding that no longer holds corrects itself the next time it is shown.
        /// </summary>
        private static void LoadHeads()
        {
            Router.HeadsChanged -= SaveHeads;
            _elementStore = new ElementStore(CachePath);
            try
            {
                var heads = _elementStore.LoadHeads();
                Router.LoadHeads(heads);
                if (heads.Count > 0)
                    Adapter?.LogInfo($"[Heads] {heads.Count} component(s) known to resume a reveal part-way");
            }
            catch (Exception e)
            {
                // Not the translation: said, and gone on without — each finding costs one request
                // to make again.
                Adapter?.LogWarning($"[Heads] Could not read {_elementStore.Path}: {e.Message}");
                Router.LoadHeads(null);
            }
            Router.HeadsChanged += SaveHeads;
        }

        /// <summary>The findings to their file, on every change.</summary>
        private static void SaveHeads()
        {
            try { _elementStore?.SaveHeads(Router.HeadsSnapshot()); }
            catch (Exception e) { Adapter?.LogWarning($"[Heads] Could not write {_elementStore?.Path}: {e.Message}"); }
        }

        // ⚠ What lockObj still guards: the translation caches, the capture-order counter and the
        // retranslation requests. The queue is no longer among them.
        private static object lockObj = new object();
        private static bool cacheModified = false;
        // Next capture-order index "i" to assign (monotonic, per lineage).
        // Recomputed as max(i)+1 at every LoadCache — never persisted as metadata.
        // Assign ONLY via NextOrderIndex() (lock-protected).
        private static long nextTranslationIndex = 1;
        private static HttpClient httpClient;
        private static int skippedAlreadyTranslated = 0;
        private static bool _enableTranslationsLogOnce = true; // Log once when translations disabled

        /// <summary>
        /// "Is this text one of OUR translations coming back?" — four indexes (exact and
        /// decoration-insensitive, one pair per side) plus the presented strings, in
        /// Engine/ReadbackIndex.cs, where the sequences are replayed. The statics below are its
        /// façade: same names, same signatures as before the cut, so no caller moved.
        /// </summary>
        private static readonly ReadbackIndex _readback = new ReadbackIndex { Debug = m => LogDebug(m) };

        /// <inheritdoc cref="ReadbackIndex.RegisterPresented"/>
        internal static void RegisterPresentedText(string presented, string logical)
            => _readback.RegisterPresented(presented, logical);

        /// <inheritdoc cref="ReadbackIndex.PresentedLogical"/>
        internal static string TryGetPresentedLogical(string displayed)
            => _readback.PresentedLogical(displayed);

        /// <inheritdoc cref="ReadbackIndex.SourceOf"/>
        internal static string SourceOfTranslation(string text)
            => _readback.SourceOf(text, Config != null && Config.normalize_numbers);

        /// <inheritdoc cref="ReadbackIndex.Index"/>
        /// <summary>
        /// What the sentences that cite a term show (Engine/LinkIndex). Worked out when a file loads and
        /// when a line changes — <see cref="LineChangedForLinks"/> — never at a lookup.
        /// </summary>
        internal static readonly LinkIndex Links = new LinkIndex(
            Common.Casing.UpperFirst, Common.Casing.LowerFirst, line => Adapter?.LogInfo(line));

        /// <summary>The file as the line writers (Engine/LineWriter) need it: its lines, its lists, its format.</summary>
        private static LineWorld WriterWorld() => new LineWorld
        {
            Lines = TranslationCache,
            HasList = Store.HasList,
            HoldsGameLists = Store.HoldsGameLists,
        };

        /// <summary>
        /// The display reads the file's game lists (closed slots, the forms an entry gives, the templates with no fixed text) when the file HOLDS them —
        /// a file of the format 2. A file of the format 1 holds none: nothing is asked of the display beyond its ordinary indexes, which is what it did
        /// before the mod read the format 2 (the replays of traces on such files are the proof). Said where a file is loaded or its lines replaced
        /// as a whole, under the cache's lock.
        /// </summary>
        /// <param name="rebuild">The lines of a store the display already knew were replaced as a whole (a merge, a download): its indexes are made again. A file just loaded has them made by the display's first ask.</param>
        private static void UseTheListsOfTheFile(bool rebuild)
        {
            var lists = Store.ListsSection;
            // a file just loaded: its indexes are made once, with its lists when it has them (none: read exactly as before)
            if (!rebuild) { DisplayMatch.For(TranslationCache, lists); return; }
            var display = DisplayMatch.For(TranslationCache);
            // a file that had lists and no longer does forgets them (and the indexes are made again with that); one that never had any is read as before
            if (lists != null || display.FormatTwo != null) display.UseFormatTwo(lists);
            else display.Rebuild();
        }

        // The terms of the file, indexed ONCE for finding them in the words of a retranslation (Common.TermIndex: immutable).
        // Built when first asked, forgotten when a line that is or was a term changes, or the whole file does — by event.
        private static TermIndex _termIndex;
        private static readonly HashSet<string> _termKeys = new HashSet<string>(StringComparer.Ordinal);

        private static void RememberTerms()
        {
            lock (lockObj)
            {
                _termKeys.Clear();
                foreach (var kv in TranslationCache)
                    if (kv.Value?.Fields != null && kv.Value.Fields.Term) _termKeys.Add(kv.Key);
                _termIndex = null;
            }
        }

        private static TermIndex Terms()
        {
            lock (lockObj)
            {
                if (_termIndex != null) return _termIndex;
                var lines = new List<KeyValuePair<string, TranslationLine>>();
                foreach (var kv in TranslationCache)
                    if (kv.Value?.Fields != null && kv.Value.Fields.Term) lines.Add(new KeyValuePair<string, TranslationLine>(kv.Key, kv.Value.ToLine()));
                return _termIndex = TermIndex.Build(lines);
            }
        }

        /// <summary>
        /// A line of the game's translation was added, edited, replaced or removed: the sentences that read it
        /// are read again, and what they now show goes into the index of our own output and to the screen by
        /// the event a translation that changes already uses (<see cref="PendingVisualRefresh"/>).
        /// Under the cache's lock, like every write to the cache. Free for a file with no link.
        /// </summary>
        internal static void LineChangedForLinks(string key)
        {
            List<string> moved;
            lock (lockObj)
            {
                moved = Links.LineChanged(TranslationCache, key);
                // A term gained, lost or changed: the index of terms is made again when next asked.
                bool isTerm = TranslationCache.TryGetValue(key, out var changed) && changed.Fields != null && changed.Fields.Term;
                if (isTerm != _termKeys.Contains(key) || isTerm)
                {
                    if (isTerm) _termKeys.Add(key); else _termKeys.Remove(key);
                    _termIndex = null;
                }
                // The ways the game shows this line other than the file writes it (Engine/DisplayMatch): its key is new to them.
                DisplayMatch.For(TranslationCache).Added(key);
            }
            if (moved.Count == 0) return;
            foreach (string movedKey in moved)
                if (TranslationCache.TryGetValue(movedKey, out var line))
                    IndexTranslatedValue(movedKey, line.ShownOrValue, ownUi: false);
            BuildPatternEntries();
            PendingVisualRefresh = true;
        }

        private static void IndexTranslatedValue(string key, string value, bool ownUi)
            => _readback.Index(key, value, ownUi, Config != null && Config.normalize_numbers);

        /// <summary>
        /// "This text is ALREADY in the target language — do not translate it." The single question
        /// every gate must ask, and the single place that answers it: the exact reverse cache, then
        /// the decoration-insensitive index.
        /// Deliberately NOT merged into HasCachedTranslation, which answers the opposite question —
        /// "does a translation exist for this SOURCE text?" — for the mod's own labels and the
        /// scanner refresh. A read-back match there would be a false yes on an untranslated label.
        /// Conflating the two is what let each new path re-implement its own variant and forget a
        /// case; every gate calls this now, so a path added later asks the right thing by default.
        /// </summary>
        /// <param name="normalizedTrimmed">Already-normalized+trimmed form when the caller has it,
        /// to avoid normalizing twice on the set_text path.</param>
        /// <param name="ownUi">
        /// Which side is asking. 🔴 **The two never answer for each other**: a mod-interface
        /// translation that marked a GAME text as already translated would take that line out of
        /// what gets published, invisibly — see <see cref="ReadbackIndex"/>. Defaults to the
        /// game, which is what every gate on a game component wants.
        /// </param>
        public static bool IsAlreadyTargetText(string text, string normalizedTrimmed = null, bool ownUi = false)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string probe = normalizedTrimmed ?? NormalizeForCacheLookup(text).TrimEnd();
            return _readback.IsAlreadyTarget(text, probe, ownUi);
        }

        /// <inheritdoc cref="ReadbackIndex.IsReadback"/>
        public static bool IsReadbackOfOwnTranslation(string text, bool ownUi = false)
            => _readback.IsReadback(text, ownUi);

        // Texts whose translation failed placeholder validation after all retries.

        // Callback for updating components when translation completes
        public static Action<string, string, List<object>> OnTranslationComplete;

        // Queue status for UI overlay
        private static bool isTranslating = false;
        private static string currentlyTranslating = null;
        public static int QueueCount => _queue.Count;
        public static bool IsTranslating => isTranslating;
        public static string CurrentText => currentlyTranslating;

        /// <summary>
        /// Which attempt this line is on, and out of how many — 0 while it is on its first.
        ///
        /// 🔴 **A counter only once there is something to count.** The first try is not a retry, so
        /// nothing is shown for it; and it is cleared when a line finishes AND when the next one
        /// starts, so a count left over from the previous text can never be read as this one's.
        ///
        /// ⚠ These are the placeholder repairs — the same question asked again because the answer
        /// came back with the game's slots moved or missing. Not the parameter negotiation beside
        /// them, which changes the QUESTION rather than repeating it, and not a rate-limit backoff,
        /// which puts a different line back in the queue.
        /// </summary>
        public static int RetryAttempt => _retryAttempt;
        public static int RetryTotal => _retryTotal;

        private static volatile int _retryAttempt;
        private static volatile int _retryTotal;

        /// <summary>Say which attempt is running. Attempt 0 is the first try and shows nothing.</summary>
        private static void NoteAttempt(int attempt, int total)
        {
            _retryAttempt = attempt == 0 ? 0 : attempt + 1;
            _retryTotal = attempt == 0 ? 0 : total;
        }
        /// <summary>True while the text being translated belongs to the mod's own interface.
        /// The overlay excerpt is meant to show GAME text; showing our own label there reads as
        /// the mod translating itself ("Translating: Translating:").</summary>
        public static bool CurrentTextIsOwnUI => currentTextIsOwnUI;
        private static bool currentTextIsOwnUI = false;

        // Own UI component tracking (mod interface)
        private static readonly HashSet<int> ownUIExcluded = ForgetByNumber.Tracked(new HashSet<int>());      // Never translate (title, lang codes, config values)
        private static readonly HashSet<int> ownUITranslatable = ForgetByNumber.Tracked(new HashSet<int>());  // Translate with UI-specific prompt
        private static readonly HashSet<int> ownUIPanelRoots = ForgetByNumber.Tracked(new HashSet<int>());    // Root GameObjects of our panels (for hierarchy check)

        // User exclusions (chat windows, player names, etc.) - stored in translations.json as _exclusions.
        // ⚠ The patterns AND what has already been decided for each target — see ExclusionRules for
        // why the memory travels with them rather than sitting here beside them.
        private static readonly ExclusionRules userExclusions = ForgetByNumber.Tracked(new ExclusionRules(), (rules, id) => rules.Forget(id));

        /// <summary>
        /// Current user exclusion patterns. Read-only access for UI.
        /// </summary>
        public static IReadOnlyList<string> UserExclusions => userExclusions.Patterns;

        // Font overrides (per-pattern font/size rules) - stored in translations.json as _font_overrides.
        // ⚠ The rules, what has been decided per target, AND the per-session verdicts on a pattern
        // that will not compile or will not finish — see FontRules for why they travel together.
        // The log is handed in rather than reached for, so a whole sequence replays without a game.
        private static readonly FontRules fontOverrides = ForgetByNumber.Tracked(new FontRules { Warn = LogWarning }, (rules, id) => rules.Forget(id));

        /// <summary>
        /// Current font override rules. Read-only access for UI.
        /// </summary>
        public static IReadOnlyList<FontOverrideRule> FontOverrides => fontOverrides.Rules;

        /// <summary>
        /// Find the first matching font override rule for a component.
        /// Uses caching by component instance ID. Returns null if no override matches.
        /// </summary>
        /// <param name="componentId">Component instance ID for caching</param>
        /// <param name="gameObjectPath">Hierarchy path (e.g. "Canvas/Panel/Text")</param>
        /// <param name="fontName">Current font name</param>
        /// <param name="textContent">Current text content</param>
        public static FontOverrideRule FindFontOverride(long componentId, string gameObjectPath, string fontName, string textContent)
        {
            return fontOverrides.Find(componentId, gameObjectPath, fontName, textContent);
        }

        /// <summary>
        /// Drop what these caches hold for a target that no longer exists.
        ///
        /// 🔴 Both are STRONG dictionaries keyed by id. For a Component that is harmless — ids are
        /// never reused and the maps are cleared wholesale when the rules change. For a UI Toolkit
        /// element it is not: they are recycled by the hundred, so an entry per element scrolled
        /// past would accumulate for the life of the process. The framework that holds its targets
        /// weakly calls this when one is collected.
        /// </summary>
        public static void ForgetTargetCaches(long id)
        {
            userExclusions.Forget(id);
            fontOverrides.Forget(id);
        }

        /// <summary>
        /// Whether RTL text on a component should MIRROR its horizontal alignment (left↔right)
        /// or keep the game's own. Resolution order: the matched override rule, then the font's
        /// shared setting, then mirror — the default an RTL reader expects (user-arbitrated).
        /// Null/unknown font falls through to the default rather than guessing.
        /// </summary>
        public static bool ShouldMirrorRtlAlignment(string settingsFontName, FontOverrideRule overrideRule)
        {
            string choice = overrideRule?.rtl_alignment;
            if (string.IsNullOrEmpty(choice) && !string.IsNullOrEmpty(settingsFontName)
                && FontSettingsMap.TryGetValue(settingsFontName, out var settings))
                choice = settings.rtl_alignment;
            return !string.Equals(choice, "keep", StringComparison.OrdinalIgnoreCase);
        }


        /// <summary>
        /// Replace all font override rules at once (called by Apply in UI).
        /// Marks metadata dirty but does NOT save — caller should save after all changes.
        /// </summary>
        public static void SetFontOverrides(List<FontOverrideRule> rules)
        {
            fontOverrides.Load(rules);
            FontManager.ClearComponentScaleOverrides();
            // Clear font size caches so ApplyFontScale re-reads from true originals
            TranslatorPatches.ClearFontSizeCache();
            // Clear last-translated cache so ForceRefreshAllText doesn't early-return
            // before reaching ApplyFontScale (the "already translated" check skips font scale)
            Router.ClearLastTranslated();
            SetMetadataDirty();
        }

        #region Settings sections (fonts, rules, images, exclusions, variables, game settings)

        // These six sections travel inside translations.json alongside the lines.
        // Building and applying them lives here, in ONE place, so that loading a
        // file, saving it, and replacing a single section on the player's request
        // can never drift apart. See analyse/metadata-visibility-and-sync.md.

        /// <summary>
        /// The section as it stands in memory, in the exact shape SaveCache
        /// writes to disk. Returns null when the section is empty.
        /// </summary>
        internal static JToken BuildSettingsSection(string section)
        {
            switch (section)
            {
                case SettingsSections.Fonts:
                    return BuildFontsSection();
                case SettingsSections.FontRules:
                    return BuildFontOverridesSection();
                case SettingsSections.Images:
                    return ImageReplacer.SaveToJson();
                case SettingsSections.Exclusions:
                    return BuildExclusionsSection();
                case SettingsSections.Variables:
                    return VariableManager.SaveToJson();
                case SettingsSections.GameSettings:
                    return BuildGameSettingsSection();
                default:
                    return null;
            }
        }

        private static JObject BuildFontsSection()
        {
            if (FontSettingsMap.Count == 0) return null;

            var fontsObj = new JObject();
            foreach (var kvp in FontSettingsMap)
            {
                var fontObj = new JObject
                {
                    ["enabled"] = kvp.Value.enabled,
                    ["fallback"] = kvp.Value.fallback,
                    ["type"] = kvp.Value.type
                };
                // Save the effective scale if not default (1.0). This is the value an
                // older mod reads (it knows neither scale_auto nor size_percent), so it
                // must carry the full materialized product for backward-compatible size.
                if (Math.Abs(kvp.Value.scale - 1.0f) > 0.001f)
                {
                    fontObj["scale"] = kvp.Value.scale;
                }
                // Persist the Phase B decomposition so a newer mod recomputes the
                // effective scale from the live design-scale + the deliberate percent.
                if (kvp.Value.scale_auto)
                    fontObj["scale_auto"] = true;
                if (Math.Abs(kvp.Value.size_percent - 1.0f) > 0.001f)
                    fontObj["size_percent"] = kvp.Value.size_percent;
                if (kvp.Value.keep_lines)
                    fontObj["keep_lines"] = true;
                // Same rule as the rules' rtl_alignment below: a font field that only lives in
                // memory is unchecked at every launch and never reaches whoever downloads this
                // translation. Absent is the default (mirror).
                if (!string.IsNullOrEmpty(kvp.Value.rtl_alignment))
                    fontObj["rtl_alignment"] = kvp.Value.rtl_alignment;
                if (!string.IsNullOrEmpty(kvp.Value.decorations_accepted_without))
                    fontObj["decorations_accepted_without"] = kvp.Value.decorations_accepted_without;
                fontsObj[kvp.Key] = fontObj;
            }

            return fontsObj;
        }

        private static JArray BuildFontOverridesSection()
        {
            if (!fontOverrides.Any) return null;

            var overridesArray = new JArray();
            foreach (var rule in fontOverrides.Rules)
            {
                var ruleObj = new JObject { ["match"] = rule.match };
                if (!string.IsNullOrEmpty(rule.replacement))
                    ruleObj["replacement"] = rule.replacement;
                if (Math.Abs(rule.size_multiplier) > 0.001f)
                    ruleObj["size_multiplier"] = rule.size_multiplier;
                if (!rule.enabled)
                    ruleObj["enabled"] = false;
                if (!string.IsNullOrEmpty(rule.comment))
                    ruleObj["comment"] = rule.comment;
                // Written and read like every other field — a rule field that only lives in
                // memory is gone at the next launch (rtl_alignment was, for a day; the font's own
                // rtl_alignment, in BuildFontsSection above, for three weeks).
                if (!string.IsNullOrEmpty(rule.rtl_alignment))
                    ruleObj["rtl_alignment"] = rule.rtl_alignment;
                overridesArray.Add(ruleObj);
            }

            return overridesArray;
        }

        private static JArray BuildExclusionsSection()
        {
            if (!userExclusions.Any) return null;

            var exclusionsArray = new JArray();
            foreach (var pattern in userExclusions.Patterns)
            {
                exclusionsArray.Add(pattern);
            }

            return exclusionsArray;
        }

        private static JObject BuildGameSettingsSection()
        {
            // Written only when a value leaves its default: the absence of the
            // section is itself the information "nothing was changed here"
            var settingsObj = new JObject();
            if (DisableEventSystemOverride)
                settingsObj["disable_eventsystem_override"] = true;
            if (!TypewritingDetection)
                settingsObj["typewriting_detection"] = false;
            if (!ConcatDetection)
                settingsObj["concat_detection"] = false;
            if (ReturnOriginalText)
                settingsObj["return_original_text"] = true;
            // ⚠ No ui_font here any more. It described the MOD's interface, and it lived in the
            // GAME's file — published with it, and taken from whoever wrote that file. It is
            // written in modui-translate.json now (see SaveModUiCache), which is the file it
            // belongs to and the one that never leaves this machine.

            return settingsObj.Count > 0 ? settingsObj : null;
        }

        /// <summary>
        /// Parse the _fonts section. Shared by loading a file and by replacing
        /// the section on the player's request, so both read it identically.
        /// </summary>
        private static Dictionary<string, FontSettings> ParseFontsSection(JToken token)
        {
            var result = new Dictionary<string, FontSettings>();
            var obj = token as JObject;
            if (obj == null) return result;

            foreach (var fontProp in obj.Properties())
            {
                // One of the mod's own copies ("UGT …") is no font of the game: a file written while
                // the mod's window registered its own font holds one, and it is dropped here so the
                // next save no longer carries it.
                if (DerivedFonts.IsOurFamily(fontProp.Name)) continue;

                var settings = new FontSettings();
                var fontObj = fontProp.Value as JObject;
                if (fontObj != null)
                {
                    settings.enabled = fontObj["enabled"]?.Value<bool>() ?? true;
                    settings.fallback = fontObj["fallback"]?.Value<string>();
                    settings.type = fontObj["type"]?.Value<string>();
                    settings.scale = fontObj["scale"]?.Value<float>() ?? 1.0f;
                    settings.scale_auto = fontObj["scale_auto"]?.Value<bool>() ?? false;
                    // Migration: pre-B translations have no size_percent and stored the
                    // deliberate % directly in `scale` (auto was always off) → carry it
                    // over so the effective size is preserved exactly (frozen).
                    var sizePercentToken = fontObj["size_percent"];
                    settings.size_percent = sizePercentToken != null
                        ? sizePercentToken.Value<float>()
                        : (settings.scale_auto ? 1.0f : settings.scale);
                    settings.keep_lines = fontObj["keep_lines"]?.Value<bool>() ?? false;
                    settings.rtl_alignment = fontObj["rtl_alignment"]?.Value<string>();
                    settings.decorations_accepted_without = fontObj["decorations_accepted_without"]?.Value<string>();
                }
                result[fontProp.Name] = settings;
            }

            return result;
        }

        private static List<FontOverrideRule> ParseFontOverridesSection(JToken token)
        {
            var result = new List<FontOverrideRule>();
            var array = token as JArray;
            if (array == null) return result;

            foreach (var item in array)
            {
                var ruleObj = item as JObject;
                if (ruleObj == null) continue;
                var rule = new FontOverrideRule
                {
                    match = ruleObj["match"]?.Value<string>(),
                    replacement = ruleObj["replacement"]?.Value<string>(),
                    size_multiplier = ruleObj["size_multiplier"]?.Value<float>() ?? 0f,
                    enabled = ruleObj["enabled"]?.Value<bool>() ?? true,
                    comment = ruleObj["comment"]?.Value<string>(),
                    rtl_alignment = ruleObj["rtl_alignment"]?.Value<string>(),
                };
                if (!string.IsNullOrEmpty(rule.match))
                {
                    result.Add(rule);
                }
            }

            return result;
        }

        private static List<string> ParseExclusionsSection(JToken token)
        {
            var result = new List<string>();
            var array = token as JArray;
            if (array == null) return result;

            foreach (var item in array)
            {
                var pattern = item.ToString();
                if (!string.IsNullOrEmpty(pattern))
                {
                    result.Add(pattern);
                }
            }

            return result;
        }

        private static void ApplyGameSettingsSection(JToken token)
        {
            var settingsObj = token as JObject;

            // A missing key means the default, never "keep what I had": these
            // values are only written when they leave their default, so reading
            // a file that omits them must restore the defaults
            DisableEventSystemOverride = settingsObj?["disable_eventsystem_override"]?.Value<bool>() ?? false;
            TypewritingDetection = settingsObj?["typewriting_detection"]?.Value<bool>() ?? true;
            ConcatDetection = settingsObj?["concat_detection"]?.Value<bool>() ?? true;
            SetReturnOriginalText(settingsObj?["return_original_text"]?.Value<bool>() ?? false);
            // ⚠ ui_font is deliberately NOT read here: the mod's interface font comes from the
            // interface file or from config.json, never from a game translation. LoadCache lifts
            // one out of an old file exactly once, on its way to the right place.
        }

        /// <summary>
        /// Replace one section with the given content (null = the other side has
        /// nothing here). Used when the player chooses, section by section, what
        /// to take from a downloaded translation.
        ///
        /// The caller saves and calls AfterSettingsSectionsChanged once.
        /// </summary>
        internal static void ApplySettingsSection(string section, JToken token)
        {
            switch (section)
            {
                case SettingsSections.Fonts:
                    ApplyFontsSectionPreservingInventory(token);
                    break;

                case SettingsSections.FontRules:
                    fontOverrides.Load(ParseFontOverridesSection(token));
                    break;

                case SettingsSections.Images:
                    ImageReplacer.LoadFromJson(token);
                    break;

                case SettingsSections.Exclusions:
                    userExclusions.Load(ParseExclusionsSection(token));
                    break;

                case SettingsSections.Variables:
                    VariableManager.LoadFromJson(token);
                    break;

                case SettingsSections.GameSettings:
                    ApplyGameSettingsSection(token);
                    break;
            }
        }

        /// <summary>
        /// Put one settings section into memory AS LOADING A FILE DOES IT — the single door
        /// LoadCache uses, both to empty a section before reading and to fill it from what it read.
        ///
        /// 🔴 **It exists because loading was the one act that had never joined this region.** The
        /// comment at the top says building and applying live here "in ONE place, so that loading a
        /// file, saving it, and replacing a single section can never drift apart" — and loading did
        /// exactly that: six hand-written branches matching six keys, a second copy of a list
        /// nothing compared to the first. Saving already walks
        /// <see cref="SettingsSections.All"/>, so a seventh section would have been written by
        /// every product and read back by nobody, in silence.
        ///
        /// 🔴 **Fonts are the one real exception, and naming it is the point of this method.** At
        /// LOAD the file is the whole truth, discovery inventory included: what a font is called on
        /// this machine rebuilds itself as the game is played. When the PLAYER replaces the section
        /// from a download the answer is the opposite — see
        /// <see cref="ApplyFontsSectionPreservingInventory"/>. Two acts, deliberately, and the
        /// difference now has a name instead of living in two places that happened to differ.
        ///
        /// ⚠ **A null token empties the section**, which is what every one of the six already did:
        /// each parser is `as JObject` / `as JArray` and yields nothing on anything else, and
        /// <c>Load(null)</c> is <c>Load(empty)</c> for both rule sets. That is also why no type
        /// guard is needed here — a malformed section leaves the section empty, and nothing throws.
        /// Throwing would matter: LoadCache's catch empties the translation cache and mints a new
        /// UUID.
        /// </summary>
        private static void ApplySectionAtLoad(string section, JToken token)
        {
            if (section == SettingsSections.Fonts)
            {
                FontSettingsMap.Clear();
                foreach (var kvp in ParseFontsSection(token))
                {
                    FontSettingsMap[kvp.Key] = kvp.Value;
                }
                return;
            }

            ApplySettingsSection(section, token);
        }

        /// <summary>
        /// Replace the font SETTINGS while keeping the discovery inventory.
        ///
        /// FontSettingsMap holds two different things: what the translator
        /// deliberately configured, and every font the mod happened to meet
        /// in-game (FontManager adds them on sight, with defaults). Clearing the
        /// map to take someone else's fonts would throw away the inventory of a
        /// game this player has explored and the other has not — and the mod
        /// needs it to know what it can act on.
        ///
        /// So: entries present in the incoming section are overwritten, entries
        /// absent from it are reset to defaults but KEPT (with their detected
        /// type), and incoming fonts we have never seen are added.
        /// </summary>
        private static void ApplyFontsSectionPreservingInventory(JToken token)
        {
            var incoming = ParseFontsSection(token);

            foreach (var name in FontSettingsMap.Keys.ToList())
            {
                if (incoming.ContainsKey(name)) continue;

                // Known locally, unset remotely: drop OUR settings, keep the entry
                var current = FontSettingsMap[name];
                FontSettingsMap[name] = new FontSettings
                {
                    enabled = true,
                    fallback = null,
                    type = current.type,
                    scale = 1.0f,
                    scale_auto = false,
                    size_percent = 1.0f
                };
            }

            foreach (var kvp in incoming)
            {
                // Keep a locally detected type when the incoming file has none:
                // the other player may never have met this font
                if (string.IsNullOrEmpty(kvp.Value.type)
                    && FontSettingsMap.TryGetValue(kvp.Key, out var known)
                    && !string.IsNullOrEmpty(known.type))
                {
                    kvp.Value.type = known.type;
                }
                FontSettingsMap[kvp.Key] = kvp.Value;
            }
        }

        /// <summary>
        /// Invalidate what the changed sections affect, once for the whole batch.
        /// Splitting this out keeps ApplySettingsSection free of side effects, so
        /// applying six sections does not clear the same caches six times.
        /// </summary>
        internal static void AfterSettingsSectionsChanged(IEnumerable<string> sections)
        {
            if (!InvalidateForSections(sections, out var changed)) return;

            SetMetadataDirty();

            LogInfo($"[Settings] Replaced sections: {string.Join(", ", changed.ToArray())}");

            // Rules taken from another translation: every component decided again against them now,
            // as an Apply in the Fonts tab does — not at each one's next text write.
            if (changed.Contains(SettingsSections.FontRules))
                TranslatorScanner.SpreadRefreshAllText(reapplyAllScales: true, rulesChanged: true);

            // A screen holding unapplied choices about these sections compared them to what was
            // there before: they were made on settings that have just been replaced.
            Host?.TranslationSettingsReplaced();
        }

        /// <summary>
        /// Drop what these sections govern, so the game is re-read against what they now say.
        ///
        /// 🔴 **Separate from <see cref="AfterSettingsSectionsChanged"/> because a RELOAD is not an
        /// edit.** Replacing a section from a screen changes what this install decided, and has to
        /// be recorded as unsynced; loading a different translation file changes the same things
        /// and records nothing — the file IS what it says.
        ///
        /// ⚠ **A reload is every section at once, and it did not say so.** ReloadCache loaded a new
        /// fonts section and dropped only the TEXT caches, so components kept the font the previous
        /// translation asked for. Seen on a real install (2026-09-08): restoring a Thai translation
        /// over a French one loaded its `_fonts` — Alatsi→Tahoma against the French Alatsi→Birch Std
        /// — and nothing in the font machinery ran. The game stayed on Birch Std until the fallback
        /// was toggled by hand in the Fonts tab, which goes through the other door.
        /// </summary>
        /// <returns>False when there was nothing to invalidate.</returns>
        private static bool InvalidateForSections(IEnumerable<string> sections, out HashSet<string> changed)
        {
            changed = new HashSet<string>(sections ?? Enumerable.Empty<string>());
            if (changed.Count == 0) return false;

            if (changed.Contains(SettingsSections.Fonts) || changed.Contains(SettingsSections.FontRules))
            {
                // ⚠ Not the rules moving — Load does that itself. This is the FONTS moving, and a
                // decision that matched on a font name is about a font that has just changed.
                fontOverrides.ForgetAll();
                FontManager.ClearComponentScaleOverrides();
                // Font sizes are read from true originals again
                TranslatorPatches.ClearFontSizeCache();
                // Without this, the "already translated" check returns early and
                // never reaches the font scale
                Router.ClearLastTranslated();
            }

            if (changed.Contains(SettingsSections.Images))
            {
                // 🔴 **Loading a replacement is not wearing it**, and the loader says so itself:
                // "we don't call ApplyToScene() here automatically". The pair that does both is
                // what a scene change runs — and a reload is the same event for these components,
                // since the file that named their images has just been replaced.
                //
                // ⚠ The old ones come off FIRST. A translation replacing fewer images than the one
                // before it would otherwise leave components wearing pictures the file now on disk
                // never mentions — the same shape as the font transition above.
                //
                // ⚠ Seen on a real install (2026-09-08): the definitions were read and the sprite
                // imported, and nothing appeared. Only "Loaded N replacement definitions" and
                // "Loaded N replacement sprites" were in the log; no apply pass followed, because
                // none was asked for.
                ImageReplacer.DropReplacements();
                ImageReplacer.LoadAllReplacements();
                ImageReplacer.ApplyToScene();
            }

            if (changed.Contains(SettingsSections.Variables))
            {
                // The definitions have changed, so the values read through the old ones describe
                // fields this file never named. Flagged rather than read now: the instances may
                // not exist yet — the same reason a scene change flags instead of reading.
                VariableManager.MarkNeedsRefresh();
            }

            ClearProcessingCaches();
            return true;
        }

        #endregion

        // Panel construction mode: when true, all translations are skipped
        // This prevents texts created during panel construction from being queued before we can register them
        private static int _constructionModeCount = 0;
        private static object _constructionModeLock = new object();

        /// <summary>
        /// Enter panel construction mode. While active, all translations are skipped.
        /// Call this before creating panel UI elements. Supports nested calls (reference counted).
        /// </summary>
        public static void EnterConstructionMode()
        {
            lock (_constructionModeLock)
            {
                _constructionModeCount++;
            }
        }

        /// <summary>
        /// Exit panel construction mode. Decrements the reference count.
        /// </summary>
        public static void ExitConstructionMode()
        {
            lock (_constructionModeLock)
            {
                if (_constructionModeCount > 0)
                    _constructionModeCount--;
            }
        }

        /// <summary>
        /// Returns true if we're currently in panel construction mode.
        /// </summary>
        public static bool IsInConstructionMode
        {
            get
            {
                lock (_constructionModeLock)
                {
                    return _constructionModeCount > 0;
                }
            }
        }

        /// <summary>
        /// Set while RestoreAllOriginals rewrites displayed texts back to their
        /// originals (cache reload): the text patches must not re-translate those
        /// writes — the outgoing cache is still loaded at that point and would
        /// reapply the stale translation over the restored original.
        /// </summary>
        public static volatile bool SuppressTranslationPatches = false;

        /// <summary>
        /// Register a component to be excluded from translation (mod title, language codes, config values).
        /// </summary>
        public static void RegisterExcluded(UnityEngine.Object component)
        {
            if (component != null)
                ownUIExcluded.Add(ObjectNumbers.Of(component));
        }

        /// <summary>
        /// Register a component to be translated with UI-specific prompt (labels, buttons).
        /// </summary>
        public static void RegisterUIText(UnityEngine.Object component)
        {
            if (component != null)
                ownUITranslatable.Add(ObjectNumbers.Of(component));
        }

        /// <summary>
        /// Register a panel root GameObject. All children will be identified as own UI via hierarchy check.
        /// Call this BEFORE creating any child components.
        /// </summary>
        public static void RegisterPanelRoot(GameObject panelRoot)
        {
            if (panelRoot != null)
            {
                ownUIPanelRoots.Add(ObjectNumbers.Of(panelRoot));
                // Clear hierarchy cache — components checked before this registration
                // may have been cached as "not own UI" and need re-evaluation
                _ownUIHierarchyCache.Clear();
            }
        }

        // Cache for IsOwnUIByHierarchy results (avoids repeated hierarchy traversal)
        // Key: component instanceId, Value: is own UI
        // Cleared on scene change (components become invalid)
        private static readonly Dictionary<int, bool> _ownUIHierarchyCache = ForgetByNumber.Tracked(new Dictionary<int, bool>());

        /// <summary>
        /// Check if a component is part of our UI by traversing up the hierarchy.
        /// Returns true if any parent is a registered panel root.
        /// Results are cached per instanceId to avoid repeated traversal.
        /// </summary>
        public static bool IsOwnUIByHierarchy(Component component)
        {
            if (component == null) return false;

            int id = ObjectNumbers.Of(component);
            if (_ownUIHierarchyCache.TryGetValue(id, out bool cached))
                return cached;

            bool result = false;
            Transform current = component.transform;
            while (current != null)
            {
                if (ownUIPanelRoots.Contains(ObjectNumbers.Of(current.gameObject)))
                {
                    result = true;
                    break;
                }
                current = current.parent;
            }

            // Both answers are cached. A NO can change when a panel root is registered — and
            // RegisterPanelRoot clears this cache for exactly that reason — so caching only the
            // YES meant every ordinary game component re-walked its whole parent chain on every
            // scanner pass (measured with the batch loop at 25 % of a core on a uGUI game).
            _ownUIHierarchyCache[id] = result;
            return result;
        }

        #region User Exclusions

        /// <summary>
        /// Get the full hierarchy path of a GameObject (e.g., "Canvas/Panel/ChatWindow/MessageList").
        /// Used for exclusion pattern matching.
        /// </summary>
        public static string GetGameObjectPath(GameObject obj)
        {
            if (obj == null) return "";

            var parts = new List<string>();
            var current = obj.transform;
            while (current != null)
            {
                parts.Insert(0, current.name);
                current = current.parent;
            }
            return string.Join("/", parts);
        }

        /// <summary>
        /// Where a component sits, the same from one launch to the next: its path with each step's
        /// sibling index, then its type — what TextRouter.Heads remembers a finding on.
        ///
        /// ⚠ Not <see cref="GetGameObjectPath"/>: names repeat among siblings (the rows of a list are
        /// all `Item/Text`), and a finding about one row must not speak for the next. An index moves
        /// when a list is reordered — the finding is then simply made again, one request at worst.
        /// </summary>
        public static string GetComponentPlace(Component component)
        {
            if (component == null) return null;

            var parts = new List<string>();
            var current = component.transform;
            while (current != null)
            {
                parts.Insert(0, current.name + "[" + current.GetSiblingIndex() + "]");
                current = current.parent;
            }
            return string.Join("/", parts) + "#" + component.GetType().Name;
        }

        /// <summary>
        /// A place as a person reads it: the last steps of the path without their indices, and the
        /// component's type — `Panel/Recorder/Text (TextMeshProUGUI)`. Only what is shown; the place
        /// itself is what is kept and matched.
        /// </summary>
        public static string DescribeComponentPlace(string place)
        {
            if (string.IsNullOrEmpty(place)) return "";
            int hash = place.LastIndexOf('#');
            string path = hash >= 0 ? place.Substring(0, hash) : place;
            string type = hash >= 0 ? place.Substring(hash + 1) : null;
            var steps = path.Split('/');
            var shown = new List<string>();
            for (int i = Math.Max(0, steps.Length - 3); i < steps.Length; i++)
            {
                int bracket = steps[i].LastIndexOf('[');
                shown.Add(bracket > 0 ? steps[i].Substring(0, bracket) : steps[i]);
            }
            return string.Join("/", shown) + (type != null ? $" ({type})" : "");
        }

        /// <summary>
        /// Check if a component is excluded by user-defined patterns.
        /// Uses caching for performance.
        /// </summary>
        public static bool IsUserExcluded(Component component)
        {
            // Before the instance id: this runs on every text write, and reading an id off an
            // IL2CPP proxy is not free when nobody has written a single pattern.
            if (component == null || !userExclusions.Any) return false;

            long id = ObjectNumbers.Of(component);
            if (TryCachedExclusion(id, out bool cached)) return cached;

            return RememberExclusion(id, GetGameObjectPath(component.gameObject));
        }

        /// <summary>True when any patterns exist at all. Ask before building a path.</summary>
        public static bool HasExclusionPatterns => userExclusions.Any;

        /// <summary>The answer already known for this target, if there is one.</summary>
        public static bool TryCachedExclusion(long id, out bool excluded)
        {
            return userExclusions.TryRecall(id, out excluded);
        }

        /// <summary>
        /// Decide, and remember, whether this path is excluded — and say so in the log.
        ///
        /// ⚠ The log line is what stays HERE: the rule itself has no logger, on purpose, so that a
        /// whole sequence of it can be replayed without a game.
        /// </summary>
        public static bool RememberExclusion(long id, string path)
        {
            bool excluded = userExclusions.Decide(id, path);

            if (excluded)
                LogDebug("[Exclusion] Matched: " + (path ?? ""));

            return excluded;
        }


        /// <summary>
        /// Mark metadata as modified (fonts, images, exclusions).
        /// Triggers upload detection on next sync check.
        /// </summary>
        public static void SetMetadataDirty()
        {
            if (!MetadataDirty)
            {
                MetadataDirty = true;
                LogDebug("[Sync] Metadata marked dirty");
            }
        }

        /// <summary>
        /// Reset metadata dirty flag after successful upload.
        /// </summary>
        public static void ResetMetadataDirty()
        {
            MetadataDirty = false;
        }

        /// <summary>
        /// Add a new exclusion pattern. Clears the cache.
        /// </summary>
        public static void AddExclusion(string pattern)
        {
            // ⚠ Only when something was actually written: saving on a duplicate would rewrite the
            // translation and mark the metadata dirty for nothing.
            if (userExclusions.Add(pattern))
            {
                SetMetadataDirty();
                SaveCache();
                LogDebug("[Exclusion] Added: " + pattern.Trim());
            }
        }

        /// <summary>
        /// Remove an exclusion pattern. Clears the cache.
        /// </summary>
        public static bool RemoveExclusion(string pattern)
        {
            if (userExclusions.Remove(pattern))
            {
                SetMetadataDirty();
                SaveCache();
                LogDebug($"[Exclusion] Removed: {pattern}");
                return true;
            }
            return false;
        }

        /// <summary>
        /// Clear all exclusions.
        /// </summary>
        public static void ClearExclusions()
        {
            userExclusions.Clear();
            SaveCache();
            LogDebug("[Exclusion] Cleared all exclusions");
        }

        /// <summary>
        /// Clear the exclusion cache (call on scene change).
        /// </summary>
        public static void ClearUserExclusionCache()
        {
            userExclusions.ForgetAll();
        }

        #endregion

        /// <summary>
        /// Check if a component is excluded from translation (mod title, language codes, config values).
        /// </summary>
        public static bool IsOwnUIExcluded(int instanceId) => ownUIExcluded.Contains(instanceId);

        /// <summary>
        /// Check if a component is part of our own UI (registered or in panel hierarchy).
        /// </summary>
        public static bool IsOwnUI(int instanceId) => ownUIExcluded.Contains(instanceId) || ownUITranslatable.Contains(instanceId);

        /// <summary>
        /// Check if a component is part of our own UI (by instance ID or hierarchy).
        /// </summary>
        public static bool IsOwnUI(Component component)
        {
            if (component == null) return false;
            int instanceId = ObjectNumbers.Of(component);
            return IsOwnUI(instanceId) || IsOwnUIByHierarchy(component);
        }

        // ── Mod-interface translation: what the interface file asks for vs what the user overrides ──

        private static string _fontAvailabilityCheckedFor;
        private static bool _fontAvailabilityResult;

        /// <summary>
        /// Interface font in effect: the local choice wins, otherwise what the interface file asks
        /// for (<see cref="ModUiFont"/>).
        ///
        /// ⚠ It used to fall back on the GAME translation's `_settings.ui_font` — a mod setting
        /// living in the game's file, published with it and taken from whoever wrote it. The font
        /// now travels with the interface itself, which is the thing it renders.
        /// </summary>
        public static string EffectiveInterfaceFont
        {
            get
            {
                string local = Config?.interface_font;
                return !string.IsNullOrEmpty(local) ? local : ModUiFont;
            }
        }

        /// <summary>
        /// The font the mod's window draws its INTERFACE with — its buttons, titles and labels: the
        /// interface font when one is set and present, null otherwise (the window keeps its own
        /// built-in font). Never a font of the game (user, 2026-10-01: the interface stays legible
        /// in its own font whatever the game is translated into; the game's text shown in the window
        /// has fonts of its own — <see cref="WindowFontFor"/>).
        /// </summary>
        public static string WindowFont
        {
            get
            {
                string chosen = EffectiveInterfaceFont;
                if (string.IsNullOrEmpty(chosen)) return null;
                return InterfaceFontMissing ? null : chosen;
            }
        }

        private static readonly Dictionary<string, bool> _sideFontAvailable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The font the mod's window draws one side of the GAME's text with (ModWindowText): the
        /// source or target text font when one is chosen and present on this machine, the
        /// interface's (<see cref="WindowFont"/>) otherwise. null side = the interface itself.
        /// A chosen font absent from this machine is said once, and the interface's is used.
        /// </summary>
        public static string WindowFontFor(GameTextSide? side)
        {
            if (side == null) return WindowFont;
            string chosen = side == GameTextSide.Source ? Config?.source_text_font
                          : side == GameTextSide.Target ? Config?.target_text_font
                          : Config?.object_name_font;
            if (string.IsNullOrEmpty(chosen)) return WindowFont;
            // A game font is there or not with the scene, never "missing on this machine": the
            // window asks for it when it draws, and again at each scene (UI.GameTextFonts).
            if (FontManager.IsGameFontRef(chosen)) return chosen;
            if (!_sideFontAvailable.TryGetValue(chosen, out bool available))
            {
                available = AssetAvailability.IsFontAvailable(chosen);
                _sideFontAvailable[chosen] = available;
                if (!available)
                    LogWarning($"[UIManager] The {ModWindowText.Describe(side)} font '{chosen}' is missing on this machine — the interface font draws that text");
            }
            return available ? chosen : WindowFont;
        }

        /// <summary>
        /// An interface font is required but absent from this machine. Cached: this is read from
        /// translation hot paths, and resolving a font name touches the filesystem.
        /// </summary>
        public static bool InterfaceFontMissing
        {
            get
            {
                string font = EffectiveInterfaceFont;
                if (string.IsNullOrEmpty(font)) return false;
                // A game font comes and goes with the scenes: loaded or not is the window's to find
                // when it draws (TranslatorUIManager.ApplyInterfaceFont), never a missing install.
                if (FontManager.IsGameFontRef(font)) return false;

                if (_fontAvailabilityCheckedFor != font)
                {
                    _fontAvailabilityCheckedFor = font;
                    _fontAvailabilityResult = AssetAvailability.IsFontAvailable(font);
                }
                return !_fontAvailabilityResult;
            }
        }

        /// <summary>Forget the cached font-availability verdict (after fonts are (un)installed).</summary>
        public static void InvalidateInterfaceFontAvailability()
        {
            _fontAvailabilityCheckedFor = null;
            _sideFontAvailable.Clear();
        }

        /// <summary>
        /// Whether the mod's own interface should be translated right now.
        ///
        /// The local setting wins when the user expressed one; otherwise the interface file itself
        /// decides — one already sitting there was translated on this machine, so carry on.
        ///
        /// 🔴 **It used to be decided by the GAME's translation**, which held the interface lines:
        /// downloading somebody's translation both turned this on for a person who never asked and
        /// supplied the words of our own buttons. The answer now comes from a file that is never
        /// downloaded, which is what makes the question safe to ask at all.
        ///
        /// Overriding both: if the required font is missing we keep the interface in English. The
        /// alternative is a UI full of boxes — and unlike the game, where boxes prompt the user to
        /// open this very interface and see what resources are missing, an unreadable interface
        /// leaves nowhere to go.
        /// </summary>
        public static bool ShouldTranslateOwnUI
        {
            get
            {
                if (InterfaceFontMissing) return false;
                bool? local = Config?.translate_mod_ui;
                return local ?? ModUiHasLines;
            }
        }

        /// <summary>
        /// Check if a component should use UI-specific prompt (own UI).
        /// Returns false when the mod interface is not being translated.
        /// Uses hierarchy check if not explicitly registered.
        /// </summary>
        public static bool IsOwnUITranslatable(int instanceId) => ShouldTranslateOwnUI && ownUITranslatable.Contains(instanceId);

        /// <summary>
        /// Check if a component should use UI-specific prompt (own UI).
        /// Uses hierarchy check to identify own UI even before individual registration.
        /// </summary>
        public static bool IsOwnUITranslatable(Component component)
        {
            if (!ShouldTranslateOwnUI) return false;
            if (component == null) return false;
            int instanceId = ObjectNumbers.Of(component);
            // Check explicit registration first, then hierarchy
            if (ownUITranslatable.Contains(instanceId)) return true;
            // If in hierarchy and NOT explicitly excluded, it's translatable
            if (IsOwnUIByHierarchy(component) && !ownUIExcluded.Contains(instanceId)) return true;
            return false;
        }

        /// <summary>
        /// Check if a component should be skipped for translation entirely.
        /// True if: (1) in construction mode, (2) explicitly excluded, OR (3) own UI but translate_mod_ui is disabled.
        /// Uses hierarchy check to identify own UI even before individual registration.
        /// </summary>
        public static bool ShouldSkipTranslation(int instanceId)
        {
            // Skip all translations during panel construction or original-text restore
            if (IsInConstructionMode || SuppressTranslationPatches)
                return true;
            if (ownUIExcluded.Contains(instanceId))
                return true;
            if (ownUITranslatable.Contains(instanceId) && !ShouldTranslateOwnUI)
                return true;
            return false;
        }

        /// <summary>
        /// Check if a component should be skipped for translation entirely.
        /// True if: (1) in construction mode, (2) explicitly excluded, OR (3) own UI but translate_mod_ui is disabled.
        /// Uses hierarchy check to identify own UI even before individual registration.
        /// </summary>
        public static bool ShouldSkipTranslation(Component component)
        {
            // Skip all translations during panel construction or original-text restore
            if (IsInConstructionMode || SuppressTranslationPatches)
                return true;
            if (component == null) return false;

            // Check user-defined exclusions (priority - shared via translations.json)
            if (IsUserExcluded(component))
                return true;

            int instanceId = ObjectNumbers.Of(component);
            // Explicitly excluded - always skip
            if (ownUIExcluded.Contains(instanceId))
                return true;
            // Explicitly translatable - skip only if the mod interface isn't being translated
            if (ownUITranslatable.Contains(instanceId))
                return !ShouldTranslateOwnUI;
            // Part of our UI by hierarchy but NOT explicitly registered as translatable:
            // WHITELIST for the mod GUI — only RegisterUIText'd chrome (labels/buttons/hints) is
            // ever translated. Everything else in our UI (dropdown VALUES, input-field text,
            // font/language names, tags, user input) is skipped, so translating it can't corrupt
            // the UI. This is GUI-only: game text (not own UI) falls through to `return false`.
            if (IsOwnUIByHierarchy(component))
                return true;
            return false;
        }

        // Marker for skipped translations (text not in expected source language)
        private const string SkipTranslationMarker = Answers.SkipMarker;

        // The format this mod writes and migrates to — the socle's, so the mod, the Manager and the
        // site agree on it (common/TranslationFormat).
        private const int CurrentEngineVersion = TranslationFormat.Current;



        // The placeholder rules moved to UnityGameTranslator.Common.Placeholders: what a game
        // accepts back from a model, and what to say to one that broke it. They were reproduced in
        // the manager to score models, and a reproduction is precisely what must not exist — what
        // the tests measure has to be what a game enforces, down to the sentence sent back on the
        // second attempt.

        // Managed id of the Unity main thread, captured in Initialize (which the
        // mod loaders always call on it). Unity APIs are main-thread only; on
        // IL2CPP an off-thread call dies with a native, uncatchable
        // AccessViolationException instead of a managed exception.
        private static int _mainThreadId = -1;

        /// <summary>
        /// True when the current thread is the Unity main thread.
        /// Patches invoked from middleware background threads (e.g. Rewired's
        /// input thread) must check this before touching any Unity API.
        /// </summary>
        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        /// <summary>
        /// Initialize the translation core
        /// </summary>
        public static void Initialize(IModLoaderAdapter adapter)
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            Instance = new TranslatorCore();
            Adapter = adapter;
            TranslationMerger.Say = LogInfo;
            // Every failure caught at a boundary is said in this log (Engine/Faults).
            Faults.AttachSink(line => adapter.LogWarning(line));
            // What an assembly could not load of its types: an expected answer, at debug level.
            AssemblyTypes.DebugSink = LogDebug;

            // Before anything reads or writes JSON: a runtime that refuses to emit methods would
            // otherwise fail every object the config and the translation are made of (issue #29).
            JsonRuntime.AdaptToRuntime(adapter.LogInfo, adapter.LogWarning);

            // Before anything can make a call: every HttpClientHandler sends through it (issue #31).
            UnityGameTranslator.Net.Http.HttpTransport.Current = adapter.HttpTransport;

            // The adapter is what names the loader, so the User-Agent can only be complete from
            // here — see ApiClient.RefreshUserAgent. Done before anything can make a call.
            ApiClient.RefreshUserAgent();

            // Catch-all for exceptions that escape from async void methods, raw
            // threads, or anything else that bypasses our explicit try/catch
            // blocks. Without this the host (Unity, BepInEx, MelonLoader) may
            // tear down the process on the first unobserved exception, leaving
            // the user with no diagnostic.
            // SetObserved() prevents the BCL from re-raising the unobserved
            // task exception event, which on some runtimes does crash the app.
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                Adapter?.LogError($"[Unhandled] {ex?.GetType().Name ?? "?"}: {ex?.Message}\n{ex?.StackTrace}");
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (sender, e) =>
            {
                Adapter?.LogError($"[UnobservedTask] {e.Exception?.Flatten().GetBaseException().Message}\n{e.Exception?.StackTrace}");
                e.SetObserved();
            };

            // Use the folder provided by the adapter directly (no subfolder)
            ModFolder = adapter.GetPluginFolder();

            if (!Directory.Exists(ModFolder))
                Directory.CreateDirectory(ModFolder);

            // Where fonts, pictures and packs go — made here so a player told "put it in packs/" finds
            // the folder (AssetPacks.PreparedFolders). ⚠ Never a reason to stop: the game goes on.
            foreach (var prepared in UnityGameTranslator.Common.AssetPacks.PreparedFolders)
            {
                try { Directory.CreateDirectory(Path.Combine(ModFolder, prepared)); }
                catch (Exception e) { Adapter?.LogWarning($"[Assets] Could not create {prepared}/: {e.Message}"); }
            }

            // As early as the mod exists: the engine lists the system font folder once, and fonts/
            // must already be in that list for legacy text to find its files by name — the derived
            // copies too (DerivedFonts: complex scripts in the engines that draw by codepoint).
            string fontsFolder = Path.Combine(ModFolder, UnityGameTranslator.Common.AssetPacks.FontsFolder);
            var shownAtStart = DerivedFonts.Prepare(fontsFolder, adapter.IsIL2CPP,
                Path.Combine(ModFolder, "translations.json"), Path.Combine(ModFolder, "config.json"),
                Path.Combine(ModFolder, ModUi.FileName));
            // The game's own fonts extracted by an earlier launch, behind the replacements of legacy
            // text (GameFontFiles, issue #33).
            shownAtStart.AddRange(GameFontFiles.Prepare(fontsFolder));
            GameFontFiles.Locate(Engine.GamePaths.DataFolder(UnityEngine.Application.dataPath), UnityEngine.Application.unityVersion);
            FontFolderRedirect.Install(fontsFolder, shownAtStart, DerivedFonts.Pool);

            CachePath = Path.Combine(ModFolder, "translations.json");
            ModUiCachePath = Path.Combine(ModFolder, ModUi.FileName);
            ConfigPath = Path.Combine(ModFolder, "config.json");

            LoadConfig();
            DebugMode = Config.debug;
            if (Config.debug_text_trace) SetTextTrace(true);

            // Always-on environment snapshot. Logged at LogInfo level (not LogDebug) so it
            // ships in user reports without them having to flip a debug flag first. Cheap
            // to produce and pays for itself the first time we receive a "doesn't work on
            // my machine" log — we already have the Unity version, OS, GPU, driver, RAM
            // and chosen mod loader without a second round-trip.
            LogRuntimeEnvironment();

            // Initialize type resolution (must be before patches and scanning)
            TypeHelper.Initialize();

            // Initialize font manager for non-Latin script support
            FontManager.Initialize();

            // Initialize custom font loader (user-provided SDF fonts)
            CustomFontLoader.Initialize(ModFolder);

            // Initialize image replacer for bitmap text translation
            ImageReplacer.Initialize(ModFolder);

            httpClient = CreateHttpClient(Config);

            // Detect game
            CurrentGame = GameDetector.DetectGame();
            if (CurrentGame != null)
            {
                Adapter.LogInfo($"Detected game: {CurrentGame.name} (Steam: {CurrentGame.steam_id ?? "N/A"})");
            }

            LoadCache();

            // Pre-load configured fallback fonts so they're ready for first use
            FontManager.PreloadConfiguredFallbacks();

            StartTranslationWorker();

            if (Config.preload_model && Config.enable_ai && Config.translation_backend == "llm")
            {
                // 🔴 **Off this thread, because Initialize runs on the game's.** PreloadModel
                // blocks on its answer, and loading a model is not quick: measured at 4.1 s on one
                // machine with a small model and a cold server, and a player with a large one
                // waits far longer — a freeze at startup that everybody rightly blames on the mod,
                // because it IS the mod.
                //
                // ⚠ Fire and forget is safe HERE and nowhere by default: PreloadModel catches
                // everything it can throw and logs it, so this task cannot fault and leave an
                // exception nobody looks at (see SseClient.Connect for the case where it did).
                Task.Run(PreloadModel);
            }

            // 🔴 **WHICH build is running, said out loud.** A version number does not answer it
            // during development: the same version is rebuilt twenty times in an afternoon, and on
            // 2026-09-19 an hour went into reading field reports without knowing whether the game
            // held the fix being discussed. The file's own date answers it in one glance, and
            // costs one line.
            Adapter.LogInfo($"UnityGameTranslator v{PluginInfo.Version} initialized! (built {BuiltWhen()})");
            if (Config.IsTranslationEnabled)
            {
                string backendName = Config.translation_backend == "llm"
                    ? $"LLM ({Config.ai_model} @ {Sanitize.Url(Config.ai_url)})"
                    : Config.translation_backend == "google"
                        ? "Google Translate"
                        : Config.translation_backend == "deepl"
                            ? $"DeepL ({(Config.deepl_use_free ? "Free" : "Pro")})"
                            : Config.translation_backend;
                Adapter.LogInfo($"Translation: ENABLED - Backend: {backendName}");
            }
            string srcLang = Config.GetSourceLanguage() ?? "auto-detect";
            string tgtLang = Config.GetTargetLanguage();
            Adapter.LogInfo($"Translation: {srcLang} -> {tgtLang}");
            Adapter.LogInfo($"Cache entries: {TranslationCache.Count}, Pattern entries: {Patterns.Count}");
        }

        /// <summary>
        /// When the plugin file in this game's folder was last written — the one question a version
        /// number cannot answer while a build is rebuilt twenty times in an afternoon.
        ///
        /// ⚠ Read off the folder the adapter names, never off the assembly's own Location, which is
        /// empty on IL2CPP. Unknown rather than absent when it cannot be read: a line that lies
        /// about which build is running would be worse than no line.
        /// </summary>
        private static string BuiltWhen()
        {
            try
            {
                string folder = Adapter?.GetPluginFolder();
                if (string.IsNullOrEmpty(folder)) return "unknown";
                string dll = System.IO.Path.Combine(folder, "UnityGameTranslator.dll");
                if (!System.IO.File.Exists(dll)) return "unknown";
                return System.IO.File.GetLastWriteTime(dll).ToString("yyyy-MM-dd HH:mm");
            }
            catch (Exception ex) { return "unknown (" + ex.GetType().Name + ")"; }
        }

        public static void OnSceneChanged(string sceneName)
        {
            // The objects gone with the old scene: their numbers forgotten everywhere (ObjectNumbers).
            ObjectNumbers.Sweep();
            lastSeenText.Clear();
            _ownUIHierarchyCache.Clear();
            TranslatorScanner.OnSceneChange();
            TranslatorPatches.ClearCache();

            FontManager.OnSceneChanged();
            Host?.SceneChanged();

            // Load/reload image replacements for the new scene
            ImageReplacer.OnSceneChange();

            // Flag variables for refresh on next text request
            // (instances don't exist yet at scene change time)
            VariableManager.MarkNeedsRefresh();

            // A held queue gets one more try: a new scene is a new moment, and the server may be back.
            TryBackendAgain();

            if (DebugMode)
                Adapter?.LogInfo($"Scene: {sceneName}");
        }

        /// <summary>
        /// Called when a scene is unloaded. Cleans up stale references from the old scene.
        /// </summary>
        public static void OnSceneUnloaded(string sceneName)
        {
            // Clean dead refs immediately (don't wait for periodic cleanup)
            FontManager.CleanDeadComponentRefs();
            TranslatorPatches.CleanDeadRefs();
            Router.ClearTypewritingState();
            TypeHelper.ForgetSceneMembership();

            if (DebugMode)
                Adapter?.LogInfo($"Scene unloaded: {sceneName}");
        }

        public static void OnShutdown()
        {
            ShuttingDown = true;
            Adapter?.LogInfo("[Shutdown] Starting cleanup...");

            // Hand back any Input System device we took. A game left with its keyboard disabled is
            // unplayable, and nothing else would ever put that right — first, before anything that
            // could fail and skip it.
            // Each step of the shutdown is its own boundary: one that fails must not skip the ones
            // after it (the keyboard handed back, the file saved) — and is said.
            try { UniverseLib.Input.InputCapture.ReleaseAll(); } catch (Exception e) { Faults.Say("Shutdown input release", e); }
            // A game left frozen would be unplayable, and nothing else would put it right.
            try { GamePause.Release(); } catch (Exception e) { Faults.Say("Shutdown game pause release", e); }
            // The engine gets its real file functions back before this code goes away: it still opens
            // files while the game closes.
            try { FontFolderRedirect.Uninstall(); } catch (Exception e) { Faults.Say("Shutdown font folder", e); }
            // The glyph names handed out this session: the next launch writes them into its copies.
            try { DerivedFonts.SaveNames(); } catch (Exception e) { Faults.Say("Shutdown derived font names", e); }

            // The host stops its streams and ends the live edit session server-side (bounded
            // wait) — closing the game is one of the two legitimate session-end events, and it
            // must run BEFORE httpClient disposal below.
            try { Host?.ShuttingDown(); } catch (Exception e) { Faults.Say("Shutdown host", e); }

            // Stop the LateUpdate coroutine (it says its own failure)
            TranslatorScanner.StopLateUpdateRunner();

            // Remove the Canvas.willRenderCanvases subscription so the callback can't fire
            // against objects Unity is destroying during teardown (native crash on exit).
            try { FontManager.UnsubscribeWillRenderCanvases(); } catch (Exception e) { Faults.Say("Shutdown willRenderCanvases", e); }
            try { FontManager.UnsubscribeTextureRebuilt(); } catch (Exception e) { Faults.Say("Shutdown font atlas event", e); }
            try { Tk2dFonts.Shutdown(); } catch (Exception e) { Faults.Say("Shutdown tk2d atlas event", e); }
            try { Perf.Shutdown(); } catch (Exception e) { Faults.Say("Shutdown atlas rebuild count", e); }

            // Wait briefly for worker thread to notice ShuttingDown flag and exit
            if (workerRunning)
            {
                for (int i = 0; i < 20 && workerRunning; i++)
                    Thread.Sleep(10);
            }

            // 🔴 The model this game loaded goes with the game (ai_unload_on_exit, on by default).
            // Left to the server, Ollama keeps it on the graphics card five more minutes and LM
            // Studio keeps one it loaded on demand for an hour — and a game started in that time
            // ran at a fraction of its frame rate beside a 27B model it never asked for. Waited
            // for: sent in the background it would be cut with the process. Before the client is
            // disposed, which it needs.
            if (Config != null && Config.ai_unload_on_exit && _usedModel != null)
                SendModelMemory(ModelMemory.Release(_usedModelUrl, _usedModel), wait: true);

            // Dispose HttpClient (cancels in-flight requests)
            try { httpClient?.Dispose(); } catch (Exception e) { Faults.Say("Shutdown http client", e); }

            // A retranslation the worker never got to had its line taken out of the cache to make
            // room for an answer that will now never arrive. The save below writes the WHOLE cache,
            // so leaving it out here is how the line would vanish from the file — restored before,
            // not after.
            RestoreOutstandingRetranslations();

            if (cacheModified)
            {
                // SaveCache says a failed write itself; what fails around it is said here.
                try { SaveCache(); } catch (Exception e) { Faults.Say("Shutdown save", e); }
            }
            // No try/catch: SaveModUiCache logs its own failure rather than throwing.
            SaveModUiCacheIfDirty();

            Adapter?.LogInfo($"Session: {translatedCount} translations, {cacheHitCount} cache hits, {aiTranslationCount} AI calls");
            Adapter?.LogInfo($"Skipped: {skippedAlreadyTranslated} (reverse cache)");
            Adapter?.LogInfo("[Shutdown] Cleanup complete");
        }

        /// <summary>
        /// Has anybody agreed to what this mod does to this game yet?
        ///
        /// Until they have, the mod may keep its own plumbing alive but must not act on the game:
        /// no scanning, no translating, no writing the cache back. Two doors open this latch and
        /// they write the same key, so the mod cannot tell them apart and does not need to:
        /// the first-run wizard on Finish, and the Manager — but only once its settings answer
        /// every question the wizard asks (GameConfigWriter, "not a preference, it is a latch").
        ///
        /// Deliberately NOT "is anything configured": the mod stayed quiet during the wizard only
        /// because nothing had been set up yet, which is an accident, not a decision. Someone who
        /// installs a community translation through the Manager arrives with fonts and images
        /// already configured — and those would have been applied while the wizard was still
        /// asking for permission.
        /// </summary>
        public static bool SetupCompleted => Config != null && Config.first_run_completed;

        /// <summary>
        /// The three ways this mod alters a game, each behind its own switch AND behind the latch.
        /// Read these — never <c>Config.enable_*</c> — anywhere the answer decides whether the game
        /// is touched. The raw flags stay for the screens that show and set them.
        ///
        /// ⚠ The latch is not redundant with the switches: all three default to TRUE while
        /// first_run_completed defaults to false. What kept the mod quiet during the wizard was
        /// never a decision, only the fact that a fresh install has an empty cache and no backend —
        /// and that stops being true the moment a translation is installed alongside the mod
        /// (the Manager's ordinary job) or the config alone goes missing. Observed: a game whose
        /// config.json was renamed still showed 62 translations from its cache and had its font
        /// swapped, with the wizard on screen asking for permission.
        /// </summary>
        public static bool TranslationsActive
            => SetupCompleted && Config.enable_translations;

        /// <inheritdoc cref="TranslationsActive"/>
        /// <remarks>
        /// 🔴 Under the translations switch too (user, 2026-09-25: "disabling translation means
        /// back to the original as if UGT had changed nothing, re-enabling means everything back").
        /// Fonts and images are replaced FOR the translation; with the translations off, a
        /// replacement font left in place drew the game's own English in our font — and the scene
        /// pass put it back seconds after the switch had taken it away, so the text visibly
        /// changed shape under the player's eyes.
        /// </remarks>
        public static bool FontReplacementActive
            => TranslationsActive && Config.enable_font_replacement;

        /// <inheritdoc cref="FontReplacementActive"/>
        public static bool ImageReplacementActive
            => TranslationsActive && Config.enable_image_replacement;

        public static void OnUpdate(float currentTime)
        {
            // Feed the scanner's adaptive frame-time budget on every frame.
            // The scanner uses recent frame-time variance to size its per-frame work budget.
            TranslatorScanner.RecordFrameTime();

            // Keep variable values (seeds, player names...) in sync with live game state
            VariableManager.OnUpdate(currentTime);

            if ((cacheModified || modUiCacheModified) && currentTime - lastSaveTime > 30f)
            {
                lastSaveTime = currentTime;
                // Off the main thread: this runs while the game is being played and translated.
                if (cacheModified) SaveCacheInBackground();
                SaveModUiCacheIfDirty();
            }
        }

        /// <summary>
        /// Toggle debug logging at runtime. DebugMode is a cached mirror of Config.debug
        /// (set at config load), so a live toggle must update both. Caller persists via SaveConfig.
        /// </summary>
        public static void SetRuntimeDebug(bool on)
        {
            if (Config != null) Config.debug = on;
            DebugMode = on;
        }

        /// <summary>
        /// Starts or stops the record of text writes (Engine/TextTrace), and keeps the setting
        /// saying which. Called at load and by the Options Apply.
        /// </summary>
        public static void SetTextTrace(bool on)
        {
            if (Config != null) Config.debug_text_trace = on;
            if (!on)
            {
                TextTrace.Stop(LogInfo);
                return;
            }

            if (string.IsNullOrEmpty(ModFolder)) return;
            try
            {
                // Frame and time from the engine, and only where the engine answers: a setter can
                // run on another thread (Rewired's input thread), where Unity refuses the question.
                TextTrace.Start(ModFolder, CachePath, Config?.target_language,
                    () => IsMainThread ? UnityEngine.Time.frameCount : -1,
                    () => IsMainThread ? UnityEngine.Time.realtimeSinceStartup : -1,
                    LogInfo);
            }
            catch (Exception ex)
            {
                // Said and left off: a trace that cannot be written must not take anything else down.
                if (Config != null) Config.debug_text_trace = false;
                LogWarning($"[TextTrace] could not start: {ex.GetType().Name}: {ex.Message}");
            }
        }

        #region Public Logging (for use by TranslatorPatches/TranslatorScanner)

        public static void LogInfo(string message) => Adapter?.LogInfo(message);
        public static void LogWarning(string message) => Adapter?.LogWarning(message);
        public static void LogError(string message) => Adapter?.LogError(message);
        /// <summary>
        /// Log only when debug mode is enabled (config.debug=true or debug.txt exists).
        /// Use for verbose/diagnostic messages that normal users don't need.
        /// </summary>
        public static void LogDebug(string message) { if (DebugMode) Adapter?.LogInfo(message); }

        /// <summary>
        /// Open a URL in the system browser, restricted to http/https. URLs reaching
        /// this point can come from the server (verification_uri, merge preview links,
        /// GitHub release assets): a hostile response must not be able to launch
        /// file://, UNC paths or custom protocol handlers via the OS shell.
        /// </summary>
        public static void OpenUrlSafe(string url)
        {
            if (string.IsNullOrEmpty(url))
                return;

            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                EngineStrings.OpenUrl(url);
            }
            else
            {
                LogWarning($"[Security] Blocked attempt to open non-http(s) URL: {Sanitize.Url(url)}");
            }
        }

        /// <summary>
        /// Starts a program on this machine. Returns false when it did not start, so the caller can
        /// offer something else rather than leave a button that did nothing.
        /// </summary>
        /// <remarks>
        /// 🔴 **Separate from <see cref="OpenUrlSafe"/> on purpose, and narrower.** That one refuses
        /// anything but http(s) precisely so a URL arriving from the network or from a config file
        /// can never become a command. This one runs a program, so the rule has to be stricter, and
        /// it lives in the CALLER: the only path ever passed here is one we found ourselves on this
        /// machine — a record the Manager wrote in its own folder, or a process already running
        /// under this user. Nothing that reaches us over the network, and nothing from config.json,
        /// may be handed to this. See ManagerLink, which is its only caller.
        ///
        /// ⚠ No arguments, ever. A program is started, never given instructions — an argument list
        /// is where a path turns into a command line.
        /// </remarks>
        public static bool LaunchSafe(string path)
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
                return false;

            try
            {
                using (System.Diagnostics.Process.Start(path)) { }
                return true;
            }
            catch (Exception ex)
            {
                // The boundary with the operating system, which is allowed to refuse: a policy, an
                // antivirus, a runtime that stripped the class. Logged rather than swallowed, and
                // answered by the caller offering the download page instead.
                LogWarning($"[Manager] Could not start {System.IO.Path.GetFileName(path)}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Shows a folder in the system's file browser. Returns false when it could not.
        /// </summary>
        /// <remarks>
        /// 🔴 Same contract as <see cref="LaunchSafe"/>: only a folder the mod itself owns (under
        /// <see cref="ModFolder"/>) is ever opened — never a path from the network or from config.json.
        /// A folder is handed to the system as a file:// address, which opens it and runs nothing.
        /// </remarks>
        public static bool OpenFolderSafe(string folder)
        {
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(ModFolder)) return false;

            var full = System.IO.Path.GetFullPath(folder);
            var root = System.IO.Path.GetFullPath(ModFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                       + System.IO.Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                LogWarning($"[Security] Blocked opening a folder outside the mod folder: {System.IO.Path.GetFileName(full)}");
                return false;
            }

            try
            {
                System.IO.Directory.CreateDirectory(full);   // prepared at start, but a player may have removed it
                EngineStrings.OpenUrl(new Uri(full).AbsoluteUri);
                return true;
            }
            catch (Exception ex)
            {
                // The boundary with the operating system; logged, and the caller says it on screen.
                LogWarning($"[Assets] Could not open {System.IO.Path.GetFileName(full)}/: {ex.Message}");
                return false;
            }
        }

        #endregion

        #region Config persistence

        /// <summary>
        /// Names of token fields on ModConfig that are encrypted via [JsonConverter(typeof(EncryptedTokenConverter))].
        /// Used in LoadConfig to inspect raw JSON and detect decryption failures or legacy plaintext that needs re-encryption.
        /// Keep in sync with the [JsonConverter] annotations on ModConfig properties.
        /// </summary>
        private static readonly string[] EncryptedTokenFieldNames = new[]
        {
            "api_token",
            "ai_api_key",
            "google_api_key",
            "deepl_api_key",
            "proxy_password",
        };

        /// <summary>
        /// Log a single snapshot of the runtime environment at mod startup. Every value
        /// is fetched defensively because some IL2CPP-on-exotic-Windows configurations
        /// throw on SystemInfo properties that look harmless. We never want this method
        /// to take the mod down — it's diagnostic.
        ///
        /// Captured here:
        ///  - Mod info: version, mod loader type
        ///  - Unity: version, platform, runtime version
        ///  - OS: name, processor, RAM
        ///  - GPU: name, memory, API/driver version, maxTextureSize
        /// </summary>
        // How much of what this game shows is nothing but private-use code points. Counted at the
        // single door, reported once, and read by nobody else.
        private static int _textsSeenAtDoor;
        private static int _privateUseOnlyTexts;
        private static bool _privateUseReported;

        /// <summary>
        /// Say once, out loud, when a game's text turns out to be written in a private area.
        ///
        /// 🔴 **Because that game shows nothing translated and nothing says why.** Some fonts map
        /// a whole alphabet into the private-use area — an older CJK encoding, a game doing its own
        /// Arabic or Indic shaping, a subsetted font that renumbered. Every one of those texts
        /// reads as symbols, is refused at this door, and the player is left with an untouched
        /// screen and no explanation. Never hiding a legitimate failure is the rule; this is what
        /// it costs to keep it here.
        ///
        /// ⚠ It reports, it never decides: the refusal above is unchanged. Recovering such a text
        /// would mean reading the game's own font to learn what its private code points draw —
        /// possible with what this repository already parses, and a piece of work in its own right.
        /// Whether it is worth doing is exactly what this line exists to find out.
        ///
        /// ⚠ A pictogram inside a sentence is not this: that text carries letters and goes through
        /// normally. Only a text of nothing else counts, and only a large share of them is a
        /// signal — a handful is an icon font behaving as icon fonts do.
        /// </summary>
        private static void NotePrivateUseShare(string text)
        {
            if (_privateUseReported) return;

            _textsSeenAtDoor++;
            if (TextNormalization.IsPrivateUseOnly(text)) _privateUseOnlyTexts++;

            // Enough to be a shape rather than a coincidence, and early enough to be read in a
            // log somebody pastes into an issue.
            const int Enough = 200;
            if (_textsSeenAtDoor < Enough) return;

            _privateUseReported = true;

            int percent = _privateUseOnlyTexts * 100 / _textsSeenAtDoor;
            if (percent < 50) return;

            LogWarning($"[Text] {percent}% of the first {Enough} texts this game showed are private-use "
                     + "code points only — its font very likely encodes its own alphabet there. Nothing of "
                     + "that is translatable as it stands: a private code point says which glyph to draw "
                     + "and not which character it is. Please report the game, this is worth measuring.");
        }

        private static void LogRuntimeEnvironment()
        {
            string Safe(Func<string> fn)
            {
                try { return fn() ?? "(null)"; }
                catch (Exception ex) { return $"(error: {ex.GetType().Name}: {ex.Message})"; }
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[Env] === Runtime environment ===");
            sb.AppendLine($"[Env]  Mod: UnityGameTranslator on {Safe(() => Adapter?.ModLoaderType ?? "(no adapter)")}");
            sb.AppendLine($"[Env]  Unity: version={Safe(() => UnityEngine.Application.unityVersion)}  platform={Safe(() => UnityEngine.Application.platform.ToString())}");
            sb.AppendLine($"[Env]  .NET: runtime={Safe(() => System.Environment.Version.ToString())}  desc={Safe(() => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription)}");
            sb.AppendLine($"[Env]  OS: {Safe(() => UnityEngine.SystemInfo.operatingSystem)}");
            sb.AppendLine($"[Env]  Device: {Safe(() => UnityEngine.SystemInfo.deviceModel)}  CPU: {Safe(() => UnityEngine.SystemInfo.processorType)} ×{Safe(() => UnityEngine.SystemInfo.processorCount.ToString())}");
            sb.AppendLine($"[Env]  RAM: {Safe(() => UnityEngine.SystemInfo.systemMemorySize.ToString())} MB system");
            sb.AppendLine($"[Env]  GPU: {Safe(() => UnityEngine.SystemInfo.graphicsDeviceName)}  VRAM={Safe(() => UnityEngine.SystemInfo.graphicsMemorySize.ToString())} MB  api={Safe(() => UnityEngine.SystemInfo.graphicsDeviceVersion)}");
            sb.AppendLine($"[Env]  maxTextureSize={Safe(() => UnityEngine.SystemInfo.maxTextureSize.ToString())}  supportsAlpha8={Safe(() => UnityEngine.SystemInfo.SupportsTextureFormat(UnityEngine.TextureFormat.Alpha8).ToString())}  supportsRGBA32={Safe(() => UnityEngine.SystemInfo.SupportsTextureFormat(UnityEngine.TextureFormat.RGBA32).ToString())}");
            sb.AppendLine($"[Env]  Culture: {Safe(() => System.Globalization.CultureInfo.CurrentCulture.Name)}  Encoding: {Safe(() => System.Text.Encoding.Default.WebName)}");

            // What a character IS — which texts are worth translating, which are ours coming back,
            // what a shaper makes of a syllable — is read from the mod's own Unicode tables, never
            // from this runtime's (TextShaping.UnicodeInfo): said so a log tells which Unicode.
            sb.AppendLine($"[Env]  Unicode tables: the mod's own, Unicode {TextShaping.ShapingTables.UnicodeVersion}");
            sb.Append("[Env] ============================");
            LogInfo(sb.ToString());
        }

        private static void LoadConfig()
        {
            if (!File.Exists(ConfigPath))
            {
                string defaultConfig = JsonConvert.SerializeObject(Config, Formatting.Indented);
                File.WriteAllText(ConfigPath, defaultConfig);
                Adapter.LogInfo("Created default config file");
                return;
            }

            try
            {
                string json = File.ReadAllText(ConfigPath);

                // Parse raw JSON for inspection BEFORE deserialization. The deserialization
                // step decrypts encrypted fields via [JsonConverter(typeof(EncryptedTokenConverter))],
                // so we lose visibility into what was on disk. We need the raw values to detect:
                //   - decryption failures (raw had value, in-memory becomes null)
                //   - legacy plaintext / unprefixed tokens that need re-encryption on next save
                //   - missing newly-introduced fields that should be materialized on disk
                JObject rawJson;
                try
                {
                    rawJson = JObject.Parse(json);
                }
                catch (Exception parseEx)
                {
                    // Malformed JSON: fall through to deserialization which will raise a clearer error
                    Adapter.LogWarning($"Config JSON is malformed for inspection ({parseEx.Message}); proceeding without raw inspection");
                    rawJson = new JObject();
                }

                Config = JsonConvert.DeserializeObject<ModConfig>(json) ?? new ModConfig();

                bool needsResave = false;

                // Inspect each encrypted-token field. The converter has already populated Config
                // with plaintext (or null on failure); the raw JSON tells us what was on disk.
                foreach (var fieldName in EncryptedTokenFieldNames)
                {
                    string rawValue = rawJson[fieldName]?.Value<string>();
                    if (string.IsNullOrEmpty(rawValue))
                    {
                        continue;
                    }

                    string inMemoryValue = GetTokenFieldValue(Config, fieldName);

                    if (string.IsNullOrEmpty(inMemoryValue))
                    {
                        // Decryption failed (machine identity changed, corrupted ciphertext, key algo bumped).
                        // Converter has already returned null; we resave to clear the bad ciphertext from disk.
                        Adapter.LogWarning($"Failed to decrypt {fieldName} - clearing it");
                        needsResave = true;
                    }
                    else if (TokenProtection.NeedsReEncryption(rawValue))
                    {
                        // Legacy plaintext (ugt_ prefix) or unprefixed token: in-memory holds it as-is,
                        // next save will wrap it with the ENCRYPTED: prefix via the converter.
                        LogDebug($"Migrated legacy/unencrypted {fieldName} to encrypted storage");
                        needsResave = true;
                    }
                }

                // Security: Invalidate API token if the issuing server URL changed (replay attack prevention).
                // Runs after the converter has decrypted the token; we compare against the URL stored at issue time.
                if (!string.IsNullOrEmpty(Config.api_token))
                {
                    string currentApiUrl = Config.api_base_url ?? PluginInfo.ApiBaseUrl;
                    // Normalized comparison: a trailing slash or case difference is the same
                    // server and must not wipe the token (false-positive invalidation)
                    if (!string.IsNullOrEmpty(Config.api_token_server) &&
                        !string.Equals(Config.api_token_server.TrimEnd('/'), currentApiUrl?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    {
                        Adapter.LogWarning($"[Security] API URL changed from {Sanitize.Url(Config.api_token_server)} to {Sanitize.Url(currentApiUrl)} - invalidating token to prevent replay attacks");
                        Config.api_token = null;
                        Config.api_user = null;
                        Config.api_token_server = null;
                        needsResave = true;
                    }
                }

                // Security: warn when the AI endpoint is a remote host over plain http —
                // the ai_api_key would travel unencrypted on the network. Loopback (Ollama,
                // LM Studio, etc.) is the normal local case and stays silent.
                if (Config.enable_ai && !string.IsNullOrEmpty(Config.ai_api_key) &&
                    Uri.TryCreate(Config.ai_url, UriKind.Absolute, out var aiUri) &&
                    aiUri.Scheme == Uri.UriSchemeHttp && !aiUri.IsLoopback)
                {
                    Adapter.LogWarning($"[Security] ai_url points to a remote server over plain http ({Sanitize.Url(Config.ai_url)}) - your AI API key is sent unencrypted. Use https for remote AI servers.");
                }

                // The two migrations of the sync block that need the raw json — the "check on
                // start" switch that became a frequency, and the frequency that became a rhythm
                // plus a stream switch. The rule is ModConfig.CompleteSyncFromRaw's, held by
                // spec/config's cases; here it only decides whether the file is written back.
                if (Config.CompleteSyncFromRaw(rawJson))
                {
                    LogDebug($"[Config] Sync settings migrated -> update_check_frequency={Config.sync.update_check_frequency}, "
                             + $"realtime_own_translation={Config.sync.realtime_own_translation}");
                    needsResave = true;
                }

                if (Config._configMigrated)
                {
                    LogDebug($"[Config] Migrated an older shape of the config (enable_ai={Config.enable_ai}, ai_url={Sanitize.Url(Config.ai_url)}, ai_model={Config.ai_model})");
                    needsResave = true;
                }

                // Materialize newly-introduced fields so users can see them in config.json on first load.
                // When a new ModConfig field is added, deserialization fills it with its default value
                // but the existing file does not contain the JSON property; saving once writes it.
                if (rawJson["max_text_detection_latency_seconds"] == null)
                {
                    needsResave = true;
                }

                if (needsResave)
                {
                    SaveConfig();
                }

                LogDebug($"Loaded config (enable_translations={Config.enable_translations}, backend={Config.translation_backend}, ai_url={Sanitize.Url(Config.ai_url)}, ai_model={Config.ai_model})");
            }
            catch (Exception e)
            {
                Adapter.LogError($"Failed to load config: {e}");
            }
        }

        /// <summary>
        /// Token-field accessor used by LoadConfig's raw-JSON inspection loop.
        /// Centralized to avoid drift if the field names change.
        /// </summary>
        private static string GetTokenFieldValue(ModConfig config, string fieldName)
        {
            switch (fieldName)
            {
                case "api_token":      return config.api_token;
                case "ai_api_key":     return config.ai_api_key;
                case "google_api_key": return config.google_api_key;
                case "deepl_api_key":  return config.deepl_api_key;
                case "proxy_password": return config.proxy_password;
                default:
                    Adapter?.LogWarning($"[Config] Unknown encrypted token field: {fieldName}");
                    return null;
            }
        }

        /// <summary>
        /// Drop the API session locally: forget the token, the account it belonged to and the
        /// server state derived from it. Used both by the Logout button and when the server
        /// refuses our token (revoked from the website, or deleted along with a ban) — in that
        /// case keeping a "signed in" account would only produce actions that silently fail.
        /// The caller refreshes the UI; translations and local work are untouched.
        /// </summary>
        /// <summary>
        /// Forget this account locally. The server is not told, and for a good reason at each of
        /// the two call sites: one has just been refused by it, the other calls
        /// <see cref="SignOut"/> instead.
        /// </summary>
        public static void ClearApiSession()
        {
            Config.api_token = null;
            Config.api_user = null;
            Config.api_token_server = null;
            SaveConfig();
            ApiClient.SetAuthToken(null);
            ServerState = null;
        }

        /// <summary>
        /// Signing out on purpose: hand the access back to the server, and forget it here.
        /// </summary>
        /// <remarks>
        /// 🔴 Local first, always. Signing out cannot be made to wait on a network call, or a site
        /// that is down would leave somebody signed in on a machine they are trying to leave.
        ///
        /// ⚠ Without this the access simply stays in the account's list for ever: nothing else ever
        /// removes it, since the site cannot tell a forgotten token from a quiet one. That is why
        /// the failure is reported rather than swallowed — the way out is to cut it from the
        /// account's own "Linked devices" screen.
        /// </remarks>
        /// <param name="serverAnswered">
        /// Called off the main thread with whether the server took the revocation.
        /// </param>
        public static void SignOut(Action<bool> serverAnswered = null)
        {
            string token = Config.api_token;

            ClearApiSession();

            if (string.IsNullOrEmpty(token))
            {
                serverAnswered?.Invoke(true);
                return;
            }

            Task.Run(async () =>
            {
                bool revoked = await ApiClient.RevokeToken(token);
                serverAnswered?.Invoke(revoked);
            });
        }

        public static void SaveConfig()
        {
            try
            {
                // Token fields with [JsonConverter(typeof(EncryptedTokenConverter))] are encrypted
                // on serialization automatically. No manual field-by-field copy is needed —
                // adding a new ModConfig field will be persisted on the next save without changing this method.
                string json = JsonConvert.SerializeObject(Config, Formatting.Indented);
                File.WriteAllText(ConfigPath, json);
                LogDebug("Config saved");

                // Settings saved can be the server's address, its key, a proxy: a held queue gets
                // one more try.
                TryBackendAgain();
            }
            catch (Exception e)
            {
                Adapter?.LogError($"Failed to save config: {e}");
            }
        }

        #endregion

        private static void LoadCache()
        {
            // Reset server state (will be populated by check-uuid if online). Kept aside first:
            // a reload that lands on the SAME lineage has learned nothing new about the server, and
            // dropping what we knew made the panel fall back to "Not shared yet" until the next
            // check-uuid answered — the translation appeared to leave the server and come back after
            // validating a comparison. Only a different UUID is genuinely unknown territory.
            var previousServerState = ServerState;
            string previousUuid = FileUuid;
            ServerState = null;

            // Re-derived from the file being loaded, like everything else here: a reload may land
            // on a file that states no language, and keeping the previous one would let a restored
            // backup inherit the languages of the file it replaced. The verdict goes with them —
            // a download that resolves the disagreement must not leave the old one standing.
            _languages.Reset();

            // Which characters each font has drawn is an account of THIS translation's texts.
            FontManager.Coverage.Clear();
            FontManager.ForgetCrossedDirections();

            // The mod's own interface lives in its own file and is read first: the game file below
            // may still carry interface lines (written before the split, or arrived with somebody
            // else's translation) and what happens to them depends on what this already holds.
            SaveModUiCacheIfDirty();
            LoadModUiCache();

            // 🔴 **Every section, emptied — because a section a file does not carry means "this
            // translation has none", never "keep the last one's".**
            //
            // Each branch that reads a section only runs when its key is present, so an absent
            // section left the PREVIOUS translation's answer in place, and the next save wrote it
            // into the file that never had it. Only the game settings were reset here; the other
            // five were not.
            //
            // ⚠ Observed on a real install (2026-09-08), and it is what a backup is for: a
            // Chinese→English translation restored over a Chinese→French one came back carrying the
            // French one's replacement image, its two exclusions and its variables. Its own backup
            // has none of the three. The image then showed on a translation nobody had put it in,
            // and an upload would have published all of it.
            //
            // ⚠ Fonts included, inventory and all: the file is the whole truth at load, and what a
            // font is called on this machine rebuilds itself as the game is played.
            //
            // ⚠ **The socle's list, not a copy of it.** These were six calls written out by hand,
            // beside six branches further down that read the same six keys by hand — so emptying
            // and reading could disagree, and a seventh section would have been in neither.
            foreach (string section in SettingsSections.All)
            {
                ApplySectionAtLoad(section, null);
            }
            // Both are written only when non-default, so their ABSENCE from the file means "clean".
            // Without resetting them here the parse below simply never assigns, and the in-memory
            // value survives the reload: after downloading the server's copy — which carries
            // neither key — the mod still claimed unsynced settings and local changes, with no way
            // for the user to clear it.
            MetadataDirty = false;
            // A fresh store: identity, stamps, ancestor — every field at its "absent" value, so
            // nothing of the previous file can survive into this one (the block below says why).
            _store = new TranslationStore(CachePath, LogDebug);

            // 🔴 **Who this translation IS, and what it has to do with the server — re-derived from
            // the file, never inherited from the one loaded before it.**
            //
            // Every block below is written only when it has something to say, so a file that says
            // nothing left the previous file's answer standing: the branches that read them simply
            // never ran. Somebody switching between translations in one session — restoring a
            // backup, downloading somebody else's to look at it, going back to their own — carried
            // one file's identity onto the next.
            //
            // ⚠ **Observed, not deduced** (2026-09-08, on a real install): a published English→French
            // translation, then a never-published English→Thai backup restored over it. The Thai
            // file came out of the mod carrying `_source: { hash: 57881c8a…, site_id: 12 }` — the
            // FRENCH translation's row and content hash — written to its own file on disk. From
            // then on the Thai content was compared against the French translation's server hash,
            // so the sync verdict disagreed permanently and nothing could settle it.
            //
            // ⚠ It only ever bit WITHIN a session: on a fresh launch these start empty, which is
            // why a file could look clean until the moment somebody switched.
            //
            // 🔴 FileUuid included, and it is the worst of them: a file with no `_uuid` — an old
            // one, or one edited by hand — kept the previous LINEAGE's identity and had it written
            // back, instead of the fresh one the block further down exists to give it.
            //
            // The fourth defect of this family (game settings, then _local_changes and
            // _metadata_dirty, then these). See analyse/plan-prealables-couches.md 6r: the shape
            // that ends the family is a record with a value for every field, where "the previous
            // one survives" stops being expressible — which is what the fresh TranslationStore
            // above now is: FileUuid, LastSyncedHash, LastMergedMainHash, SourceSiteId and the
            // four ForkedFrom* read through it and start null.

            TranslationFileUnreadable = false;
            TranslationFileTooNew = false;
            TranslationFileSetAside = null;

            if (!File.Exists(CachePath))
            {
                // Generate UUID for new translation file
                FileUuid = Guid.NewGuid().ToString();
                Adapter.LogInfo($"No cache file found, starting fresh with UUID: {FileUuid}");
                SaveCache(); // Save immediately to persist UUID
                LoadFailures();
                LoadHeads();
                return;
            }

            try
            {
                string json = File.ReadAllText(CachePath);
                // Normalize line endings to prevent key mismatches (Windows editors may add \r\n)
                json = json.Replace("\r\n", "\n");

                // ⚠ Emptied HERE and filled at the end, not built in place. The worker thread
                // reads this map while the file is being read, and it has always seen an empty one
                // during that window — leaving the previous translation visible instead would be a
                // change to a concurrency window nobody designed, in the method that already cost
                // data once.
                TranslationCache = new Dictionary<string, TranslationEntry>();
                // Fresh cache: allow own-UI labels that failed once to be submitted again.
                _queue.ForgetOwnUiSubmitted();

                // Parse as JObject to handle metadata — and the record of it (LoadedFile) at once:
                // a file that is not a translation file any more is set aside rather than lost.
                JObject parsed;
                LoadedFile file;
                try
                {
                    parsed = JObject.Parse(json);
                    file = LoadedFile.Read(parsed);
                }
                catch (Exception damaged) when (damaged is JsonException || damaged is FormatException
                                                || damaged is InvalidCastException || damaged is OverflowException)
                {
                    SetDamagedFileAside(damaged);
                    return;
                }

                // 🔴 **The whole file, read into a record with a value for every field** —
                // Engine/LoadedFile.cs, where each key's reading is held by cases. Then every
                // field assigned from it, unconditionally: a file that says nothing says "none",
                // and "the previous one survives" is no longer expressible. The reset above still
                // stands for the two paths that never get here: no file, and a file that could
                // not be read. (Read above, with the parse, so a damaged file is set aside.)

                int engineVersion = file.EngineVersion;

                // 🔴 **A newer UGT Mod's file is left exactly as it is** (2026-10-22). Read on, its
                // placeholders would be taken for text, and the next save would write it back as
                // this mod's format: the file damaged, and nothing said. The game runs as with no
                // file, and saving is refused while it is there (PrepareSave).
                if (!TranslationFormat.Reads(CurrentEngineVersion, TranslationFormat.OfFile(engineVersion)))
                {
                    TranslationFileTooNew = true;
                    TranslationCache = new Dictionary<string, TranslationEntry>();
                    _readback.ClearGame();
                    FileUuid = file.Uuid;
                    Adapter.LogWarning($"[LoadCache] translations.json is format {engineVersion}; this mod reads up to {CurrentEngineVersion}. "
                                       + "It is left untouched and not used. " + TranslationFormat.UpdateTheMod);
                    // Said in the corner notification (StatusOverlay, TranslationFileTooNew): this
                    // runs before any window exists, where a passing message would be lost.
                    return;
                }
                // Identity and stamps, every field, as the file states them.
                Store.TakeIdentity(file);
                // Kept only when the file says something: a file written with "auto" in it — an
                // older mod, or a hand edit — states nothing, and reading it as an answer would
                // let a mode outrank the server. LanguageState judges the value; absent is absent.
                if (file.SourceLanguage != null) _languages.StateSource(file.SourceLanguage);
                if (file.TargetLanguage != null) _languages.StateTarget(file.TargetLanguage);
                MetadataDirty = file.MetadataDirty;
                string savedSteamId = file.SavedSteamId;

                // ui_font described the MOD's interface from inside the GAME's file. Read once,
                // carried to the interface file by the migration below, never written back here.
                string strandedUiFont = file.StrandedUiFont;
                if (!string.IsNullOrEmpty(strandedUiFont)) cacheModified = true;

                // Every section the file carries, through the one door that also emptied them
                // above — the fonts' exception (inventory kept or not) is a named decision there.
                foreach (var section in file.Sections)
                {
                    ApplySectionAtLoad(section.Key, section.Value);

                    // What the section HOLDS once read, not what the file offered: an entry
                    // the owner refused (a rule with no pattern, an image with no sprite) is
                    // the kind of thing worth seeing in a log from a game we do not have.
                    if (DebugMode)
                    {
                        var held = BuildSettingsSection(section.Key);
                        var heldArray = held as JArray;
                        var heldObject = held as JObject;
                        int kept = heldArray != null ? heldArray.Count
                                 : heldObject != null ? heldObject.Count
                                 : 0;
                        LogDebug($"[LoadCache] {SettingsSections.Name(section.Key)}: {kept} kept");
                    }
                }

                var entriesRead = file.Entries;
                TranslationCache = entriesRead.Entries;
                // Interface lines found where they no longer belong — see the migration below.
                Dictionary<string, TranslationEntry> strandedModUi = entriesRead.StrandedModUi;

                // Generate UUID if not present
                if (string.IsNullOrEmpty(FileUuid))
                {
                    FileUuid = Guid.NewGuid().ToString();
                    cacheModified = true;
                    LogDebug($"Legacy cache file, generated UUID: {FileUuid}");
                }

                // Capture-order index: the counter is recomputed from the file and lines without
                // one are given one, deterministically — see TranslationFileEntries for why the
                // order has to be the key's and what it costs in sync (nothing).
                long nextIndex = entriesRead.AssignMissingIndices();
                if (entriesRead.Backfilled > 0)
                    LogDebug($"[LoadCache] Backfilled capture-order index on {entriesRead.Backfilled} entries");

                // Everything reading could change about what this file should hold, taken up once:
                // a legacy shape, a key normalised, an interface line taken out, an index filled in.
                if (entriesRead.NeedsRewrite) cacheModified = true;

                lock (lockObj)
                {
                    nextTranslationIndex = nextIndex;
                }

                // Update _game.steam_id if we detected one but file didn't have it
                if (CurrentGame != null && !string.IsNullOrEmpty(CurrentGame.steam_id))
                {
                    if (string.IsNullOrEmpty(savedSteamId) || savedSteamId != CurrentGame.steam_id)
                    {
                        cacheModified = true;
                        LogDebug($"[LoadCache] Detected steam_id ({CurrentGame.steam_id}) differs from saved ({savedSteamId ?? "null"}), will update file");
                    }
                }

                // Load ancestor cache if exists (for 3-way merge support)
                LoadAncestorCache();

                // The lines the AI gave up on, beside the file: reconciled against what was just
                // read, and kept off the queue.
                LoadFailures();

                // Where this game resumes a reveal part-way, beside the file (TextRouter.Heads).
                LoadHeads();

                // ── The interface lines this file was still carrying ──────────────────
                // The rule is ModUiMigration.Decide — pure, and checked there rather than here.
                //
                // ⚠ **No backup is taken, and that is a decision rather than an omission.** This
                // rewrites translations.json without lines it used to hold, which normally calls
                // for one — but nothing here can be lost: a line that is kept is written to the
                // interface file BELOW, before the game's file is next saved, and a line that is
                // dropped is one the published copy still holds, one the interface file already
                // has, or one with nothing in it. The remaining case — a published line whose
                // server row later disappears — costs one pass of the translator on the mod's own
                // menus, never a word of somebody's work.
                //
                // ⚠ **Runs BEFORE the file adopts a language below, and the order is the fix.** The
                // language it compares must be the one the FILE stated, never one derived from the
                // configuration: a translations.json restored from a Thai-era backup while the
                // machine is set to French would otherwise be read as French and its Thai labels
                // declared a match. That is precisely how 28 of them landed in a French interface.
                AdoptStrandedInterfaceLines(strandedModUi, TranslationFiles.Name);

                // ── The language this file states about itself ────────────────────────
                SettleLanguagesFromFile();

                // 🔴 **The interface file is per LANGUAGE, and until here we did not know which
                // one.** It is read at the top of this method because the migration below needs to
                // know what it already holds — but at that point the target language is still the
                // PREVIOUS translation's, so a reload that changes language put the wrong one in
                // place: the French interface stayed loaded on an English translation, and the
                // English one stayed set aside where it could not be found.
                //
                // ⚠ Asked again rather than moved: both readings are needed, and only the second
                // one can be right about the language.
                if (!ModUiStore.SameLanguage(_modUiLoadedFor, Config?.GetTargetLanguage()))
                {
                    LogDebug($"[ModUI] The file settled on {Config?.GetTargetLanguage() ?? "no language"}; "
                             + $"the interface was read for {_modUiLoadedFor ?? "no language"}");
                    SaveModUiCacheIfDirty();
                    LoadModUiCache();
                }

                // Same move for the font that interface asked for: it described the MOD from
                // inside the GAME's file. Taken over only when nothing local already answers,
                // and never taken from a file that came from the server.
                if (!string.IsNullOrEmpty(strandedUiFont)
                    && string.IsNullOrEmpty(ModUiFont)
                    && string.IsNullOrEmpty(Config?.interface_font)
                    && AncestorCache.Count == 0)
                {
                    _modUi.AdoptFont(strandedUiFont);
                    InvalidateInterfaceFontAvailability();
                    Adapter.LogInfo($"[ModUI] Interface font '{strandedUiFont}' moved out of translations.json.");
                }

                // Migrate old placeholder format [vN] → [!v*N] if needed
                if (engineVersion < CurrentEngineVersion)
                {
                    int migrated = MigratePlaceholderFormat(TranslationCache);
                    if (migrated > 0)
                    {
                        LogDebug($"[LoadCache] Migrated {migrated} entries from [vN] to [!v*N] format (v{engineVersion} → v{CurrentEngineVersion})");
                        cacheModified = true; // Will trigger save
                    }
                }

                // Recalculate LocalChangesCount based on actual differences (always, even if no ancestor)
                int claimedByTheFile = LocalChangesCount;
                RecalculateLocalChanges();

                // ⚠ And when the file was wrong, mark it to be rewritten. Recounting at save time
                // stops the number going stale from here on, but it repairs nothing already on
                // disk: a file left claiming published changes would go on claiming them until
                // something else happened to trigger a save, which for a finished translation could
                // be never. Anything reading it from outside — the installer's list, for one — would
                // keep showing work waiting to be shared that was shared long ago.
                //
                // Measured on a real game before this existed: 6334 lines, ancestor identical, no
                // deletions, and the file said one change was unpublished.
                if (claimedByTheFile != LocalChangesCount)
                {
                    cacheModified = true;
                    LogDebug($"[LoadCache] The file claimed {claimedByTheFile} local change(s) and "
                             + $"there are {LocalChangesCount}; it will be rewritten.");
                }

                // Build reverse cache: all translated values (NORMALIZED for comparison)
                // Values must be normalized the same way as incoming text in TranslateTextWithTracking
                // ALSO trim trailing whitespace/newlines because TMP often strips them when displaying
                _readback.ClearGame();
                // 🔴 What the sentences that cite a term SHOW is worked out here, once, BEFORE the reverse
                // index is built from it: our own output coming back is the shown text, never the marker.
                Links.Rebuild(TranslationCache);
                RememberTerms();
                // The indexes of the ways the game shows a line other than the file writes it, made here with the
                // file rather than at the first text asked on the screen.
                UseTheListsOfTheFile(rebuild: false);
                foreach (var kv in TranslationCache)
                    IndexTranslatedValue(kv.Key, kv.Value.ShownOrValue, ownUi: false);
                // The interface's, into ITS OWN index — never the game's. LoadModUiCache fills it
                // too; doing it again here is free and keeps a reload of the game's file from
                // leaving the interface unrecognisable to itself.
                foreach (var kv in ModUiCache)
                    IndexTranslatedValue(kv.Key, kv.Value.Value, ownUi: true);

                BuildPatternEntries();
                // Same lineage as before the reload: keep what we already knew about the server
                // instead of claiming the translation isn't shared until check-uuid answers again.
                // The hash it carries may be stale, which is harmless — sync detection re-reads it
                // from the next check — whereas a null reads as "never uploaded".
                if (previousServerState != null && !string.IsNullOrEmpty(previousUuid)
                    && string.Equals(previousUuid, FileUuid, StringComparison.OrdinalIgnoreCase))
                {
                    ServerState = previousServerState;
                }

                // Asked once the server state is back in place: a reload lands on a file that may
                // agree with the lineage where the previous one did not, or the reverse.
                NoteLanguageConflict();

                // Audit: NAME any entry carrying presentation forms. The write doors refuse them
                // now, but a file polluted before those doors existed (it happened once) would
                // otherwise sit silent — and its entries re-apply at every startup. This is how
                // such lines are identified for cleaning.
                // Every one of them, not the first five: the point is to find the lines to clean.
                int shapedKeys = 0, shapedValues = 0;
                foreach (var kvp in TranslationCache)
                {
                    bool badKey = TextShaping.RtlText.ContainsPresentationForms(kvp.Key);
                    bool badValue = kvp.Value?.Value != null && TextShaping.RtlText.ContainsPresentationForms(kvp.Value.Value);
                    if (badKey) shapedKeys++;
                    if (badValue) shapedValues++;
                    if (badKey || badValue)
                    {
                        string k = kvp.Key.Length > 40 ? kvp.Key.Substring(0, 40) + "…" : kvp.Key;
                        Adapter.LogWarning($"[Cache audit] Presentation forms in {(badKey ? "KEY" : "value")}: '{k}' — display output saved as data; remove or re-enter this line (see issue #24).");
                    }
                }
                if (shapedKeys + shapedValues > 0)
                    Adapter.LogWarning($"[Cache audit] {shapedKeys} shaped key(s), {shapedValues} shaped value(s) in translations.json — these should not exist and will not sync cleanly.");

                // What the migration above took is on disk before anything else runs: the next
                // save of translations.json writes it without those lines, and a crash between
                // the two would otherwise lose them for good.
                SaveModUiCacheIfDirty();

                Adapter.LogInfo($"Loaded {TranslationCache.Count} cached translations, {_readback.TargetCount(false)} reverse entries, {_readback.ReadbackCount(false)} decoration-insensitive, UUID: {FileUuid}");
            }
            catch (Exception e)
            {
                // 🔴 **Left as it is, and never written over** (2026-10-22). The cache runs empty
                // beside the file, and the first line translated used to be saved over it: a whole
                // translation lost, silently. The file is protected (TranslationFileProtected) and the
                // corner notification says it; a file whose CONTENT is damaged is set aside instead.
                Adapter.LogError($"Failed to load cache: {e.Message}. translations.json is left as it is and nothing is saved over it.");
                TranslationFileUnreadable = true;
                TranslationCache = new Dictionary<string, TranslationEntry>();

                // ⚠ The reverse indexes with it. They are built from the cache in the success path
                // and answer "have we already written this line"; kept beside an EMPTY cache they
                // go on answering about a file that could not be read.
                _readback.ClearGame();

                // Fresh cache: allow own-UI labels that failed once to be submitted again.
                _queue.ForgetOwnUiSubmitted();
                FileUuid = Guid.NewGuid().ToString();
                lock (lockObj)
                {
                    nextTranslationIndex = 1;
                }
            }
        }

        /// <summary>
        /// A translation file that is not one any more — damaged JSON, a value of the wrong kind — is
        /// renamed beside itself (<c>translations.json.damaged-&lt;date&gt;</c>) and a new file is
        /// started, as with no file at all.
        ///
        /// 🔴 **Set aside, not read past** (user, 2026-10-22). The mod used to run on an empty cache
        /// and save the first line it translated over the damaged file, which was then gone. Set
        /// aside, the work is still there to repair by hand, and the game goes on being translated.
        /// When even the renaming fails, the file is left in place and protected.
        /// </summary>
        private static void SetDamagedFileAside(Exception damaged)
        {
            string aside = DamagedFiles.SetAside(CachePath, DateTime.Now, out string moveError);
            if (aside == null)
            {
                Adapter.LogError($"[LoadCache] translations.json could not be read ({damaged.Message}) nor set aside ({moveError}). "
                                 + "It is left as it is and nothing is saved over it.");
                TranslationFileUnreadable = true;
                TranslationCache = new Dictionary<string, TranslationEntry>();
                _readback.ClearGame();
                _queue.ForgetOwnUiSubmitted();
                FileUuid = Guid.NewGuid().ToString();
                lock (lockObj) { nextTranslationIndex = 1; }
                return;
            }

            Adapter.LogWarning($"[LoadCache] translations.json could not be read ({damaged.Message}). "
                               + $"It was set aside as {Path.GetFileName(aside)} and a new translation file was started.");
            // The road of a game with no file: a fresh file, a fresh identity.
            LoadCache();
            TranslationFileSetAside = Path.GetFileName(aside);
        }

        private static void LoadAncestorCache()
        {
            try
            {
                Store.LoadAncestor();
                AncestorSettings = SettingsFromSections(Store.AncestorSettings);
            }
            catch (Exception ae)
            {
                Adapter.LogWarning($"Failed to load ancestor cache: {ae.Message}");
                AncestorSettings = null;
            }
        }

        #region The mod's own interface — modui-translate.json

        /// <summary>
        /// The file itself — reading, writing and setting aside live in <see cref="ModUiStore"/>,
        /// which knows nothing of Unity and can therefore be replayed by the checks project.
        ///
        /// 🔴 **That is not tidiness, it is where the data loss was.** The rules about which line
        /// goes where were pure and checkable from the start; what went wrong was a right rule
        /// firing at the wrong MOMENT, and a moment only exists in a sequence. See
        /// tests/UnityGameTranslator.Core.Checks/ModUiStoreChecks.cs.
        /// </summary>
        private static readonly ModUiStore _modUi = new ModUiStore();

        /// <summary>
        /// The language the interface file holds, as it says itself (`_target_language`).
        ///
        /// ⚠ The FILE is the authority, never its name: the name carries a slug that does not
        /// round-trip for the handful of languages the catalogue has no code for.
        /// </summary>
        public static string ModUiLanguage => _modUi.Language;

        /// <summary>
        /// Font the interface file asks to be rendered with (`_settings.ui_font`).
        ///
        /// 🔴 **It moved out of translations.json, where it was a mod setting inside the game's
        /// file.** It travels here so that copying this one file to another game brings the font
        /// that makes it readable with it. <see cref="ModConfig.interface_font"/> still wins: a
        /// local choice beats what a file asks for.
        /// </summary>
        public static string ModUiFont => _modUi.Font;

        /// <summary>True once the interface file holds something to show.</summary>
        public static bool ModUiHasLines => ModUiCache.Count > 0;

        /// <summary>
        /// Read the interface file for the language this game is being played in.
        ///
        /// 🔴 **A file in another language is put away, never overwritten and never used.** An
        /// interface translated into French is noise in a Korean game, and deleting it would throw
        /// away a pass of the translator for somebody trying a language for an evening. Coming back
        /// to that language finds the file again, because the set-aside name is derived from the
        /// language and not remembered anywhere.
        /// </summary>
        // Which target language the interface store was last read for. The file it reads is per
        // language, and inside LoadCache the answer changes halfway through — see the second call.
        private static string _modUiLoadedFor;

        private static void LoadModUiCache()
        {
            _modUi.Info = m => Adapter?.LogInfo(m);
            _modUi.Warn = m => Adapter?.LogWarning(m);

            _modUiLoadedFor = Config?.GetTargetLanguage();
            _modUi.Load(ModFolder, _modUiLoadedFor);
            ModUiCache = _modUi.Entries;

            // Rebuilt from what was just read, exactly as LoadCache does for the game's: a language
            // set aside leaves its translations in here otherwise, answering about a file they left.
            _readback.ClearOwnUi();
            _queue.ForgetOwnUiSubmitted();

            // Its translated forms go into the INTERFACE's reverse index — its own, never the
            // game's. It is the anti-loop device that stops one of our labels, read back from a
            // component, being learnt as a new source; it has no business answering about the
            // game's text, whose register is not this tool's.
            foreach (var kvp in ModUiCache)
                IndexTranslatedValue(kvp.Key, kvp.Value.Value, ownUi: true);

            InvalidateInterfaceFontAvailability();

            if (ModUiCache.Count > 0)
            {
                Adapter?.LogInfo($"[ModUI] Loaded {ModUiCache.Count} interface line(s)"
                    + (string.IsNullOrEmpty(ModUiLanguage) ? "" : $" in {ModUiLanguage}")
                    + (string.IsNullOrEmpty(ModUiFont) ? "" : $", font {ModUiFont}"));
            }
        }

        /// <summary>Write the interface file. See <see cref="ModUiStore.Save"/>.</summary>
        public static void SaveModUiCache()
        {
            lock (lockObj)
            {
                if (_modUi.Save(ModFolder, Config?.GetTargetLanguage(), EffectiveInterfaceFont)
                    && DebugMode)
                {
                    Adapter?.LogInfo($"[ModUI] Saved {ModUiCache.Count} interface line(s)");
                }
            }
        }

        /// <summary>
        /// The interface font applied in Options: the local choice, and the font the interface file
        /// asks for, moved together — otherwise (None) applied leaves the file's font in force
        /// (<see cref="EffectiveInterfaceFont"/>), and the picker shows it back with Apply (1) pending.
        /// </summary>
        public static void SetInterfaceFont(string font)
        {
            if (string.IsNullOrEmpty(font)) font = null;
            Config.interface_font = font;
            lock (lockObj)
            {
                _modUi.FollowFont(font);
            }
            SaveModUiCacheIfDirty();
        }

        /// <summary>Write it only if the file does not already hold what we have.</summary>
        public static void SaveModUiCacheIfDirty()
        {
            lock (lockObj)
            {
                _modUi.SaveIfDirty(ModFolder, Config?.GetTargetLanguage(), EffectiveInterfaceFont);
            }
        }

        /// <summary>Something changed in the interface that the file does not yet hold.</summary>
        private static bool modUiCacheModified
        {
            get { return _modUi.Modified; }
            set { _modUi.Modified = value; }
        }

        // 🔴 **Where an interface line arriving from the network is stopped, and why there is no
        // function here for it.** Two doors, each already the only way through:
        //
        //  · <see cref="TranslationMerger.MergeWithTags"/> never emits one, so nothing a download,
        //    a Main merge or the browser editor brings back can reach TranslationCache;
        //  · <see cref="LoadCache"/> takes any left in the file on disk and asks
        //    <see cref="ModUiMigration.Decide"/> what to do with it.
        //
        // A third helper doing the same work in a third place would be exactly the parallel path
        // this split exists to remove — and the one nobody would remember to call.

        #endregion

        /// <summary>
        /// Reload the cache from disk. Call this after downloading a translation
        /// to apply it immediately without requiring a game restart.
        /// </summary>
        public static void ReloadCache(TranslationReload what)
        {
            LogDebug("[TranslatorCore] Reloading cache from disk...");

            // Snapshot the outgoing cache first: any text still displayed with an
            // old translation after the reload can then be recognized and refreshed
            // instead of being queued for AI (which would cache the old translated
            // text as a key)
            BuildStaleTranslationSnapshot();

            // 🔴 **What the fonts say NOW, because loading is about to overwrite it in silence.**
            // Replacing a font on a live component is a TRANSITION — take the old one off these
            // components, put the new one on — and the only code that performs it is
            // FontManager.UpdateFontSettings, which acts on the difference between what the map
            // holds and what it is being told. A load replaces the map wholesale, so by the time
            // anybody could ask, the difference is gone and nothing ever runs.
            var fontsBefore = new Dictionary<string, FontSettings>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in FontSettingsMap)
            {
                fontsBefore[kvp.Key] = new FontSettings
                {
                    enabled = kvp.Value.enabled,
                    fallback = kvp.Value.fallback,
                    type = kvp.Value.type,
                };
            }

            // The rules as they stood: a file carrying other rules has every component to decide
            // again against them (ReapplyFontSettings).
            string rulesBefore = BuildFontOverridesSection()?.ToString(Newtonsoft.Json.Formatting.None);

            // Restore all displayed text to originals BEFORE loading new cache,
            // so the scanner doesn't see stale translated text from the old JSON
            // and try to re-translate it
            TranslatorScanner.RestoreAllOriginals();

            // 🔴 **What was queued was queued for the file being replaced.** Every one of those
            // texts was read from a component whose text has just been put back, and would be
            // filed into the translation now loaded — in the previous one's target language, and
            // counted as a local change nobody made. They cost nothing to lose: the scanner sees
            // the same components again on its next pass and asks for whatever the new file does
            // not already answer.
            //
            // ⚠ This settles what has not left yet. What has is settled by the generation the
            // queue stamps on each item — see QueuedText.Generation.
            ClearQueue();

            LoadCache();

            // 🔴 **Every section at once, because that is what a reload is.** The file just read
            // carries its own fonts, rules, images and settings, and what depends on them has to be
            // dropped exactly as it is when one of them is replaced from a screen — this used to
            // clear the text caches alone, so a restored translation kept the previous one's font.
            //
            // ⚠ Through InvalidateForSections and not AfterSettingsSectionsChanged: the second one
            // also records that this install changed something, which a reload has not.
            InvalidateForSections(SettingsSections.All, out _);
            ReapplyFontSettings(fontsBefore,
                rulesMoved: !string.Equals(rulesBefore, BuildFontOverridesSection()?.ToString(Newtonsoft.Json.Formatting.None), StringComparison.Ordinal));

            // What is on screen still describes the file that was there a moment ago. Said HERE
            // and not by the callers: it was one of five, and the four that forgot included
            // putting a backup back.
            Host?.TranslationReloaded(what);
        }

        /// <summary>
        /// Walk the fonts from what they were to what the file just read says, through the one door
        /// that knows how to change a font on components already showing text.
        ///
        /// 🔴 **Why the transition has to be replayed rather than simply applied.**
        /// <see cref="FontManager.UpdateFontSettings"/> takes the OLD replacement off the components
        /// wearing it before putting the new one on, and it works out what to take off from the map
        /// it is about to change. A load overwrites that map first, so the door sees no change and
        /// does nothing at all — the components keep wearing what the previous translation asked
        /// for, for the rest of the session.
        ///
        /// ⚠ Observed on a real install (2026-09-08): a French translation replacing Alatsi with
        /// Birch Std on 171 components, then a Thai one restored over it asking for Tahoma. The log
        /// shows its fonts section loaded and then nothing whatsoever; the game stayed on Birch Std
        /// until the fallback was toggled by hand in the Fonts tab, which goes through this door.
        ///
        /// ⚠ **A font the new file does not mention is a font with no replacement**, not a font to
        /// leave alone: its components are wearing something the translation now on disk never
        /// asked for. Its detected type is carried over — the other player may simply never have
        /// met that font.
        /// </summary>
        /// <param name="rulesMoved">The file just read carries other font rules than the one it replaced.</param>
        private static void ReapplyFontSettings(Dictionary<string, FontSettings> before, bool rulesMoved)
        {
            if (before == null) return;

            var names = new HashSet<string>(before.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var name in FontSettingsMap.Keys) names.Add(name);

            // 🔴 **One global pass for the whole file, and NO save at all** (2026-09-20). The door
            // used to make a full pass and rewrite translations.json per font: a translation
            // touching several fonts paid both that many times, and the save wrote back the very
            // file this reload had just read. What is per font — RefreshForFont, inside the door —
            // stays, since the global pass cannot re-apply a font on an already-translated
            // component (issue #21).
            bool anyFontMoved = false;

            foreach (var name in names)
            {
                FontSettings was;
                if (!before.TryGetValue(name, out was)) was = null;

                FontSettings now;
                if (!FontSettingsMap.TryGetValue(name, out now)) now = null;

                bool wasEnabled = was == null || was.enabled;
                string wasFallback = was?.fallback;
                bool nowEnabled = now == null || now.enabled;
                string nowFallback = now?.fallback;

                if (wasEnabled == nowEnabled
                    && string.Equals(wasFallback, nowFallback, StringComparison.Ordinal))
                    continue;

                // The door reads the map to know what to undo, so it has to find the old answer
                // there — the load has already put the new one in its place.
                if (now == null)
                {
                    now = new FontSettings { type = was?.type ?? "Unknown" };
                    FontSettingsMap[name] = now;
                }
                now.enabled = wasEnabled;
                now.fallback = wasFallback;

                FontManager.UpdateFontSettings(name, nowEnabled, nowFallback, settleNow: false);
                anyFontMoved = true;
            }

            // Only when something actually moved: a reload whose fonts are the ones already in
            // place has nothing to redraw, and this pass is the expensive one. Rules that moved are
            // taken by every component during it, not at each one's next text write.
            if (anyFontMoved || rulesMoved) TranslatorScanner.SpreadRefreshAllText(reapplyAllScales: true, rulesChanged: rulesMoved);
        }

        // ── Upstream ancestor (branches only) ────────────────────────────────
        // The Main as it stood at the last merge from it. SEPARATE from
        // AncestorCache on purpose: that one is this translation's own last synced
        // state, and feeding it to a Main→branch merge would make every key the
        // branch owns (present locally and in its ancestor, absent from the Main)
        // look like a remote deletion. See analyse/main-to-branch-sync.md §2.

        private static string MainAncestorPath => TranslationFiles.MainAncestorOf(CachePath);

        /// <summary>The Main as last merged from (TranslationStore.ReadMainAncestor); empty when there is none, or none readable.</summary>
        public static Dictionary<string, TranslationEntry> LoadMainAncestor()
        {
            try
            {
                var result = Store.ReadMainAncestor();
                LogDebug($"Loaded {result.Count} upstream ancestor entries");
                return result;
            }
            catch (Exception e)
            {
                // Unreadable: an empty ancestor is safe, a wrong one is not
                Adapter.LogWarning($"Failed to load upstream ancestor ({e.Message}) - merging additively");
                return new Dictionary<string, TranslationEntry>();
            }
        }

        /// <summary>
        /// The online settings this translation can be put back to, or null when there are none
        /// to go back to.
        ///
        /// Exists because declining a replacement — or simply configuring things locally — leaves
        /// no way back: the player has settings that no longer match the version everyone else
        /// downloads, and nothing in the mod could tell them so, let alone undo it.
        ///
        /// Deliberately stateless: it does not remember that a download was declined, it COMPARES
        /// what we hold with what the online side holds. So it stays right across restarts, and
        /// after the player changes their mind twice.
        ///
        /// Source order matters. A branch answers to its Main, so the Main's settings win when we
        /// have them; otherwise the reference is our own last synced version. Null when neither
        /// exists — a purely local translation has no online settings to restore, and ancestors
        /// written before settings were stored carry none (nothing to offer, and inventing one
        /// would be worse).
        /// </summary>
        public static SettingsReference GetOnlineSettingsReference()
        {
            var ours = TranslationSettings.FromCurrentState();

            var mainSettings = LoadMainAncestorSettings();
            if (mainSettings != null)
            {
                string who = ServerState != null && !string.IsNullOrEmpty(ServerState.Uploader)
                    ? "@" + ServerState.Uploader + "'s version"
                    : "the original translation";
                return SettingsReference.Build(mainSettings, who, ours);
            }

            if (AncestorSettings != null)
            {
                return SettingsReference.Build(AncestorSettings, "your published version", ours);
            }

            return null;
        }

        /// <summary>
        /// The Main's settings as last merged from. Same rule as AncestorSettings: null means "no
        /// common baseline", which makes the next sync ask rather than guess.
        /// </summary>
        public static TranslationSettings LoadMainAncestorSettings()
        {
            try
            {
                return SettingsFromSections(Store.ReadMainAncestorSettings());
            }
            catch (Exception e)
            {
                Adapter.LogWarning($"Failed to read upstream ancestor settings: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Remember the Main exactly as it was merged, so the NEXT merge can tell
        /// what upstream changed instead of asking about everything again. The moment is the
        /// store's (TranslationStore.NoteMainMerged); this only logs what it could not write.
        /// </summary>
        public static void SaveMainAncestor(Dictionary<string, TranslationEntry> mainContent, string mainHash,
            TranslationSettings mainSettings = null)
        {
            try
            {
                Store.NoteMainMerged(mainContent, mainHash, SectionsOf(mainSettings));
            }
            catch (Exception e)
            {
                Adapter.LogWarning($"Failed to save upstream ancestor: {e.Message}");
            }
        }

        /// <summary>
        /// After a download or an upload: the cache IS what the server holds, so it becomes the
        /// ancestor and nothing is left to publish (TranslationStore.NoteSynced). Callers set
        /// LastSyncedHash and SourceSiteId first, then this, then SaveCache — the ancestor moves
        /// before the file is written, because the count in the file is measured against it.
        /// </summary>
        public static void SaveAncestorCache()
        {
            try
            {
                AncestorSettings = TranslationSettings.FromCurrentState();
                Store.NoteSynced(null, null, TranslationCache, SectionsOf(AncestorSettings));
            }
            catch (Exception e)
            {
                Adapter.LogWarning($"Failed to save ancestor cache: {e.Message}");
            }
        }

        /// <summary>
        /// After a merge: the PUBLISHED lines become the ancestor, never the merged ones, and the
        /// count becomes what the cache has that the published version does not
        /// (TranslationStore.NoteMerged). The published settings go with it only when actually
        /// seen: an invented baseline is worse than none.
        /// </summary>
        public static void SaveAncestorFromRemote(Dictionary<string, TranslationEntry> remoteTranslations,
            TranslationSettings remoteSettings = null)
        {
            try
            {
                AncestorSettings = remoteSettings;
                Store.NoteMerged(null, remoteTranslations, SectionsOf(remoteSettings), TranslationCache);
            }
            catch (Exception e)
            {
                Adapter.LogWarning($"Failed to save ancestor from remote: {e.Message}");
            }
        }

        /// <summary>
        /// The content is exactly what the site holds, while this file's bookkeeping says otherwise
        /// — settle the bookkeeping: the published content becomes the ancestor, the site's hash
        /// the one last synced, and nothing is left to publish.
        ///
        /// 🔴 **Reconciled from the state, because a moment was missed.** A publication or a
        /// download that did not stamp the file (the Manager's publish, before 2026-09-25) leaves
        /// an ancestor from before it. The verdict compares content and says "Up to date"; the
        /// counter measured against the stale ancestor said "14 local changes to upload", and the
        /// corner notification, which reads the counter, offered Update while the main panel beside
        /// it greyed Update. Two screens, one fact, two answers — nothing but this can make them
        /// agree, because both are right about what they read.
        ///
        /// ⚠ **The published content, not the cache alone.** The hash counts, as present, the
        /// interface lines the published copy still carries and the ancestor holds
        /// (ModUiMigration.StillCountsAsPublished). The new ancestor keeps them, or the very next
        /// hash would differ from the site's and the verdict would turn to "Upload".
        ///
        /// ⚠ **Lines only.** The settings baseline is left as it stands: the content hash says
        /// nothing about the settings, so it cannot vouch that they were published too.
        /// </summary>
        /// <returns>True when something was settled.</returns>
        public static bool SettleWhenContentIsPublished(string serverHash, string localHash)
        {
            if (string.IsNullOrEmpty(serverHash)
                || !string.Equals(serverHash, localHash, StringComparison.OrdinalIgnoreCase))
                return false;

            if (LocalChangesCount == 0
                && string.Equals(LastSyncedHash, serverHash, StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                var published = new Dictionary<string, TranslationEntry>(TranslationCache);
                foreach (var kvp in AncestorCache)
                {
                    if (!ModUiMigration.StillCountsAsPublished(kvp.Value?.Tag, TranslationCache.ContainsKey(kvp.Key)))
                        continue;
                    published[kvp.Key] = kvp.Value;
                }

                int before = LocalChangesCount;
                LastSyncedHash = serverHash;
                Store.NoteSynced(serverHash, null, published, SectionsOf(AncestorSettings));
                cacheModified = true;

                Adapter?.LogInfo($"[Sync] This file holds exactly the published version: its record "
                                 + $"was behind ({before} change(s) counted against an older ancestor) — settled.");
                return true;
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[Sync] Could not settle the record of a file already published: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// Migrate old placeholder format [vN] to new format [!v*N] in all cache entries.
        /// Returns the number of entries migrated.
        /// </summary>
        private static int MigratePlaceholderFormat(Dictionary<string, TranslationEntry> cache)
        {
            var oldPattern = new Regex(@"\[v(\d+)\]");
            var toMigrate = new List<KeyValuePair<string, TranslationEntry>>();

            foreach (var kv in cache)
            {
                bool keyHasOld = oldPattern.IsMatch(kv.Key);
                bool valHasOld = kv.Value?.Value != null && oldPattern.IsMatch(kv.Value.Value);
                if (keyHasOld || valHasOld)
                    toMigrate.Add(kv);
            }

            foreach (var kv in toMigrate)
            {
                string newKey = oldPattern.Replace(kv.Key, "[!v*$1]");
                string newVal = kv.Value?.Value != null ? oldPattern.Replace(kv.Value.Value, "[!v*$1]") : kv.Value?.Value;

                // Remove old key if it changed
                if (newKey != kv.Key)
                    cache.Remove(kv.Key);

                // A copy, so whatever else the line holds goes with it (fields of the format 2).
                var migrated = kv.Value.Clone();
                migrated.Value = newVal;
                cache[newKey] = migrated;
            }

            return toMigrate.Count;
        }

        /// <summary>Counted against the ancestor, never trusted — TranslationStore.Recount.</summary>
        public static void RecalculateLocalChanges()
        {
            // Whoever recounts has just changed the content, or is about to write it (PrepareSave).
            ContentChanged();
            Store.Recount(TranslationCache);
        }

        /// <summary>
        /// Take somebody else's translation apart, by exactly the rules this mod's own file is read
        /// by — see <see cref="TranslationFileEntries"/>.
        ///
        /// 🔴 **It used to have rules of its own, and that was a regression rather than a choice.**
        /// The line-ending fix of 2025-12-30 was applied to both sides; the remote half lived inline
        /// in the caller, on the string-based reader it used then, and went with it when that reader
        /// was rightly deleted on 2026-07-28. From then on a downloaded key kept its CRLF while the
        /// local cache and the ancestor had theirs collapsed — so a three-way merge read one key as
        /// deleted locally and added remotely, both at once.
        ///
        /// ⚠ And normalising the keys is what MAKES two of them collide, so the collision rule
        /// (a person's line over a review's over a model's) has to arrive with it or the fix opens
        /// the hole it closes. Both come from reading the file the one way it is read.
        ///
        /// ⚠ **The interface lines it finds are put BACK, on purpose.** They have exactly one
        /// door — <see cref="TranslationMerger.MergeWithTags"/>, which drops them from the result
        /// whichever side they came from — and the note above ReloadCache says why there must not
        /// be a second: a suppression here would pre-empt that door silently and make its own
        /// count of what it dropped read zero. What this method owes the merge is the file as it
        /// stands; what to keep is the merge's to decide.
        /// </summary>
        /// <param name="jsonContent">Raw JSON string from file or API</param>
        public static Dictionary<string, TranslationEntry> ParseTranslationsFromJson(string jsonContent)
        {
            try
            {
                // The file's own line endings first; the keys and values inside are normalized by
                // the reader, which is where that rule belongs.
                var read = TranslationFileEntries.ReadAll(
                    JObject.Parse(jsonContent.Replace("\r\n", "\n")));

                if (read.StrandedModUi != null)
                {
                    foreach (var line in read.StrandedModUi) read.Entries[line.Key] = line.Value;
                }

                return read.Entries;
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"Failed to parse translations from JSON: {e.Message}");
                return new Dictionary<string, TranslationEntry>();
            }
        }

        /// <summary>
        /// Interface lines found in the game translation ON DISK, sent where they belong.
        ///
        /// 🔴 **Only ever this file, and that is the design rather than a limitation.** A line
        /// arriving from the network is stopped by <see cref="TranslationMerger.MergeWithTags"/>,
        /// which drops it from the result whichever side it came from — see the note above
        /// ReloadCache, which names the two doors and warns that a third would be the parallel
        /// path the split exists to remove. This is the second of those two, named and nothing
        /// more; calling it from anywhere else would make it the third.
        ///
        /// ⚠ The language compared is the one the FILE states, never one derived from the
        /// configuration: a translation restored from a Thai-era backup while the machine is set to
        /// French would otherwise be read as French and its Thai labels declared a match. That is
        /// precisely how 28 of them landed in a French interface.
        /// </summary>
        /// <param name="lines">What was found, or null when there was none.</param>
        /// <param name="source">Where they were found, for the line that says what happened.</param>
        internal static void AdoptStrandedInterfaceLines(Dictionary<string, TranslationEntry> lines, string source)
        {
            if (lines == null || lines.Count == 0) return;

            int kept = 0, dropped = 0;
            foreach (var kvp in lines)
            {
                var verdict = ModUiMigration.Decide(
                    inAncestor: AncestorCache.ContainsKey(kvp.Key),
                    alreadyHeld: ModUiCache.ContainsKey(kvp.Key),
                    isEmpty: kvp.Value.IsEmpty,
                    lineLanguage: FileTargetLanguage,
                    interfaceLanguage: ModUiLanguage);

                if (verdict == ModUiMigration.Verdict.Drop)
                {
                    dropped++;
                    continue;
                }

                ModUiCache[kvp.Key] = kvp.Value;
                IndexTranslatedValue(kvp.Key, kvp.Value.Value, ownUi: true);
                kept++;
            }

            if (kept > 0) modUiCacheModified = true;
            Adapter?.LogInfo($"[ModUI] {source} carried {lines.Count} interface line(s): "
                             + $"{kept} moved to {ModUi.FileName}, {dropped} dropped "
                             + "(published, already held, of another language, or empty).");
        }

        /// <summary>
        /// Compute SHA256 hash of the translation content (same format as upload).
        /// Used to detect if local content differs from server version.
        /// IMPORTANT: Must match PHP Translation::computeHash() exactly.
        /// </summary>
        public static string ComputeContentHash()
        {
            // Kept until the content changes (Engine/KeptHash): the corner overlay asks for the
            // sync verdict twice a second, and each answer walked every line.
            var lines = TranslationCache;
            return _contentHash.Of(lines, lines.Count, AncestorCache, FileUuid, HashTheContent);
        }

        private static readonly KeptHash _contentHash = new KeptHash();

        /// <summary>
        /// A line of the game's translation was added, edited or replaced in place. Said by every
        /// door that does it, and by the recount every save makes, so a door that forgot is caught
        /// up at its save at the latest.
        /// </summary>
        private static void ContentChanged()
        {
            _contentHash.Changed();
            _contentFormat = 0;
        }

        // The format of what the file holds, worked out once and forgotten when a line changes (0: not worked out)
        private static volatile int _contentFormat;

        /// <summary>
        /// The format of what the file CONTAINS — 2 when it holds the game's lists or a line with a field of the format 2, else 1
        /// (<see cref="TranslationFormat.OfContent"/>; never <see cref="TranslationFormat.Current"/>). Kept until a line changes.
        /// </summary>
        internal static int ContentFormat
        {
            get
            {
                int known = _contentFormat;
                if (known != 0) return known;
                lock (lockObj) return _contentFormat = TranslationFormat.OfContent(Store.HoldsGameLists, LinesWithFields(TranslationCache));
            }
        }

        private static string HashTheContent()
        {
            try
            {
                // ⚠ The rule lives in the shared library now, and it was NOT simply moved: running
                // the two side by side, on synthetic cases and on five real game files, showed the
                // copy that used to be here disagreeing with the website on one point. It hashed
                // lines whose key starts with an underscore; the website excludes them — and so
                // does LoadCache below, which drops every unknown underscore key. So such a line
                // could never survive a reload anyway, while the hash computed before that reload
                // said the file differed from the server. The library follows the website, which
                // is what issues file_hash and therefore what decides.
                //
                // Built by Engine/LineHashing, which hands the library each line WITH its fields of
                // the format 2 — and the interface lines the published copy still carries, as the
                // ancestor holds them (ModUiMigration.StillCountsAsPublished).
                return LineHashing.ContentHash(TranslationCache, AncestorCache, FileUuid);
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[Hash] Failed to compute content hash: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Everything this translation IS, fingerprinted without the lineage identifier — the whole
        /// of what somebody made, so that "have I written anything of my own yet" has an answer.
        ///
        /// 🔴 **Not a file_hash, and never to be sent as one.** ComputeContentHash above hashes the
        /// uuid alongside the lines, which is right: it answers "is this the same translation as
        /// the server's". This one answers a different question — "is this still the file I
        /// copied" — across a change of uuid, which is exactly what a fork is.
        ///
        /// ⚠ **The settings sections take part.** Somebody who is not a translator can take a
        /// translation and rework its fonts and its images; that is work, and a file carrying
        /// replacements the original never had is not the same file. The lines alone would call
        /// that person's fork a copy and grey the one button they came for.
        ///
        /// ⚠ **Never compared to the server's content_hash**, which answers the same question its
        /// own way. Each side only ever compares its values to its own — which is what lets this
        /// one serialise floats and unicode however Newtonsoft does, with no cross-language byte
        /// agreement to maintain (a size multiplier of 1.0 alone would break one).
        ///
        /// ⚠ Property names sorted, list order kept — see <see cref="CanonicalJson"/>, where that
        /// rule lives with its cases. A section is rebuilt from dictionaries whose order is not
        /// promised across insertions, while a font-rule list is applied in sequence, so order is
        /// noise in one and content in the other.
        /// </summary>
        private static string ComputeContentFingerprint()
        {
            try
            {
                var document = new StringBuilder(LineHashing.Fingerprint(TranslationCache));

                foreach (var section in SettingsSections.All)
                {
                    // Null when the section is empty — which is what SaveCache writes, so an
                    // emptied section and one that never existed fingerprint alike.
                    var token = BuildSettingsSection(section);
                    var container = token as JContainer;
                    if (container == null || !container.HasValues) continue;

                    document.Append('|').Append(section).Append(':').Append(CanonicalJson.Of(token));
                }

                using (var sha = SHA256.Create())
                {
                    var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(document.ToString()));
                    var hex = new StringBuilder(digest.Length * 2);
                    foreach (var b in digest) hex.Append(b.ToString("x2"));
                    return hex.ToString();
                }
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[Hash] Failed to fingerprint content: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// The game's lines as they stand, copied under the cache's lock — for anything that walks
        /// them while the worker may be adding one. Walking the map itself there throws, and every
        /// walk that used to catch that answered "nothing" without a word.
        /// </summary>
        internal static KeyValuePair<string, TranslationEntry>[] TranslationLines()
        {
            lock (lockObj) { return TranslationCache.ToArray(); }
        }

        /// <summary>
        /// The patterns again, from the game's lines as they stand: after every change to them
        /// (a load, a new pattern translation, an edit). See PatternIndex.Rebuild.
        ///
        /// ⚠ The lines are copied under the cache's lock: the worker writes to them, and a copy
        /// taken while it does used to throw and be swallowed, leaving the patterns as they were.
        /// </summary>
        public static void BuildPatternEntries()
        {
            Patterns.Rebuild(TranslationLines());

            if (DebugMode)
                Adapter?.LogInfo($"Built {Patterns.Count} pattern entries");
        }


        #region In-Game Text Editor support

        /// <summary>
        /// Result of resolving a live displayed text back to its translation cache entry.
        /// </summary>
        public class DisplayedTextResolution
        {
            /// <summary>Cache key: normalized source text, may contain [!v*N] placeholders.
            /// When Entry is null the key does not exist in the cache yet.</summary>
            public string Key;
            /// <summary>Cache entry when the text matched one, otherwise null.</summary>
            public TranslationEntry Entry;
            /// <summary>Live numbers captured from the displayed text, by placeholder index.</summary>
            public Dictionary<int, string> CapturedNumbers = new Dictionary<int, string>();
        }

        /// <summary>
        /// Resolve a live displayed text (original or translated, with concrete numbers)
        /// back to its cache entry. Applies the same normalization as the translation
        /// pipeline so texts with dynamic numbers resolve to their [!v*N] pattern key
        /// instead of a frozen-number key.
        /// </summary>
        public static DisplayedTextResolution ResolveDisplayedText(string displayedText)
        {
            if (string.IsNullOrEmpty(displayedText)) return null;

            // A component may be showing the RTL pipeline's PRESENTED form — shaped codepoints,
            // reordered runs. Nothing below could ever match it (and the fallback key would be
            // the shaped text itself, one Save away from a D8 breach): recover the logical truth
            // first and resolve THAT.
            string presentedLogical = TryGetPresentedLogical(displayedText);
            if (presentedLogical != null) displayedText = presentedLogical;

            var result = new DisplayedTextResolution();

            string normalized = NormalizeLineEndings(displayedText);
            IReadOnlyList<string> liveNumbers = null;
            if (Config.normalize_numbers)
                normalized = ExtractNumbersToPlaceholders(normalized, out liveNumbers);

            // ExtractNumbersToPlaceholders numbers placeholders in appearance order
            if (liveNumbers != null)
                for (int i = 0; i < liveNumbers.Count; i++)
                    result.CapturedNumbers[i] = liveNumbers[i];

            // Displayed text is a source text (untranslated, or shown before translation)
            if (TranslationCache.TryGetValue(normalized, out var directEntry))
            {
                result.Key = normalized;
                result.Entry = directEntry;
                return result;
            }
            string trimmed = normalized.TrimEnd();
            if (trimmed != normalized && TranslationCache.TryGetValue(trimmed, out directEntry))
            {
                result.Key = trimmed;
                result.Entry = directEntry;
                return result;
            }

            // Displayed text is a translated value (placeholders in source appearance order).
            // Under the cache's lock: the worker adds lines while this reads. It used to be caught
            // instead, and a read that met a write fell through as "not a translation of ours".
            lock (lockObj)
            {
                foreach (var kvp in TranslationCache)
                {
                    string value = kvp.Value?.Value;
                    if (value == null) continue;
                    if (value == normalized || value.TrimEnd() == trimmed)
                    {
                        result.Key = kvp.Key;
                        result.Entry = kvp.Value;
                        return result;
                    }
                }
            }

            // Translated value whose placeholders were reordered by the translation:
            // match the displayed text against each pattern's translated form
            if (Patterns.MatchTranslated(trimmed, out string patternKey, result.CapturedNumbers))
            {
                result.Key = patternKey;
                TranslationCache.TryGetValue(patternKey, out var patternEntry);
                result.Entry = patternEntry;
                return result;
            }

            // Unknown text: the normalized form is the key a future entry must use
            result.Key = normalized;
            return result;
        }

        /// <summary>
        /// What is wrong with a translation somebody just typed, or null when nothing is.
        ///
        /// 🔴 **The socle's rule, not a looser one of ours.** This checked missing and unknown
        /// tokens and nothing else, so a person could DUPLICATE a placeholder — or drop the
        /// bracket the game wrapped around one — and save it, where a model doing the same was
        /// refused three times and then given up on. The game substitutes at runtime and does not
        /// care who was at the keyboard.
        ///
        /// ⚠ <see cref="Placeholders.AcceptsEdit"/> and not <see cref="Placeholders.Accepts"/>:
        /// the one check left out is the count of brackets over the whole text, which would refuse
        /// "Save" → "Save [F5]". That is somebody's own addition and it breaks nothing.
        /// </summary>
        public static string ValidateEditedPlaceholders(string key, string newValue)
        {
            string source = key ?? "";
            string edited = newValue ?? "";

            // A person is told what the site tells her (spec/wording.json `placeholder.*`), one sentence for each fault the socle finds —
            // never the sentences of Placeholders.AcceptsEdit, which are written for the model
            var errors = new List<string>();
            foreach (var fault in Placeholders.EditFaults(source, edited)) errors.Add(PlaceholderFaultWords.Say(fault));
            // And the developer's markup (Markup.KeptByEdit): a <u> dropped while retouching a line in this small editor was saved and
            // published (2026-10-04). Facts too, said in the same words; the tags in them are the game's own, never a token of ours.
            foreach (var fault in Markup.KeptByEdit(source, edited)) errors.Add(AnswerFaultWords.Own(fault));
            return errors.Count == 0 ? null : string.Join("; ", errors);
        }

        /// <summary>
        /// Create or update a translation entry from the in-game text editor.
        /// Keeps the reverse cache in sync, rebuilds pattern entries when the key contains
        /// placeholders, and persists the cache.
        /// </summary>
        /// <param name="tag">
        /// Who wrote what is being saved. "H" for anything typed by the person at the keyboard.
        ///
        /// ⚠ "A" when they are accepting an AI proposal verbatim, and that distinction is not
        /// bookkeeping: the tag drives the quality score, the validation gesture (A → V) and what
        /// the community sees on upload. Filing a machine sentence as human work claims a review
        /// nobody performed.
        /// </param>
        /// <summary>
        /// Every line replaced by a merge's result (an edit session, an upstream merge, a branch
        /// merge), in place.
        ///
        /// 🔴 **Under the cache's lock.** The worker adds lines under it while this runs; three
        /// copies of this loop in the interface cleared and refilled the map without it, and a
        /// dictionary written by two threads at once can corrupt itself — on Mono, loop forever.
        /// </summary>
        public static void ReplaceTranslations(IEnumerable<KeyValuePair<string, TranslationEntry>> merged)
        {
            lock (lockObj)
            {
                TranslationCache.Clear();
                foreach (var kvp in merged)
                    TranslationCache[kvp.Key] = kvp.Value;
                Links.Rebuild(TranslationCache);
                RememberTerms();
                UseTheListsOfTheFile(rebuild: true);
                ContentChanged();
            }
        }

        /// <param name="answer">The answer to the question a correction may ask (words that are no known writing of a term), when the
        /// editor has asked it; null on the first call.</param>
        /// <returns>
        /// Null when the line was written. Otherwise ONE sentence of interface English saying why it was not — the panel puts it
        /// where it says the other refusals (the Inspector's <c>Status</c>, the Failures tab's <c>FailStatus</c>), and does not say
        /// « Saved ». The door used to return nothing, and both panels said « Saved » over a refusal.
        /// </returns>
        public static string SetTranslationFromEditor(string key, string newValue, string tag = "H")
        {
            var saved = SaveFromEditor(key, newValue, tag, null, null);
            // (a screen with no row to ask in — the Failures tab — keeps the refusal it always had)
            return saved.Question.HasValue ? "Not saved. This text has a linked term. Editing linked terms is not available yet." : saved.NotSaved;
        }

        /// <summary>
        /// The same door for a row that CAN ask: a correction of a sentence whose linked words changed comes back as a question
        /// (<see cref="EditorSave.Question"/>) with the edit to keep (<see cref="EditorSave.Edit"/>), the line untouched. The row asks it, then calls
        /// again with the edit it kept and the answer (<paramref name="kept"/>, <paramref name="answer"/>) — the words typed and every answer
        /// already given stay in that edit, so two questions in a row are two answers.
        /// </summary>
        public static EditorSave SaveFromEditor(string key, string newValue, string tag, LineEdit? kept, EditAnswer? answer)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(newValue)) return EditorSave.Done;
            if (string.IsNullOrEmpty(tag)) tag = "H";

            // A line written by hand is settled, wherever it was written from — the inspector,
            // the Failures tab — and may be asked again if it ever changes.
            Failures.Remove(key);
            _queue.ForgetRefused(key);

            // 🔴 D8 at the last door: a key in Arabic presentation forms is the RTL pipeline's
            // DISPLAY output read back — it can never match any source text again and pollutes
            // the shared file irreversibly. It happened once (an editor row resolved to a shaped
            // key before the presented→logical map existed, and a save filed it); the editor now
            // refuses it upstream too, but this is the door every writer goes through.
            if (TextShaping.RtlText.ContainsPresentationForms(key))
            {
                LogWarning($"[Editor] REFUSED to save: the key is in presentation forms (display output, not a source text): '{(key.Length > 40 ? key.Substring(0, 40) + "…" : key)}'");
                return EditorSave.Not("Not saved. The original text is display output, not a source text.");
            }
            // Same door, VALUE side: shaped text in a value writes presentation forms into the
            // shared file (D8) — it is almost always the RTL clipboard trap (a paste carrying the
            // display order). The person must paste logical text; guessing an unshaping here
            // would be wrong half the time.
            if (TextShaping.RtlText.ContainsPresentationForms(newValue))
            {
                LogWarning("[Editor] REFUSED to save: the value is display-shaped text — paste the logical form (see the RTL clipboard trap).");
                return EditorSave.Not("Not saved. This text is display-shaped. Paste the logical text instead.");
            }

            // 🔴 The editors only ever show the GAME's lines — the in-game inspector skips our own
            // components, and the browser is handed translations.json. A key that only exists in
            // the interface file therefore cannot legitimately arrive here, and creating it in the
            // game's file is exactly the mixing this split removes.
            if (!TranslationCache.ContainsKey(key) && ModUiCache.ContainsKey(key))
            {
                LogWarning($"[Editor] REFUSED to save: '{(key.Length > 40 ? key.Substring(0, 40) + "…" : key)}' "
                           + $"belongs to the mod's interface ({ModUi.FileName}), not to this game's translation.");
                return EditorSave.Not("Not saved. This text belongs to the mod's interface, not to the game.");
            }

            // 🔴 The line is rebuilt by the writer (Engine/LineWriter.Correct), never edited in place: a sentence that holds links
            // keeps them, and a term keeps its forms, whatever the person changed beside them — and what she changed that nobody
            // has said what it is (words that are no known writing of a term) is a question, not a guess. The panel that asks
            // it is not there yet: until it is, such a correction is refused and the line is left as it was.
            List<string> grownTerms = null;
            lock (lockObj)
            {
                TranslationCache.TryGetValue(key, out var existing);
                LineWriting writing;
                if (kept.HasValue)
                {
                    var edit = kept.Value;
                    if (answer.HasValue) edit = LineWriter.Answer(edit, answer.Value, WriterWorld());
                    writing = LineWriter.Finish(edit, WriterWorld());
                }
                else writing = LineWriter.Correct(key, existing, newValue, WriterWorld());
                if (writing.Question.HasValue) return EditorSave.Asking(writing.Question.Value, writing.Edit.Value);
                if (writing.Refused != null)
                {
                    if (DiagnosticOnce.First("Editor.refused", key + "\u0001" + writing.Refused))
                        LogWarning($"[Editor] REFUSED to save: {writing.RefusedWords}");
                    return EditorSave.Not("Not saved. The translation file does not accept this text.");
                }

                // The writing lands where the in-place edit used to (LineWriter.Apply, replayed by the checks on a format 1 file).
                grownTerms = LineWriter.Apply(TranslationCache, key, writing, tag, NextOrderIndex);
                ContentChanged();
            }
            foreach (string term in grownTerms) LineChangedForLinks(term);

            // Reverse cache sync so the new value isn't detected as untranslated text. The GAME's:
            // this door only ever writes the game's lines (it refuses an interface key above).
            LineChangedForLinks(key);
            IndexTranslatedValue(key, TranslationCache.TryGetValue(key, out var written) ? written.ShownOrValue : newValue, ownUi: false);

            if (key.Contains(PlaceholderPrefix))
                BuildPatternEntries();

            RecalculateLocalChanges();
            SaveCache();
            return EditorSave.Done;
        }

        // ── What an editor row knows of links (Engine/EditorEdit) ────────────────────────────────

        /// <summary>The sentence cites a term: its row has a preview, passages and acts on them. A line of a file of the format 1 never does.</summary>
        internal static bool EditorHasLinks(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            lock (lockObj) return TranslationCache.TryGetValue(key, out var line) && line?.Fields?.Links != null && line.Fields.Links.Count > 0;
        }

        /// <summary>The sentence's links name this term (its row has words that follow the term when the term changes).</summary>
        internal static bool EditorCites(string key, string term)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(term)) return false;
            lock (lockObj)
            {
                var links = TranslationCache.TryGetValue(key, out var line) ? line?.Fields?.Links : null;
                if (links == null) return false;
                foreach (var link in links) if (link.To == term) return true;
                return false;
            }
        }

        /// <summary>The conversation of a sentence, opened on the file as it stands now.</summary>
        internal static LineEdit OpenEditorLine(string key)
        {
            lock (lockObj)
            {
                TranslationCache.TryGetValue(key, out var line);
                return LineWriter.Open(key, line, WriterWorld());
            }
        }

        internal static LineWorld EditorWorld() { lock (lockObj) return WriterWorld(); }

        /// <summary>The file's terms, for finding where the terms a source cites are written (cached, forgotten by event).</summary>
        internal static TermIndex EditorTerms() => Terms();

        /// <summary>A row of the editor has something to say about links: its sentence cites one, or the file holds terms a sentence may cite. Never in a file of the format 1.</summary>
        internal static bool EditorOpens(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            lock (lockObj) return _termKeys.Count > 0 || (TranslationCache.TryGetValue(key, out var line) && line?.Fields?.Links != null && line.Fields.Links.Count > 0);
        }

        /// <summary>
        /// The window of a term, read from the file as it stands now; null when the key is no term (gone, or a sentence) or the file is of
        /// the format 1. The window keeps what it read, so a key pressed in it does not read the file again.
        /// </summary>
        internal static EditorTerm OpenEditorTerm(string key)
        {
            lock (lockObj) return EditorTerm.Open(key, WriterWorld(), Store.GameLists());
        }

        /// <summary>
        /// <c>Apply</c> of a term's window: the term's own line, written where a correction of a sentence lands (<see cref="LineWriter.Apply"/>),
        /// and nothing else — the sentences that cite it read the new words through their links
        /// (<see cref="LineChangedForLinks"/> tells them). A refusal of the file says so and writes nothing.
        /// </summary>
        public static EditorSave SaveTermFromEditor(TermWrite write)
        {
            if (string.IsNullOrEmpty(write.Key)) return EditorSave.Done;
            if (TextShaping.RtlText.ContainsPresentationForms(write.Value))
            {
                LogWarning("[Editor] REFUSED to save a term: the word is display-shaped text — paste the logical form (see the RTL clipboard trap).");
                return EditorSave.Not("Not saved. This text is display-shaped. Paste the logical text instead.");
            }
            lock (lockObj)
            {
                // a term the window MADE is a key the file may not hold yet; one it OPENED must still be there
                if (!write.IsNew && !TranslationCache.ContainsKey(write.Key)) return EditorSave.Not("Not saved. This term no longer exists.");
                var writing = LineWriter.Term(write, WriterWorld());
                if (writing.Refused != null)
                {
                    if (DiagnosticOnce.First("Editor.refused", write.Key + "\u0001" + writing.Refused))
                        LogWarning($"[Editor] REFUSED to save a term: {writing.RefusedWords}");
                    return EditorSave.Not("Not saved. The translation file does not accept this term.");
                }
                LineWriter.Apply(TranslationCache, write.Key, writing, write.Tag, NextOrderIndex);
                ContentChanged();
            }
            // the term's line changed: the sentences that read it are read again (and tell what they now show)
            LineChangedForLinks(write.Key);
            if (TranslationCache.TryGetValue(write.Key, out var written)) IndexTranslatedValue(write.Key, written.ShownOrValue, ownUi: false);
            RecalculateLocalChanges();
            SaveCache();
            return EditorSave.Done;
        }

        /// <summary>
        /// Whether a key exists in the translation cache. Guard for the
        /// browser-requested retranslation: the key travels from the browser
        /// through the site verbatim, and only texts already in OUR file may
        /// ever be queued to the player's AI backend.
        ///
        /// ⚠ The GAME's file, and deliberately not the interface one: the browser is handed
        /// translations.json and nothing else, so a key it sends that only exists in the mod's
        /// interface did not come from anything it was shown.
        /// </summary>
        public static bool HasTranslationKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            return TranslationCache.ContainsKey(key);
        }

        /// <summary>
        /// The tag currently carried by a key ("A", "H", "V", "S", "M"), or null when the key is
        /// unknown. Read by the editors, which do not offer the same gesture on a line a human
        /// wrote as on one the machine produced.
        /// </summary>
        public static string GetTranslationTag(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            return TranslationCache.TryGetValue(key, out var entry) ? (entry.Tag ?? "A") : null;
        }

        /// <summary>
        /// The value currently stored for a key, or null when the key has no entry at all.
        ///
        /// ⚠ Returns the stored form, placeholders and all — not what a player sees. An editor
        /// asking "has this been changed?" must compare against THIS, and never against a
        /// remembered copy: the file also moves under it (a retranslation, a browser save), and a
        /// baseline captured when the row was drawn would answer for a version nobody is looking at.
        /// </summary>
        public static string GetTranslationValue(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            return TranslationCache.TryGetValue(key, out var entry) ? entry.Value : null;
        }

        /// <summary>
        /// What a line SHOWS — the words of a sentence that cites a term as the links read, never a marker. What an editor puts in its
        /// field and compares the field with: the same string as <see cref="GetTranslationValue"/> for a line with no link (every line of a
        /// file of the format 1).
        /// </summary>
        public static string GetTranslationShown(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            return TranslationCache.TryGetValue(key, out var entry) ? entry.ShownOrValue : null;
        }

        #endregion

        #region Retranslation (asking again for a line the human did not like)

        // What became of a retranslation — RetranslateOutcome — is the socle's since 2026-09-23:
        // the Manager reaches the same three verdicts when it answers the browser editor.

        /// <summary>
        /// Fired when a retranslation ends, WHATEVER the outcome — the editors show a waiting state
        /// and a silence would leave it spinning forever, which is the very complaint this whole
        /// path exists to answer.
        ///
        /// ⚠ Raised from the worker thread: a handler touching Unity objects must hop through
        /// TranslatorUIManager.RunOnMainThread itself.
        /// </summary>
        public static Action<string, string, RetranslateOutcome> OnRetranslateFinished;

        /// <summary>
        /// A line whose translation was taken out to make room for a new answer. Everything needed
        /// to put it back exactly as it was is carried here — the value, its tag, and its capture
        /// order, which the file's editors sort on and which a plain re-add would send to the end.
        /// </summary>
        private sealed class RetranslateRequest
        {
            public string Key;
            public bool HadEntry;
            /// <summary>
            /// The line as it stood, COPIED whole (<see cref="TranslationEntry.Clone"/>): a failed
            /// retranslation puts back the words, the tag, the capture order and the fields of the
            /// format 2 of that one line, never a part of it.
            /// </summary>
            public TranslationEntry Previous;
            public string PreviousValue => Previous?.Value;
            public long? PreviousIndex => Previous?.Index;
            public bool IsOwnUI;

            /// <summary>
            /// Whether the answer replaces the entry, or is merely handed back for a human to
            /// accept. Proposing is the rule everywhere a person is looking at the result: nothing
            /// in this mod applies itself, everything waits for Apply.
            ///
            /// ⚠ The browser is the exception, and not by preference: a proposal has no way to
            /// reach the page. What travels between the mod and a live edit session IS the
            /// translation file — there is no channel for "here is something you might want". So a
            /// request coming from there writes, and the page's own undo covers the rest.
            /// </summary>
            public bool StoreResult;
        }

        // Keyed on the text handed to the queue, which is the cache key itself.
        private static readonly Dictionary<string, RetranslateRequest> retranslateRequests =
            new Dictionary<string, RetranslateRequest>();

        // How many times a retranslation asks again when the backend returns the text that was
        // already there, and how warm each draw is: Config.AttemptsAllowed and
        // Config.TemperatureRetranslate. Same number of requests as a placeholder repair is
        // allowed, on purpose — there is no reason for the two to differ, and one setting is one
        // thing to understand.

        // System.Random, not UnityEngine.Random: this runs on the worker thread, where Unity's
        // static generator is not allowed to be touched.
        private static readonly System.Random retranslateRandom = new System.Random();

        /// <summary>
        /// Ask the backend for another translation of a line somebody did not like — same
        /// instructions, different draw (see the retranslation temperature).
        ///
        /// <paramref name="storeResult"/> false PROPOSES: the file is not touched at all, the
        /// answer comes back through <see cref="OnRetranslateFinished"/> and it is up to whoever
        /// asked to keep it. Nothing can be lost this way, which is why it is the mode used by the
        /// in-game editor.
        ///
        /// true REPLACES, which is what the browser needs: the entry is taken out (AddToCache
        /// refuses to overwrite a key), so this is the one path able to LOSE a translation.
        /// Nothing is thrown away before the queue has accepted the request, and the previous
        /// value goes back if nothing usable comes out of it.
        ///
        /// Returns false when the request could not even be submitted (translation switched off,
        /// backend offline); the file is untouched in that case.
        /// </summary>
        public static bool RemoveTranslationForRetranslate(string key, bool storeResult = true)
        {
            if (string.IsNullOrEmpty(key)) return false;

            // Asked before anything is removed, and not left to the queue: capture-only mode DOES
            // accept a queued text, and would store this line as an empty human entry — the line
            // would come back blank, from a button that promised a better translation.
            // (The same decision as every button that asks the AI: Engine/AiRefusal. Only the switch is refused HERE, before the request is
            // recorded; every other refusal is met by the queue below, which puts the line back and tells whoever waits, the browser included.)
            if (WhyNotAsk(key, isOwnUI: false, needsAnswer: true, explicitRequest: true) == AiRefusal.Off)
            {
                Adapter?.LogWarning("[Retranslate] Refused: translation is switched off");
                return false;
            }

            RetranslateRequest request;
            lock (lockObj)
            {
                // Already asked and not yet answered. Recording a second request would capture the
                // cache as it stands NOW — with the entry already taken out — and the line's real
                // translation, held only by the first request, would become unrecoverable. The
                // queue deduplicates the text anyway, so there is nothing to gain and a value to
                // lose. The editors grey the button for this; this is the part that cannot be
                // clicked around.
                if (retranslateRequests.ContainsKey(key))
                {
                    LogDebug("[Retranslate] Already pending for this line, second request ignored");
                    return true;
                }

                // Which file the line lives in decides everything downstream: the prompt it is
                // asked with, the tag it comes back as, and the file the answer is written to. A
                // retranslation attaches no component, so this is the only place that can say it.
                //
                // ⚠ The GAME's file first when both hold the key. The editors that offer this
                // gesture — the in-game inspector, the browser — are handed the game's lines and
                // nothing else, so a key they name is the game's even when our interface happens
                // to use the same words.
                bool isOwnUI = !TranslationCache.ContainsKey(key) && ModUiCache.ContainsKey(key);
                var store = isOwnUI ? ModUiCache : TranslationCache;

                bool hadEntry = store.TryGetValue(key, out var previous);
                request = new RetranslateRequest
                {
                    Key = key,
                    HadEntry = hadEntry,
                    Previous = hadEntry ? Taken(previous) : null,
                    IsOwnUI = isOwnUI,
                    StoreResult = storeResult
                };
                retranslateRequests[key] = request;

                // Proposing changes nothing until a human says so — the entry stays exactly where
                // it is, and the worker is told to skip the cache rather than read it.
                if (storeResult)
                {
                    store.Remove(key);
                    if (!isOwnUI) ContentChanged();
                }
            }
            if (storeResult && !request.IsOwnUI) LineChangedForLinks(key);

            if (storeResult && key.Contains(PlaceholderPrefix))
                BuildPatternEntries();

            // An explicit request outranks the session's give-up list, and it has to be lifted
            // BEFORE the door: the queue refuses a text on that list, so lifting it once the line
            // was dequeued turned every such request away. Put back if the door refuses anyway —
            // a request that never left must not reopen the line to every hover.
            bool wasRefused = _queue.WasRefused(key);
            _queue.ForgetRefused(key);

            if (QueueForTranslation(key, isOwnUI: request.IsOwnUI))
                return true;

            if (wasRefused) _queue.NoteRefused(key);

            // Turned away at the door: put the line back exactly as it was, say so, and let the
            // caller tell the human rather than leave them in front of a spinner.
            Adapter?.LogWarning("[Retranslate] Request refused by the queue (translation off, offline, or text too long)");
            RestorePreviousEntry(request);
            FinishRetranslation(request, request.PreviousValue, RetranslateOutcome.Failed);
            return false;
        }

        /// <summary>Take the pending request for a dequeued text, if that text is one.</summary>
        private static RetranslateRequest TakeRetranslateRequest(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            lock (lockObj)
            {
                if (!retranslateRequests.TryGetValue(text, out var request)) return null;
                retranslateRequests.Remove(text);
                return request;
            }
        }

        /// <summary>
        /// Ask again, up to Config.AttemptsAllowed times, until the answer differs from the one the
        /// human rejected — the socle's <see cref="Retranslation.Run"/>, the verdicts the Manager
        /// reaches too. Each round draws a new seed — where the provider honours it, the run is
        /// reproducible; where it ignores it, the temperature alone does the work (see
        /// Negotiation.SendSeed).
        /// </summary>
        private static void RunRetranslation(RetranslateRequest request, string normalizedKey,
            IReadOnlyList<string> extractedNumbers, List<KeyValuePair<int, string>> extractedVars,
            string originalText, List<object> componentsToUpdate)
        {
            // The worker re-normalizes what it dequeues, and a cache key is already normalized — so
            // these two are the same string, except when a variable became known in between and the
            // key now reads as [!STR*N]. That is a different question: answering it would file the
            // reply under a key nobody asked about and leave this line with none at all.
            if (!string.Equals(normalizedKey, request.Key, StringComparison.Ordinal))
            {
                Adapter?.LogWarning("[Retranslate] The line changed shape since it was captured, keeping the previous translation");
                RestorePreviousEntry(request);
                FinishRetranslation(request, request.PreviousValue, RetranslateOutcome.Failed);
                return;
            }

            bool service = LineTranslation.IsTranslationService(Config.translation_backend);
            int rounds = Retranslation.Rounds(service, Config.AttemptsAllowed);

            RetranslateResult result = Retranslation.Run(normalizedKey, request.HadEntry, request.PreviousValue, rounds, round =>
            {
                string candidate;
                // A round cut because who answers changed is asked again of the new answerer
                // (AbandonRequestInFlight), as the worker does for any line.
                do
                {
                    if (LineTranslation.IsTranslationService(Config.translation_backend))
                    {
                        candidate = TranslateWithAPI(normalizedKey);
                        continue;
                    }
                    int seed = Retranslation.SeedFor(Config.ai_seed_retranslate, round,
                        () => { lock (retranslateRandom) { return retranslateRandom.Next(1, int.MaxValue); } });
                    candidate = TranslateWithAI(normalizedKey, request.IsOwnUI,
                        new Variation { Temperature = Config.TemperatureRetranslate, Seed = seed });
                }
                while (candidate == null && TakeAbandoned() && Config.IsTranslationEnabled && !ShuttingDown);
                if (LineTranslation.IsTranslationService(Config.translation_backend)) return candidate;

                if (candidate != null && Answers.Read(candidate) != AnswerKind.Translation)
                    Adapter?.LogWarning("[Retranslate] Backend refused the line, keeping the previous translation");
                else if (request.HadEntry && string.Equals(candidate, request.PreviousValue, StringComparison.Ordinal))
                    LogDebug($"[Retranslate] Round {round + 1}/{rounds} returned the same text, asking again");
                return candidate;
            });

            if (result.Outcome != RetranslateOutcome.Replaced)
            {
                RestorePreviousEntry(request);
                FinishRetranslation(request, request.PreviousValue, result.Outcome);
                return;
            }

            string accepted = result.Value;

            // A proposal stops here: the answer goes to whoever asked and the file stays as it is,
            // game screen included. Applying it would be deciding for the human — the very thing
            // the button was reported for.
            if (!request.StoreResult)
            {
                aiTranslationCount++;
                FinishRetranslation(request, accepted, RetranslateOutcome.Replaced);
                return;
            }

            AddToCache(normalizedKey, accepted, request.IsOwnUI ? "M" : "A");

            // 🔴 The line it replaces held fields (a term's forms, a sentence's links): AddToCache made a fresh one. The writer finds the
            // links again in the new words and keeps what the line held beside them (Engine/LineWriter.Retranslated); if the file may not
            // be written so, the line goes back as it was.
            if (!request.IsOwnUI && request.Previous != null && request.Previous.Fields != null)
                KeepFieldsOfRetranslated(request, normalizedKey);

            // Keep the line where it was in the file: the editors sort on the capture order, and a
            // key re-added after a removal would otherwise jump to the end of a list the human is
            // reading top to bottom.
            lock (lockObj)
            {
                if (request.PreviousIndex.HasValue
                    && TranslationCache.TryGetValue(normalizedKey, out var stored))
                    stored.Index = request.PreviousIndex;
            }

            aiTranslationCount++;

            string forComponents = extractedNumbers != null
                ? RestoreNumbersFromPlaceholders(accepted, extractedNumbers)
                : accepted;
            forComponents = VariableManager.RestoreVariables(forComponents, extractedVars);
            OnTranslationComplete?.Invoke(originalText, forComponents, componentsToUpdate);
            PendingVisualRefresh = true;

            FinishRetranslation(request, accepted, RetranslateOutcome.Replaced);
        }

        /// <summary>
        /// Put back every line a retranslation took out and never answered for — the game is
        /// closing, or the worker stopped, and the file is about to be written whole.
        /// </summary>
        private static void RestoreOutstandingRetranslations()
        {
            List<RetranslateRequest> outstanding;
            lock (lockObj)
            {
                if (retranslateRequests.Count == 0) return;
                outstanding = new List<RetranslateRequest>(retranslateRequests.Values);
                retranslateRequests.Clear();
            }

            foreach (var request in outstanding)
            {
                RestorePreviousEntry(request);
                Adapter?.LogWarning("[Retranslate] Unanswered when stopping — previous translation kept");
                // Told, not just repaired: an editor is showing a waiting row for each of these.
                FinishRetranslation(request, request.PreviousValue, RetranslateOutcome.Failed);
            }
        }

        private static void KeepFieldsOfRetranslated(RetranslateRequest request, string key)
        {
            lock (lockObj)
            {
                if (!TranslationCache.TryGetValue(key, out var stored)) return;
                var writing = LineWriter.Retranslated(key, request.Previous, stored.Value, Terms(), WriterWorld());
                if (writing.Refused != null)
                {
                    // Not written: the line it was stays, and the answer is said (once per line and reason).
                    if (DiagnosticOnce.First("Retranslate.refused", key + "\u0001" + writing.Refused))
                        LogWarning($"[Retranslate] The new translation was NOT kept: {writing.RefusedWords}");
                    var back = request.Previous.Clone();
                    back.Index = stored.Index;
                    TranslationCache[key] = back;
                    ContentChanged();
                }
                else
                {
                    stored.Value = writing.Value;
                    stored.Fields = writing.Fields;
                    ContentChanged();
                    foreach (var lost in writing.LinksLost)
                        if (DiagnosticOnce.First("Retranslate.linkLost", key + "\u0001" + lost.To))
                            LogInfo($"[Retranslate] The link to '{lost.To}' set by a person in '{(key.Length > 40 ? key.Substring(0, 40) + "…" : key)}' was not found again in the new words and is gone.");
                }
            }
            LineChangedForLinks(key);
        }

        /// <summary>A line as it stands, copied whole; a line with no tag is machine output.</summary>
        private static TranslationEntry Taken(TranslationEntry line)
        {
            var copy = line.Clone();
            if (copy.Tag == null) copy.Tag = "A";
            return copy;
        }

        /// <summary>Put back the entry a retranslation took out, tag, capture order and fields included.</summary>
        private static void RestorePreviousEntry(RetranslateRequest request)
        {
            if (request == null || !request.HadEntry) return;
            // A proposal never took it out; putting it "back" would overwrite whatever the human
            // has done to that line in the meantime.
            if (!request.StoreResult) return;

            lock (lockObj)
            {
                // Back where it was taken from — the request remembers which file that is.
                var store = request.IsOwnUI ? ModUiCache : TranslationCache;
                var restored = request.Previous.Clone();
                // The interface is not in the web editors' ordered list and takes no index.
                if (!request.IsOwnUI && !restored.Index.HasValue) restored.Index = NextOrderIndex();
                store[request.Key] = restored;
                if (request.IsOwnUI) modUiCacheModified = true;
                else ContentChanged();
            }

            if (!request.IsOwnUI) LineChangedForLinks(request.Key);
            if (!request.IsOwnUI && request.Key.Contains(PlaceholderPrefix))
                BuildPatternEntries();
        }

        private static void FinishRetranslation(RetranslateRequest request, string value, RetranslateOutcome outcome)
        {
            if (request == null) return;
            lock (lockObj) { retranslateRequests.Remove(request.Key); }

            // 🔴 **A line leaves the ledger when it has been TRANSLATED, never when a proposal
            // merely came back** (2026-09-19). A proposal deliberately writes nothing, so removing
            // it here made the line vanish from the Failures tab while no translation existed
            // anywhere — reported as "they disappeared and were never saved", and the ledger was
            // right to be suspected: it had been emptied by something that wrote nothing.
            //
            // Whoever keeps the proposal settles the line through SetTranslationFromEditor, which
            // removes it from the ledger itself. Whoever drops it leaves the line where it was,
            // which is the whole point of proposing.
            if (outcome == RetranslateOutcome.Replaced && request.StoreResult)
            {
                Failures.Remove(request.Key);
                SaveCache();
            }

            try
            {
                OnRetranslateFinished?.Invoke(request.Key, value, outcome);
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[Retranslate] Notification handler error: {e.Message}");
            }
        }

        #endregion

        #region Stale Translation Snapshot (post-reload safety net)

        /// <summary>
        /// The post-reload safety net — Engine/StaleSnapshot.cs, where a reload can be replayed
        /// without a game. What stays here is the copy of the live cache (the worker may be
        /// writing it) and the host effects a verdict calls for.
        /// </summary>
        private static readonly StaleSnapshot _stale = new StaleSnapshot { Debug = m => LogDebug(m) };

        /// <summary>
        /// Snapshot the current cache values before a reload replaces them.
        /// Called by ReloadCache while the outgoing cache is still loaded.
        /// </summary>
        private static void BuildStaleTranslationSnapshot()
        {
            // Copied under the cache's lock: the worker adds lines meanwhile. It used to be caught
            // instead, and a copy that met a write left no snapshot at all, without a word.
            KeyValuePair<string, TranslationEntry>[] cacheSnapshot;
            lock (lockObj) { cacheSnapshot = TranslationCache.ToArray(); }

            _stale.Take(cacheSnapshot, Config.normalize_numbers);
        }

        #endregion

        private static bool workerRunning = false;
        /// <summary>
        /// Set to true by the worker thread when new translations are cached.
        /// Consumed by the scanner to trigger a visual refresh on the main thread.
        /// </summary>
        public static volatile bool PendingVisualRefresh = false;
        /// <summary>
        /// Set to true by API translation methods when a rate limit (429) is received.
        /// The worker checks this to re-queue the text and backoff.
        /// </summary>
        private static volatile bool _apiRateLimited = false;

        private static void StartTranslationWorker()
        {
            if (!Config.IsTranslationEnabled && !Config.capture_keys_only)
            {
                Adapter?.LogWarning("[Worker] Cannot start: no translation backend enabled (and capture mode off)");
                return;
            }
            if (workerRunning) return; // Already running

            workerRunning = true;
            LogDebug("[Worker] Starting translation worker thread");
            Thread workerThread = new Thread(TranslationWorkerLoop);
            workerThread.IsBackground = true;
            workerThread.Start();
        }

        /// <summary>
        /// Start the translation worker if AI is enabled and worker isn't running.
        /// Call this after enabling AI in settings.
        /// </summary>
        public static void EnsureWorkerRunning()
        {
            if ((Config.IsTranslationEnabled || Config.capture_keys_only) && !workerRunning)
            {
                LogDebug("[TranslatorCore] Starting translation worker thread...");
                StartTranslationWorker();
            }
        }

        /// <summary>
        /// A text the router proved is not a line of its own — a template the game expands in place
        /// (TextRouter.Templates), or the head of a reveal resumed part-way (TextRouter.Heads) — taken
        /// back out of the queue if it is still waiting. A template is also never asked for again
        /// this session; a head is not given up by its text (see TextAdmission.Withdraw).
        ///
        /// 🔴 **Nothing is deleted.** A translation already in the file belongs to whoever built
        /// that file, and a local observation on one component cannot decide what to remove from a
        /// list keyed by text alone. This only stops a NEW one being made — which is why a file
        /// polluted before the rule existed keeps its lines until its owner cleans them out.
        ///
        /// ⚠ The refusal is in memory only, like every other refusal here: next launch asks again,
        /// and if the game still expands the text in place it will be refused again in the same
        /// second.
        /// </summary>
        public static bool Withdraw(string text, Admission why)
        {
            if (string.IsNullOrEmpty(text)) return false;

            bool withdrawn = TextAdmission.Withdraw(_queue, text, NormalizeForCacheLookup(text), why);

            // A head is said by the router, which knows the component it was proved on.
            if (why == Admission.Template)
                LogInfo($"[TW-TEMPLATE] the game expands this in place — {(withdrawn ? "taken out of the queue" : "it was not waiting")}, not asked again, and never written back: '{(text.Length > 60 ? text.Substring(0, 60) : text)}'");
            return withdrawn;
        }

        /// <summary>
        /// Clear the translation queue. Called when AI is disabled.
        ///
        /// ⚠ Two containers, emptied together, and that is the point: this used to empty three of
        /// four, and the survivor was the set of "these texts are the mod's interface". A GAME text
        /// queued afterwards that happened to equal one of our labels was then filed as interface.
        /// </summary>
        public static void ClearQueue()
        {
            int count = _queue.Clear();
            isTranslating = false;
            currentlyTranslating = null;
            if (count > 0)
                LogDebug($"[TranslatorCore] Cleared {count} items from translation queue");
        }

        private static void PreloadModel()
        {
            try
            {
                Adapter.LogInfo($"Preloading model {Config.ai_model}...");
                var requestBody = new
                {
                    model = Config.ai_model,
                    messages = new[] { new { role = "user", content = "Hi" } },
                    max_tokens = 1,
                    stream = false
                };
                string jsonRequest = JsonConvert.SerializeObject(requestBody);
                var content = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

                var request = new HttpRequestMessage(HttpMethod.Post, Endpoints.Resolve(Config.ai_url, "chat/completions"));
                request.Content = content;
                AddAIAuthHeader(request);

                var response = httpClient.SendAsync(request).Result;
                if (response.IsSuccessStatusCode)
                {
                    Adapter.LogInfo("Model preloaded successfully");
                    NoteModelUsed();
                }
                else
                {
                    Adapter.LogWarning($"Failed to preload model: {response.StatusCode}");
                }
            }
            catch (Exception e)
            {
                Adapter.LogWarning($"Error preloading model: {Connectivity.ForLog(e)}");
            }
        }

        // ===========================================================================
        // HttpClient construction & proxy configuration
        // ===========================================================================
        //
        // Some games hook the network stack at the process level (DRM, anti-cheat,
        // EOS bootstrap, etc.) — they may install a runtime HTTP proxy that swallows
        // every outbound request the mod tries to make, so SendAsync hangs until the
        // 5-minute timeout. To stay usable in those games we let the user pick a
        // proxy strategy at runtime: default / system / none / custom.
        // The HttpClient is created here and can be rebuilt on the fly when the
        // user changes the setting in OptionsPanel — the old client is dropped to
        // the GC so requests already in flight finish naturally.

        private static HttpClient CreateHttpClient(ModConfig config)
        {
            // Defense in depth: never let a misconfigured proxy stop the mod from booting.
            // If BuildProxyHandler or the HttpClient constructor throws, fall back to a
            // plain HttpClient so the rest of TranslatorCore.Initialize keeps running.
            try
            {
                var handler = BuildProxyHandler(config);
                var client = handler != null ? new HttpClient(handler) : new HttpClient();
                client.Timeout = CeilingFor(config);
                LogProxyMode(config);
                return client;
            }
            catch (Exception e)
            {
                Adapter?.LogError($"[HttpClient] Failed to create configured HttpClient, falling back to default: {e.GetType().Name}: {e.Message}");
                var fallback = new HttpClient();
                fallback.Timeout = CeilingFor(config);
                return fallback;
            }
        }

        /// <summary>
        /// How long one request may take before we accept that no answer is coming.
        ///
        /// 🔴 **It is a deadlock escape, not a patience limit**, and that is why it is wide. See
        /// ModConfig.timeout_ms: a slow local model answers in minutes and its answer is wanted;
        /// what this exists for is a request that has been swallowed and will never return.
        ///
        /// ⚠ A second is the floor, and it is not a policy: HttpClient refuses zero or negative,
        /// and a typo in a hand-edited file must not stop the mod from starting.
        /// </summary>
        private static TimeSpan CeilingFor(ModConfig config)
        {
            int ms = config?.timeout_ms ?? ModConfig.DefaultTimeoutMs;
            if (ms < 1000)
            {
                Adapter?.LogWarning($"[HttpClient] timeout_ms={ms} is below the one-second floor; using {ModConfig.DefaultTimeoutMs} ms");
                ms = ModConfig.DefaultTimeoutMs;
            }
            return TimeSpan.FromMilliseconds(ms);
        }

        /// <summary>
        /// Why the worker takes nothing: the server cannot be reached, or it was reached and said nothing in time — two facts, one state
        /// (Engine/BackendHold). Read by the worker, the corner and the door that queues a text.
        /// </summary>
        private static readonly BackendHold _hold = new BackendHold();

        // What the server answered on this thread's last chat request, when it answered with an
        // error (the status and its message); null when it translated, or never answered.
        [ThreadStatic] private static string _lastServerError;

        // Whether a line the server answered with an error is to blame, or the server (NoteServerError).
        private static readonly ServerErrorBlame _serverErrors = new ServerErrorBlame();

        /// <summary>Why the translation server cannot be reached; None while it can.</summary>
        public static ConnectionProblem BackendUnreachable => _hold.Unreachable;

        /// <summary>No answer came in time from the translation server, and none since.</summary>
        public static bool BackendSilent => _hold.Silent;

        /// <summary>
        /// What the translation server's state is (Engine/BackendHold), for the worker, the door that queues a text and the corner.
        ///
        /// 🔴 **Two facts, two behaviours, and the words say which.**
        ///
        /// Unreachable — the request never left the machine — HOLDS the queue (2026-09-23, the user: "block the queue — trying or showing
        /// Translating is pointless"): such a request fails at once, so letting the worker go on emptied two thousand lines in seconds, each
        /// one lost. Nothing is taken, the line that met it goes back whole, and one line is tried again only when <see cref="TryBackendAgain"/>
        /// is called by an event that can have changed the answer: a scene loaded, settings saved, a connection test that worked. No timer:
        /// nothing says when a firewall is lifted.
        ///
        /// Silent — the server was reached and said nothing in time — holds NOTHING (2026-11-15, the user: "si on a fait ça c'est qu'il y a
        /// une raison"). The request is the wait, and nothing out there signals that a busy model is free again, so the line IS asked
        /// again, by itself, one request at a time (<see cref="BackendHold.Admits"/>), at the pace of the wait itself: not a retry loop with
        /// a period of our own, the one place where asking is the only way to know. The line in flight leaves the queue; the SCREEN owes it
        /// (<see cref="StillOwed"/>: the scanner keeps its component unmarked while the server is silent), so it comes back as the next
        /// request and the translations resume at the first answer. The corner says it, and says it will try again.
        /// </summary>
        internal static BackendHold Hold => _hold;

        /// <summary>
        /// Something happened that can have made the server answer again: let the worker try one
        /// line. Does nothing while nothing holds.
        /// </summary>
        public static void TryBackendAgain() => _hold.TryAgain();

        /// <summary>
        /// The server just answered a request of the player's own — a connection test, a model list
        /// refreshed: the held queue resumes at once (2026-09-23, the user). If the answer came
        /// from another address than the one translating, the next line fails and holds it again,
        /// put back whole — nothing is lost by trusting it.
        /// </summary>
        public static void BackendAnswered()
        {
            if (_hold.Answered())
                Adapter?.LogInfo("[Translation] The translation server answered a test: the queue resumes.");
        }

        /// <summary>The whole text of the item in the worker's hand, or null.</summary>
        private static volatile string _inFlightText;

        /// <summary>
        /// Whether the mod still intends to do something about this text — so whoever displays it
        /// must not be written off as handled.
        ///
        /// 🔴 **The queue is the store, and it outlives a scene.** It is emptied only by a cache
        /// reload and by switching translation off — never by a scene change — so a text asked for
        /// in one scene goes on being translated in the next and its answer lands in the cache,
        /// ready for the moment that scene comes back.
        ///
        /// 🔴 **This is the recovery for the one case where a text leaves the queue WITHOUT an
        /// answer**: a request that ran out of time. The item was taken out of both containers at
        /// dequeue and only a rate limit ever put one back, while the scanner had already recorded
        /// the component as handled — the moment the text was QUEUED, not answered — so the next
        /// round returned SAME-HASH and that line stayed in the game's own language for the rest of
        /// the scene. Leaving the component unmarked is what brings it back, and it needs no retry
        /// list of ours: what is on screen and still untranslated is asked for again by itself.
        ///
        /// ⚠ **A refusal is not a debt.** Too long, numeric, our own interface, a language conflict:
        /// nothing more will be done about those, so they ARE marked and stop costing anything. Only
        /// what is waiting, in flight, or held back by a silent server counts.
        /// </summary>
        internal static bool StillOwed(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            // Nothing is being asked while the server is silent, and everything on screen is owed
            // the moment it answers again.
            if (_hold.Silent) return true;

            return string.Equals(_inFlightText, text, StringComparison.Ordinal) || _queue.Holds(text);
        }

        /// <summary>
        /// What is said when the translation server was reached and said nothing in time — the notice, and the corner's title while the
        /// server is silent: the same words, with the wait the client allowed (<c>timeout_ms</c>).
        /// </summary>
        public static string NoAnswerSentence()
        {
            TimeSpan waited = httpClient?.Timeout ?? TimeSpan.FromMilliseconds(ModConfig.DefaultTimeoutMs);
            string howLong = waited.TotalMinutes >= 1
                ? $"{waited.TotalMinutes:0.#} min"
                : $"{waited.TotalSeconds:0.#} s";
            return ConnectionWords.SilentNotice(howLong);
        }

        /// <summary>
        /// Send one translation request, and say plainly when no answer came.
        ///
        /// 🔴 **The one door for the three backends**, because a silence is the same event whoever
        /// was asked. Before this, a request that ran out of time surfaced as
        /// `[AI] Worker error: One or more errors occurred.` — the wrapper's own words, naming
        /// neither the cause nor the wait — and the player saw a queue that had simply stopped.
        ///
        /// ⚠ Said ONCE, and again only after something answers. A dead server with fifteen texts
        /// waiting would otherwise put fifteen notices on screen, one per text, which says no more
        /// than one and buries everything else. The flag is cleared by an answer rather than by a
        /// delay: what is being reported is a state, not an instant.
        ///
        /// 🔴 **The line that met the silence is asked again, by itself** (2026-11-15, the user: keep what was published). The item leaves
        /// the queue, as it does for any answer, and the screen owes it: <see cref="StillOwed"/> keeps its component out of the scanner's
        /// "handled" set while the server is silent, so the text comes back as the next request, one at a time (<see cref="BackendHold.Admits"/>),
        /// at the pace of the wait itself. The corner says no answer came, and that it will try again.
        /// </summary>
        private static HttpResponseMessage SendForTranslation(HttpRequestMessage request)
        {
            var abandon = _answererChanged.Token;
            try
            {
                var response = httpClient.SendAsync(request, abandon).Result;
                if (_hold.Answered())
                    Adapter?.LogInfo("[Translation] The translation server answers again: the queue resumes.");
                return response;
            }
            // Cut on purpose: who answers changed while this line was being asked (AbandonRequestInFlight).
            // Not a silence and not a failure — the caller asks the same line again of the new one.
            catch (AggregateException) when (abandon.IsCancellationRequested)
            {
                _requestAbandoned = true;
                Adapter?.LogInfo("[Translation] The line in flight was dropped: the translation settings changed. It is asked again of the new model.");
                return null;
            }
            // Never reached: a firewall, no network, an address that does not resolve. Nothing
            // left the machine, so there is no answer to wait for — only a cause to name, and a
            // queue to hold (see Hold). Before this branch it surfaced from each backend as
            // the wrapper's own sentence, "One or more errors occurred.", and the queue ran dry.
            catch (AggregateException agg) when (Connectivity.Explain(agg) != null
                                                 && Connectivity.Classify(agg) != ConnectionProblem.NoAnswer)
            {
                // Logged when the state begins, not at every try: the corner says it meanwhile.
                if (_hold.NoteUnreachable(Connectivity.Classify(agg)))
                    Adapter?.LogWarning($"[Translation] Cannot reach {request.RequestUri?.Host}: {Connectivity.ForLog(agg)} "
                                        + "The queue is held until a scene loads or the settings are saved.");
                return null;
            }
            // No answer in time, however the runtime says it: our client's cancellation, or the runtime's own deadline as a WebException
            // (what the socle names NoAnswer, Connectivity.Classify) — ONE silence, ONE door.
            catch (AggregateException agg) when (Connectivity.Classify(agg) == ConnectionProblem.NoAnswer)
            {
                // The NOTICE is said once, when the silence begins; the line is asked again by the screen (StillOwed).
                if (!_hold.NoteSilent()) return null;

                string message = NoAnswerSentence();

                Adapter?.LogWarning($"[AI] {message} The line is asked again by itself until the server answers. "
                                    + "If the model is simply slow, raise timeout_ms in config.json.");
                // The interface, told from the worker's thread: its failure is ours, and said.
                try { Host?.Warn(message); } catch (Exception e) { Faults.Say("Backend silent: Host.Warn", e); }
                return null;
            }
        }

        /// <summary>
        /// Build the HttpClientHandler matching the user's proxy_mode.
        /// Returns null for "default" so that HttpClient uses its plain default
        /// constructor (legacy behavior — inherits WebRequest.DefaultProxy, which
        /// the game may have replaced; that is exactly the situation the other
        /// modes are designed to escape).
        /// </summary>
        private static HttpClientHandler BuildProxyHandler(ModConfig config)
        {
            string mode = (config?.proxy_mode ?? "default").Trim().ToLowerInvariant();
            if (mode == "default")
                return null;

            HttpClientHandler handler;
            try { handler = new HttpClientHandler(); }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[HttpClient] Failed to create HttpClientHandler, falling back to default: {e.Message}");
                return null;
            }

            // IMPORTANT (Mono): MonoWebRequestHandler.set_Proxy(null) throws
            // InvalidOperationException. Never assign null to handler.Proxy; rely on
            // UseProxy=false instead when we want to bypass all proxies.
            switch (mode)
            {
                case "none":
                    try
                    {
                        handler.UseProxy = false;
                        // Don't touch handler.Proxy here.
                    }
                    catch (Exception e)
                    {
                        Adapter?.LogWarning($"[HttpClient] Failed to disable proxy: {e.Message}");
                        return null;
                    }
                    return handler;

                case "system":
                    try
                    {
                        // GetSystemWebProxy() reads from the registry every call, so a runtime
                        // override on WebRequest.DefaultProxy can't poison this instance.
                        var sys = System.Net.WebRequest.GetSystemWebProxy();
                        if (sys == null)
                        {
                            Adapter?.LogWarning("[HttpClient] system proxy is null -> falling back to default");
                            return null;
                        }
                        handler.UseProxy = true;
                        handler.Proxy = sys;
                    }
                    catch (Exception e)
                    {
                        Adapter?.LogWarning($"[HttpClient] system proxy load failed: {e.Message}");
                        return null;
                    }
                    return handler;

                case "custom":
                    if (string.IsNullOrWhiteSpace(config.proxy_url))
                    {
                        Adapter?.LogWarning("[HttpClient] proxy_mode=custom but proxy_url is empty -> falling back to default");
                        return null;
                    }
                    try
                    {
                        var webProxy = new System.Net.WebProxy(config.proxy_url.Trim(), config.proxy_bypass_local);
                        if (!string.IsNullOrEmpty(config.proxy_username))
                        {
                            webProxy.Credentials = new System.Net.NetworkCredential(
                                config.proxy_username,
                                config.proxy_password ?? string.Empty);
                        }
                        handler.UseProxy = true;
                        handler.Proxy = webProxy;
                    }
                    catch (Exception e)
                    {
                        Adapter?.LogWarning($"[HttpClient] custom proxy '{config.proxy_url}' is invalid: {e.Message}");
                        return null;
                    }
                    return handler;

                default:
                    Adapter?.LogWarning($"[HttpClient] Unknown proxy_mode '{mode}' -> falling back to default");
                    return null;
            }
        }

        private static void LogProxyMode(ModConfig config)
        {
            string mode = (config?.proxy_mode ?? "default").Trim().ToLowerInvariant();
            string detail = (mode == "custom" && !string.IsNullOrEmpty(config?.proxy_url))
                ? $" -> {config.proxy_url}"
                : string.Empty;
            Adapter?.LogInfo($"[HttpClient] Proxy mode: {mode}{detail}");
        }

        /// <summary>
        /// Replace the shared HttpClient with a fresh one built from the current
        /// config. Call this after the user applies a proxy setting change.
        /// The previous instance is left for the GC: explicitly disposing it would
        /// cancel any request still in flight (e.g. an SSE stream).
        /// </summary>
        public static void RebuildHttpClient()
        {
            Adapter?.LogInfo("[HttpClient] Rebuilding HttpClient with current proxy settings...");
            httpClient = CreateHttpClient(Config);
        }

        /// <summary>
        /// Add Authorization header for AI API requests if an API key is configured.
        /// </summary>
        private static void AddAIAuthHeader(HttpRequestMessage request, string apiKey = null)
        {
            string key = apiKey ?? Config?.ai_api_key;
            if (!string.IsNullOrEmpty(key))
            {
                request.Headers.Authorization = new UnityGameTranslator.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            }
        }

        /// <summary>
        /// Ask the server to let go of a model we have stopped using.
        ///
        /// Changing model used to leave the previous one loaded. Ollama keeps a model in memory
        /// for five minutes after its last request and only evicts one when the next needs the
        /// room — so for those five minutes two models share the graphics card, with a game
        /// already on it. If they do not both fit, the new one is split with the processor and
        /// every line takes seconds instead of tenths of a second. That is worst exactly when it
        /// is most likely: right after someone switched model because the first felt slow.
        ///
        /// ⚠ ONLY for a server on this machine or this network. Which route frees a model depends
        /// on the server — Ollama, LM Studio and llama.cpp's router each have one, vLLM has none
        /// that is safe to call — and that knowledge is the socle's (<see cref="ModelMemory"/>).
        /// A cloud provider has no local memory to reclaim at all; firing unknown routes at one
        /// would be traffic sent to a third party for nothing.
        ///
        /// ⚠ None of these routes is part of the OpenAI-compatible surface the rest of the mod
        /// speaks. A favour, never a dependency: a server that does not know a route answers 404
        /// and we are exactly where we were. Nothing waits for the result and nothing reports it —
        /// a model left loaded is a slowdown, not a failure.
        /// </summary>
        // Cancelled when who answers changes (AbandonRequestInFlight); every request of the worker
        // carries the token current when it leaves. Replaced, never reset: a request already
        // holding the old token must see it cancelled.
        private static CancellationTokenSource _answererChanged = new CancellationTokenSource();
        // Raised by SendForTranslation when it cut a request on purpose, lowered by the one who
        // asks the line again. Worker thread only.
        private static bool _requestAbandoned;

        /// <summary>
        /// Who answers translation requests changed (a model, a server, a backend, a key): the line
        /// being asked of the previous one is cut now — its server stops generating when the
        /// connection closes — and asked again of the new one. Waiting for it is what kept a model
        /// too heavy for the game holding the queue after the player had left it for that reason.
        /// </summary>
        public static void AbandonRequestInFlight()
        {
            var previous = Interlocked.Exchange(ref _answererChanged, new CancellationTokenSource());
            previous.Cancel();
        }

        /// <summary>Whether the last request was cut by <see cref="AbandonRequestInFlight"/> — and forget it.</summary>
        private static bool TakeAbandoned()
        {
            bool abandoned = _requestAbandoned;
            _requestAbandoned = false;
            return abandoned;
        }

        public static void ReleaseModel(string baseUrl, string model) =>
            SendModelMemory(ModelMemory.Release(baseUrl, model), wait: false);

        /// <summary>
        /// Send one of <see cref="ModelMemory"/>'s requests, in order, until a server says yes —
        /// Ollama, LM Studio and llama.cpp each have their own route, and none of them says what
        /// it is on the route the mod speaks. A route a server does not know answers "not found"
        /// at once. Only ever for a server on this machine or network (ModelMemory refuses the
        /// rest), a favour and never a dependency: nothing waits for it unless asked, and nothing
        /// reports a refusal.
        /// </summary>
        /// <param name="wait">
        /// Wait for the answers — only when the game is closing, where a request sent in the
        /// background would be cut with the process before it left. Each one is bounded like the
        /// release always was: a request that does not come back is given up.
        /// </param>
        /// <param name="done">Called once it is over, whatever became of it.</param>
        private static void SendModelMemory(IReadOnlyList<ModelMemory.Request> requests, bool wait, Action done = null)
        {
            if (requests == null || requests.Count == 0)
            {
                done?.Invoke();
                return;
            }
            var client = httpClient;

            void Send()
            {
                try
                {
                    foreach (var r in requests)
                    {
                        try
                        {
                            var payload = new JObject();
                            foreach (var f in r.Fields) payload[f.Key] = JToken.FromObject(f.Value);
                            var request = new HttpRequestMessage(HttpMethod.Post, r.Url)
                            {
                                Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json")
                            };
                            AddAIAuthHeader(request);

                            var send = client.SendAsync(request);
                            if (!send.Wait(3000)) continue;
                            if (send.Result.IsSuccessStatusCode)
                            {
                                LogDebug($"[AI] {r.Server} accepted {r.Url}");
                                return;
                            }
                        }
                        catch (AggregateException e)
                        {
                            // The request itself failed (Wait wraps it): not this server's route, or
                            // the server went — the next one is tried. Expected on every server but
                            // one, so a debug line, not a fault.
                            var cause = e.GetBaseException();
                            LogDebug($"[AI] {r.Server} refused {r.Url}: {cause.GetType().Name}: {cause.Message}");
                        }
                        catch (Exception e)
                        {
                            // Anything else is this code failing to build the request: said.
                            Faults.Say("TranslatorCore.SendModelMemory", e, $"{r.Server} {r.Url}");
                        }
                    }
                }
                finally { done?.Invoke(); }
            }

            if (wait) Send();
            else System.Threading.Tasks.Task.Run(Send);
        }

        // The model this session asked of a server on this machine or network — what closing the
        // game hands back (ai_unload_on_exit). Written by the worker, read at shutdown.
        private static volatile string _usedModelUrl, _usedModel;
        // A keep-loaded request is on its way: the next answer does not send another.
        private static int _keepLoadedInFlight;

        /// <summary>
        /// A request reached the model: remember it for the release at shutdown, and — with
        /// ai_keep_loaded — tell the server to keep it. Needed after EVERY request, not once:
        /// each OpenAI-compatible call puts Ollama's own keep-alive (5 minutes) back on the model,
        /// so a pause longer than that in play unloaded it and the next line paid the reload.
        /// Driven by the answers themselves — no timer.
        /// </summary>
        private static void NoteModelUsed()
        {
            string url = Config?.ai_url, model = Config?.ai_model;
            if (string.IsNullOrEmpty(model) || !Endpoints.IsOnYourOwnNetwork(url)) return;
            _usedModelUrl = url;
            _usedModel = model;

            if (Config.ai_keep_loaded && ModelMemory.KeepLoaded(url, model) is { } keep
                && Interlocked.CompareExchange(ref _keepLoadedInFlight, 1, 0) == 0)
                SendModelMemory(new[] { keep }, wait: false, done: () => Interlocked.Exchange(ref _keepLoadedInFlight, 0));
        }

        /// <summary>
        /// What a connection test found: it worked, the server answered with an error, or the
        /// request never got an answer — and then why, in words a player can act on.
        ///
        /// 🔴 **A bare bool is what made the test lie.** Every failure read "Failed - check API
        /// key", so a firewall blocking the game sent the player to re-type a key that was right.
        /// </summary>
        public sealed class ConnectionTestResult
        {
            public bool Success;

            /// <summary>The HTTP status when the server answered with an error, otherwise null.</summary>
            public int? Status;

            /// <summary>Why nothing came back (<see cref="Connectivity.Describe"/>), otherwise null.</summary>
            public string Error;

            internal static ConnectionTestResult From(HttpResponseMessage response)
            {
                if (!response.IsSuccessStatusCode)
                    return new ConnectionTestResult { Status = (int)response.StatusCode };

                // Something answered: a held queue resumes.
                BackendAnswered();
                return new ConnectionTestResult { Success = true };
            }

            internal static ConnectionTestResult From(Exception e) =>
                new ConnectionTestResult { Error = Connectivity.Describe(e) };
        }

        /// <summary>
        /// Test connection to AI server via OpenAI-compatible /v1/models endpoint.
        /// </summary>
        /// <param name="url">The server URL to test</param>
        /// <param name="apiKey">Optional API key for authenticated servers</param>
        public static async System.Threading.Tasks.Task<ConnectionTestResult> TestAIConnection(string url, string apiKey = null)
        {
            string endpoint = Endpoints.Resolve(url, "models");
            LogDebug($"[AI] Testing connection: GET {endpoint} (proxy_mode={Config?.proxy_mode ?? "default"})");
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                if (!string.IsNullOrEmpty(apiKey))
                {
                    request.Headers.Authorization = new UnityGameTranslator.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                }
                var response = await httpClient.SendAsync(request);
                LogDebug($"[AI] Test response: {(int)response.StatusCode} {response.ReasonPhrase}");
                return ConnectionTestResult.From(response);
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[AI] Connection test failed ({endpoint}): {Connectivity.ForLog(e)}");
                return ConnectionTestResult.From(e);
            }
        }

        /// <summary>
        /// Test Google Translate API connection by translating a sample word.
        /// </summary>
        public static async System.Threading.Tasks.Task<ConnectionTestResult> TestGoogleConnection(string apiKey)
        {
            try
            {
                var requestObj = new JObject
                {
                    ["q"] = "Hello",
                    ["target"] = "fr",
                    ["format"] = "text"
                };

                string jsonRequest = requestObj.ToString(Newtonsoft.Json.Formatting.None);
                var httpContent = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

                var request = new HttpRequestMessage(HttpMethod.Post, "https://translation.googleapis.com/language/translate/v2");
                request.Content = httpContent;
                request.Headers.Add("X-Goog-Api-Key", apiKey);

                var response = await httpClient.SendAsync(request);
                return ConnectionTestResult.From(response);
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[Google] Connection test failed: {Connectivity.ForLog(e)}");
                return ConnectionTestResult.From(e);
            }
        }

        /// <summary>
        /// Test DeepL API connection by translating a sample word.
        /// </summary>
        public static async System.Threading.Tasks.Task<ConnectionTestResult> TestDeepLConnection(string apiKey, bool useFree)
        {
            try
            {
                var requestObj = new JObject
                {
                    ["text"] = new JArray { "Hello" },
                    ["target_lang"] = "FR"
                };

                string endpoint = useFree
                    ? "https://api-free.deepl.com/v2/translate"
                    : "https://api.deepl.com/v2/translate";

                string jsonRequest = requestObj.ToString(Newtonsoft.Json.Formatting.None);
                var httpContent = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

                var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Content = httpContent;
                request.Headers.Add("Authorization", $"DeepL-Auth-Key {apiKey}");

                var response = await httpClient.SendAsync(request);
                return ConnectionTestResult.From(response);
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[DeepL] Connection test failed: {Connectivity.ForLog(e)}");
                return ConnectionTestResult.From(e);
            }
        }

        /// <summary>
        /// Fetch available models from AI server via OpenAI-compatible /v1/models endpoint.
        /// </summary>
        /// <param name="url">The server URL</param>
        /// <param name="apiKey">Optional API key for authenticated servers</param>
        /// <returns>Sorted array of model names, or empty array on failure</returns>
        public static async System.Threading.Tasks.Task<string[]> FetchModels(string url, string apiKey = null)
        {
            string endpoint = Endpoints.Resolve(url, "models");
            LogDebug($"[AI] Fetching models: GET {endpoint} (proxy_mode={Config?.proxy_mode ?? "default"})");
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                if (!string.IsNullOrEmpty(apiKey))
                {
                    request.Headers.Authorization = new UnityGameTranslator.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                }
                var response = await httpClient.SendAsync(request);
                LogDebug($"[AI] FetchModels response: {(int)response.StatusCode} {response.ReasonPhrase}");
                if (!response.IsSuccessStatusCode)
                    return new string[0];

                string json = await response.Content.ReadAsStringAsync();
                var obj = ApiClient.ParseJsonSafe(json);
                var data = obj["data"] as JArray;
                if (data == null)
                    return new string[0];

                var models = new List<string>();
                foreach (var item in data)
                {
                    string id = item["id"]?.ToString();
                    if (!string.IsNullOrEmpty(id))
                        models.Add(id);
                }
                models.Sort(StringComparer.OrdinalIgnoreCase);
                LogDebug($"[AI] FetchModels parsed {models.Count} model(s)");

                // The server answered with its models: a held queue resumes.
                BackendAnswered();
                return models.ToArray();
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[AI] Failed to fetch models ({endpoint}): {Connectivity.ForLog(e)}");
                return new string[0];
            }
        }

        private static void TranslationWorkerLoop()
        {
            // Whatever this runtime needs before one of our threads touches anything — on IL2CPP,
            // being made known to a collector that would otherwise abort the process on sight.
            // The adapter knows; the Core, compiled once for both runtimes, could only guess.
            Adapter?.OnWorkerThreadStarted();

            LogDebug("[Worker] Thread started, waiting for translations...");

            while (!ShuttingDown)
            {
                // Stop if AI was disabled (capture-only mode keeps the worker alive)
                if (!Config.IsTranslationEnabled && !Config.capture_keys_only)
                {
                    LogDebug("[Worker] Translation disabled, stopping worker thread");
                    // Nobody is left to answer a retranslation still in the queue: give those lines
                    // their previous translation back rather than let the next save drop them.
                    RestoreOutstandingRetranslations();
                    workerRunning = false;
                    return;
                }

                // The server cannot be reached: the queue is HELD. Nothing is taken until an event
                // makes one more try worthwhile (see Hold) — trying anyway fails at once and
                // loses the line.
                if (_hold.Waits)
                {
                    for (int i = 0; i < 10 && !ShuttingDown; i++)
                        Thread.Sleep(10);
                    continue;
                }

                QueuedText queued = null;
                string textToTranslate = null;
                List<object> componentsToUpdate = null;
                bool queuedAsOwnUI = false;

                // The item carries its targets AND its origin, so nothing has to be looked up
                // from the text — and nothing can be lost by looking up one of the two and
                // forgetting the other, which is what a re-queue used to do.
                queued = _queue.Take();

                // Lowered by the work: a line is in hand, so the try asked for is happening.
                if (queued != null) _hold.LineTaken();
                if (queued != null)
                {
                    textToTranslate = queued.Text;
                    componentsToUpdate = queued.Targets.Count > 0 ? queued.Targets : null;
                    queuedAsOwnUI = queued.FromOwnUI;

                    if (Config.debug_ai)
                    {
                        Adapter?.LogInfo(componentsToUpdate != null
                            ? $"[Worker] Found {componentsToUpdate.Count} components for text"
                            : "[Worker] NO components found for text!");
                        Adapter?.LogInfo($"[Worker] Dequeued: {textToTranslate?.Substring(0, Math.Min(30, textToTranslate?.Length ?? 0))}...");
                    }
                }

                if (textToTranslate != null)
                {
                    string originalText = textToTranslate;
                    if (Config.debug_ai)
                    {
                        string workerPreview = textToTranslate.Length > 40 ? textToTranslate.Substring(0, 40) + "..." : textToTranslate;
                        Adapter?.LogInfo($"[Worker] Processing: {workerPreview} (queue remaining: {_queue.Count})");
                    }
                    isTranslating = true;
                    currentlyTranslating = textToTranslate.Length > 50 ? textToTranslate.Substring(0, 50) + "..." : textToTranslate;
                    // ⚠ The whole text, beside the shortened one: that one is for a screen, this one
                    // answers "is this exact line still owed an answer" and a prefix cannot.
                    _inFlightText = textToTranslate;
                    // Whatever the line before this one had to be asked twice for is not this
                    // line's business: the counter starts down for every text.
                    NoteAttempt(0, 0);

                    // 🔴 **Whose text this is was settled when it was queued, and nothing re-decides
                    // it here.** The item's identity IS (text, origin) — the game's "Options" and
                    // ours are two entries, asked with two prompts and filed in two files — so
                    // there is nothing left to infer, and inferring anyway is how a shared string
                    // used to end up in whichever file asked last.
                    //
                    // ⚠ The components are deliberately not consulted: a text queued by our
                    // interface with no component at all (a help zone, a label the code writes) is
                    // just as much ours as one that came with fifty.
                    bool isOwnUI = queuedAsOwnUI;
                    currentTextIsOwnUI = isOwnUI;

                    // Declared out here so the catch below can put back what a retranslation took
                    // out: this is the one item in the queue that arrives with something to lose.
                    RetranslateRequest retranslate = null;

                    try
                    {
                        if (Config.debug_ai)
                            Adapter?.LogInfo($"[Worker] Calling AI...{(isOwnUI ? " (UI prompt)" : "")}");

                        // A human asked for this line again, having read the answer we already had.
                        // Everything that shortcuts to a stored or previously refused answer must be
                        // skipped for it — those are exactly the answers being rejected. So it has
                        // its own loop, with a previous value to put back if it cannot get one.
                        retranslate = TakeRetranslateRequest(textToTranslate);
                        if (retranslate != null)
                        {
                            string normalizedOriginal = TextGate.KeyShape(textToTranslate, isOwnUI, GameVariables.Instance,
                                Config.normalize_numbers, out var workerExtractedVars, out var extractedNumbers);
                            RunRetranslation(retranslate, normalizedOriginal, extractedNumbers,
                                workerExtractedVars, originalText, componentsToUpdate);
                        }
                        else
                        {
                            // 🔴 Everything else that happens to one item — cache, capture, refusal,
                            // the backend, a rate limit, an invented token, a stale answer, the
                            // filing, the notification — is TranslationWorker.Process, where the
                            // ORDER is held by cases. What follows is what a verdict does here.
                            var outcome = TranslationWorker.Process(queued, WorkerContextNow(), WorkerHost.Instance);
                            switch (outcome)
                            {
                                case WorkerOutcome.Translated:
                                    aiTranslationCount++;
                                    // Request visual refresh so static text picks up the new translation
                                    PendingVisualRefresh = true;
                                    if (DebugMode || Config.debug_ai)
                                    {
                                        string preview = originalText.Length > 30 ? originalText.Substring(0, 30) + "..." : originalText;
                                        Adapter?.LogInfo($"[AI] {preview}");
                                    }
                                    break;

                                case WorkerOutcome.Skipped:
                                case WorkerOutcome.Declined:
                                    if (Config.debug_ai)
                                    {
                                        string preview = originalText.Length > 30 ? originalText.Substring(0, 30) + "..." : originalText;
                                        Adapter?.LogInfo($"[AI] Skipped (not in source language): {preview}");
                                    }
                                    break;
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        Adapter?.LogWarning($"[AI] Worker error: {Connectivity.ForLog(e)}");

                        // A retranslation in flight had its line taken out of the file. Whatever
                        // just went wrong, the human must not be left with one line fewer than
                        // they started with.
                        if (retranslate != null)
                        {
                            RestorePreviousEntry(retranslate);
                            FinishRetranslation(retranslate, retranslate.PreviousValue, RetranslateOutcome.Failed);
                        }
                    }
                    finally
                    {
                        isTranslating = false;
                        currentlyTranslating = null;
                        _inFlightText = null;
                        NoteAttempt(0, 0);
                    }

                    // The queue is empty: the series of lines that arrived is complete, and the templates among them are folded
                    // into the index of the anchors (DisplayMatch.Settle), off the lock a text is looked up under.
                    if (_queue.Count == 0) DisplayMatch.For(TranslationCache)?.Settle();

                    // Nothing to clean up: the item left the pending map at dequeue, and it carries
                    // everything else with it.
                }
                else
                {
                    // Sleep in small increments to respond quickly to shutdown
                    for (int i = 0; i < 10 && !ShuttingDown; i++)
                        Thread.Sleep(10);
                }
            }

            workerRunning = false;
            LogDebug("[Worker] Thread exiting (shutdown)");
        }

        /// <summary>
        /// Detects the type of text for prompt optimization.
        /// </summary>
        // A name-based "is this a thinking model" list used to live here. It was removed with the
        // /no_think hack: reasoning_effort applies to every model, and the list was wrong anyway —
        // it missed models that do reason (Gemma 4), leaving them slow and occasionally answering
        // with nothing at all.

        /// <summary>
        /// Asking the same question expecting a different answer.
        ///
        /// ⚠ Only a retranslation ever passes one of these. Ordinary translation must stay
        /// deterministic: it is cached, shared and merged, and two runs disagreeing about the same
        /// line would show up as a conflict nobody made.
        ///
        /// The instructions are NOT touched — the human rejected a draw, not the brief.
        /// </summary>
        private sealed class Variation
        {
            public double Temperature;
            public int? Seed;
        }

        private static string TranslateWithAI(string textWithPlaceholders, bool isOwnUI = false, Variation variation = null)
        {
            try
            {
                string targetLang = Config.GetTargetLanguage();
                string sourceLang = Config.GetSourceLanguage();

                // The asking — preparation, the three attempts, the judging, the restoring — is the
                // socle's LineTranslation, shared with the Manager's bench and with the Manager
                // answering the browser editor while the game is closed. What stays here is what
                // only a running game knows: which prompt, which settings, and what to remember.
                var job = new ModelJob
                {
                    // The wording lives in UnityGameTranslator.Common.Prompts. Nothing there reads a
                    // configuration: what the prompt depends on is handed over.
                    Instructions = (markers, textType) =>
                    {
                        string prompt = isOwnUI
                            ? Prompts.ForOwnInterface(targetLang, textType, markers)
                            // The game's own name, never the folder's — see GameInfo.product_name.
                            : Prompts.ForGameText(targetLang, sourceLang, CurrentGame?.product_name,
                                                  Config.game_context, Config.strict_source_language,
                                                  textType, markers);
                        if (Config.debug_ai) Adapter?.LogInfo($"[AI] System prompt:\n{prompt}");
                        return prompt;
                    },
                    // A retranslation raises the floor for every attempt: the point is to leave the
                    // basin the rejected answer came from, so a placeholder repair must not drop
                    // back to a deterministic draw and hand back the same text.
                    Temperature = variation != null ? variation.Temperature : Config.TemperatureNormal,
                    Seed = variation != null ? variation.Seed : Config.ai_seed,
                    RepairTemperature = Config.TemperatureRepair,
                    // Attempts past the first are repairs — a job with its own settings, because it
                    // asks a different question: the same translation, correctly marked up.
                    RepairSeed = variation != null ? variation.Seed : Config.ai_seed_repair,
                    Attempts = Config.AttemptsAllowed,
                    // Said before the call, not after it: the wait IS the attempt.
                    OnAttempt = NoteAttempt,
                };

                LineAnswer answer = LineTranslation.AskModel(textWithPlaceholders, job, SendChat);
                string excerpt = textWithPlaceholders.Substring(0, Math.Min(60, textWithPlaceholders.Length));

                for (int i = 0; i < answer.Attempts.Count; i++)
                    Adapter?.LogWarning($"[AI] Attempt {i + 1}/{Config.AttemptsAllowed}: invalid placeholders ({string.Join("; ", answer.Attempts[i].Errors)}) for: {excerpt}...");

                switch (answer.Outcome)
                {
                    case LineOutcome.Translated:
                        if (answer.Repaired)
                            Adapter?.LogInfo($"[AI] Repaired missing trailing [!nl] token(s), validation OK for: {excerpt}...");
                        if (Config.debug_ai && !string.IsNullOrEmpty(answer.Text))
                            Adapter?.LogInfo($"[AI Clean] {answer.Text.Substring(0, Math.Min(80, answer.Text.Length))}");
                        return answer.Text;

                    case LineOutcome.Declined:
                        return answer.Text;

                    case LineOutcome.TooLong:
                        // QueueForTranslation turns these back at the door; this is for a caller that
                        // reaches here another way. It stores NOTHING: caching the refusal wrote the
                        // whole text as its own key AND value, tagged "S" — a human decision.
                        Adapter?.LogWarning($"[AI] Text too long ({textWithPlaceholders.Length} chars), skipping");
                        return null;

                    case LineOutcome.Unusable:
                        Adapter?.LogWarning($"[AI] Answer carries the skip marker without being it, discarded: {excerpt}...");
                        return null;

                    case LineOutcome.Refused:
                        // Never cache the corruption. In-memory marker only: left untranslated this
                        // session — and kept for the Failures tab, with every answer refused.
                        _queue.NoteRefused(textWithPlaceholders);
                        Failures.Note(new FailedLine { Key = textWithPlaceholders, Source = textWithPlaceholders, Attempts = answer.Attempts });
                        Adapter?.LogWarning($"[AI] Placeholder validation failed after {answer.Requests} attempts, left untranslated: {excerpt}...");
                        return null;

                    case LineOutcome.NoAnswer:
                        // The request failed (said by SendChatRequest; a rate limit is re-queued by
                        // the worker). When the server did answer — with an error — see NoteServerError.
                        NoteServerError(textWithPlaceholders);
                        return null;

                    default:
                        // Nothing to send.
                        return null;
                }
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[AI] Translation error: {Connectivity.ForLog(e)}");
                return null;
            }
        }

        /// <summary>The socle's <see cref="ChatSend"/>, over this runtime's HTTP and negotiation.</summary>
        private static string SendChat(IReadOnlyList<ChatMessage> messages, double temperature, int maxTokens, int? seed)
        {
            var messagesArray = new JArray();
            foreach (var message in messages)
                messagesArray.Add(new JObject { ["role"] = message.Role, ["content"] = message.Content });

            string answer = SendChatRequest(messagesArray, temperature, maxTokens, seed);

            if (Config.debug_ai && answer != null)
                Adapter?.LogInfo($"[AI Raw] {answer.Substring(0, Math.Min(80, answer.Length))}");

            return answer;
        }

        /// <summary>
        /// Send a chat/completions request and return the raw assistant content (trimmed).
        /// Negotiates the request body against whatever this provider accepts (see
        /// AdaptToRejection), and handles rate limiting and HTTP errors.
        /// Returns null on transport/HTTP failure.
        /// </summary>
        private static string SendChatRequest(JArray messagesArray, double temperature, int maxTokens, int? seed = null)
        {
            string aiEndpoint = Endpoints.Resolve(Config.ai_url, "chat/completions");
            EnsureProviderQuirks();

            // Built once, then only the negotiated fields are swapped between attempts:
            // re-assigning the same messages array into a fresh JObject would make Json.NET
            // deep-clone it on every try.
            var requestObj = new JObject
            {
                ["model"] = Config.ai_model,
                ["messages"] = messagesArray,
                ["stream"] = false
            };

            _lastServerError = null;

            // One attempt per thing we can still give up on, plus the successful one
            for (int attempt = 0; attempt < Negotiation.MaxAttempts; attempt++)
            {
                // max_tokens is the field every OpenAI-compatible server understands; OpenAI's
                // reasoning models are the exception and demand max_completion_tokens. Sending the
                // newer name by default would be worse than useless: Ollama accepts it and IGNORES
                // it (measured), silently removing the cap. Never send both — OpenAI rejects that.
                requestObj.Remove(_negotiation.UnusedTokenField);
                requestObj[_negotiation.TokenField] = maxTokens;

                if (_negotiation.SendTemperature) requestObj["temperature"] = temperature;
                else requestObj.Remove("temperature");

                // Sent only when a caller asked for a different draw of an answer it already has.
                // Several servers accept the field and ignore it, silently — which is why the
                // variation rests on the temperature and treats the seed as a bonus.
                if (seed.HasValue && _negotiation.SendSeed) requestObj["seed"] = seed.Value;
                else requestObj.Remove("seed");

                string effort = _negotiation.ReasoningEffort;
                if (effort != null) requestObj["reasoning_effort"] = effort;
                else requestObj.Remove("reasoning_effort");

                var request = new HttpRequestMessage(HttpMethod.Post, aiEndpoint)
                {
                    Content = new StringContent(requestObj.ToString(Newtonsoft.Json.Formatting.None),
                        Encoding.UTF8, "application/json")
                };
                AddAIAuthHeader(request);

                var response = SendForTranslation(request);
                // Nothing came back in time. Said already, and there is nothing to negotiate about:
                // the ladder below reasons on what a server ANSWERED.
                if (response == null) return null;

                if (response.IsSuccessStatusCode)
                {
                    NoteModelUsed();
                    _serverErrors.Answered();
                    string responseJson = response.Content.ReadAsStringAsync().Result;
                    var responseObj = ApiClient.ParseJsonSafe(responseJson);
                    return responseObj["choices"]?[0]?["message"]?["content"]?.ToString()?.Trim();
                }

                int statusCode = (int)response.StatusCode;
                string errorBody = "";
                try { errorBody = response.Content.ReadAsStringAsync().Result; }
                catch (Exception bodyEx) { errorBody = $"(body unreadable: {bodyEx.GetType().Name}: {bodyEx.Message})"; }

                // Only these mean "this body is not acceptable". 401/404/429/5xx say nothing about
                // our parameters and must not make us give any of them up.
                if (!Negotiation.IsAboutOurRequest(statusCode))
                {
                    if (statusCode == 429) _apiRateLimited = true;
                    else _lastServerError = ServerErrorText(statusCode, errorBody);
                    Adapter?.LogWarning($"[AI] HTTP {statusCode} {response.StatusCode}: {errorBody}");
                    return null;
                }

                // Adapt the parameter the server actually named, before blaming the reasoning
                // ladder — several of these can be wrong at once on the same model.
                if (_negotiation.Concede(errorBody, out string conceded))
                {
                    Adapter?.LogInfo($"[AI] {conceded}");
                    continue;
                }

                _lastServerError = ServerErrorText(statusCode, errorBody);
                Adapter?.LogWarning($"[AI] HTTP {statusCode} {response.StatusCode}: {errorBody}");
                return null;
            }

            return null;
        }

        /// <summary>
        /// "HTTP 500: prediction aborted, token repeat limit reached" — the server's own message when
        /// its body carries one in the OpenAI shape, else the body itself.
        /// </summary>
        private static string ServerErrorText(int statusCode, string body)
        {
            string message = body?.Trim() ?? "";
            if (message.StartsWith("{"))
            {
                var parsed = ApiClient.ParseJsonSafe(message);
                var error = parsed?["error"];
                string said = error?.Type == JTokenType.Object ? error["message"]?.ToString() : error?.ToString();
                if (!string.IsNullOrEmpty(said)) message = said;
            }
            return string.IsNullOrEmpty(message) ? $"HTTP {statusCode}" : $"HTTP {statusCode}: {message}";
        }

        /// <summary>
        /// A line the server answered with an error rather than a translation — the model looping
        /// on a repetitive text until the server cuts it off, for instance.
        ///
        /// 🔴 **It used to be read as "no answer"** — the case meant for a server that is off or too
        /// slow, where a line is not to blame and is asked again when it next appears. Nothing was
        /// kept, so a line the model cannot handle was sent again at every appearance, for ever,
        /// with its notification and its seconds of work. Who is to blame is decided on evidence
        /// (<see cref="ServerErrorBlame"/>); once filed, the line is kept across launches like any
        /// failure, and only Retranslate (AI) on the tab asks it again.
        /// </summary>
        private static void NoteServerError(string key)
        {
            string error = _lastServerError;
            if (error == null || !_serverErrors.Blames(key)) return;

            _queue.NoteRefused(key);
            Failures.Note(new FailedLine
            {
                Key = key,
                Source = key,
                Attempts = { new FailedAttempt { Value = "", Errors = { error } } },
            });
            Adapter?.LogWarning($"[AI] The server answered this line with an error twice while translating others, left untranslated: {key.Substring(0, Math.Min(60, key.Length))}...");
        }

        /// <summary>
        /// Translate text using Google Translate API v2.
        /// Simpler than LLM: no prompt, no thinking, no artifacts.
        /// Pre-processing (placeholders, tags, whitespace) is done by the caller.
        /// </summary>
        private static string TranslateWithGoogle(string textToTranslate)
        {
            if (string.IsNullOrEmpty(Config.google_api_key))
            {
                Adapter?.LogWarning("[Google] No API key configured");
                return null;
            }

            try
            {
                string targetLang = Config.GetTargetLanguage();
                string targetCode = LanguageHelper.GetGoogleLanguageCode(targetLang);
                if (string.IsNullOrEmpty(targetCode))
                {
                    Adapter?.LogWarning($"[Google] Unsupported target language: {targetLang}");
                    return null;
                }

                var requestObj = new JObject
                {
                    ["q"] = textToTranslate,
                    ["target"] = targetCode,
                    ["format"] = "text"
                };

                // Add source language if specified
                string sourceLang = Config.GetSourceLanguage();
                if (!string.IsNullOrEmpty(sourceLang))
                {
                    string sourceCode = LanguageHelper.GetGoogleLanguageCode(sourceLang);
                    if (!string.IsNullOrEmpty(sourceCode))
                        requestObj["source"] = sourceCode;
                }

                string endpoint = Endpoints.GoogleTranslate;
                string jsonRequest = requestObj.ToString(Newtonsoft.Json.Formatting.None);
                var httpContent = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

                var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Content = httpContent;
                request.Headers.Add("X-Goog-Api-Key", Config.google_api_key);

                var response = SendForTranslation(request);
                if (response == null) return null;

                if (!response.IsSuccessStatusCode)
                {
                    int statusCode = (int)response.StatusCode;
                    if (statusCode == 429)
                        _apiRateLimited = true;
                    string errorBody = "";
                    try { errorBody = response.Content.ReadAsStringAsync().Result; }
                    catch (Exception bodyEx) { errorBody = $"(body unreadable: {bodyEx.GetType().Name}: {bodyEx.Message})"; }
                    Adapter?.LogWarning($"[Google] HTTP {statusCode}: {errorBody}");
                    return null;
                }

                string responseJson = response.Content.ReadAsStringAsync().Result;
                var responseObj = ApiClient.ParseJsonSafe(responseJson);
                string translation = responseObj["data"]?["translations"]?[0]?["translatedText"]?.ToString();

                if (Config.debug_ai)
                    Adapter?.LogInfo($"[Google] '{textToTranslate}' -> '{translation}'");

                return translation;
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[Google] Translation error: {Connectivity.ForLog(e)}");
                return null;
            }
        }

        /// <summary>
        /// Translate text using DeepL API v2.
        /// Simpler than LLM: no prompt, no thinking, no artifacts.
        /// Pre-processing (placeholders, tags, whitespace) is done by the caller.
        /// </summary>
        private static string TranslateWithDeepL(string textToTranslate)
        {
            if (string.IsNullOrEmpty(Config.deepl_api_key))
            {
                Adapter?.LogWarning("[DeepL] No API key configured");
                return null;
            }

            try
            {
                string targetLang = Config.GetTargetLanguage();
                string targetCode = LanguageHelper.GetDeepLLanguageCode(targetLang, isTarget: true);
                if (string.IsNullOrEmpty(targetCode))
                {
                    Adapter?.LogWarning($"[DeepL] Unsupported target language: {targetLang}");
                    return null;
                }

                var requestObj = new JObject
                {
                    ["text"] = new JArray { textToTranslate },
                    ["target_lang"] = targetCode
                };

                // Add source language if specified
                string sourceLang = Config.GetSourceLanguage();
                if (!string.IsNullOrEmpty(sourceLang))
                {
                    string sourceCode = LanguageHelper.GetDeepLLanguageCode(sourceLang, isTarget: false);
                    if (!string.IsNullOrEmpty(sourceCode))
                        requestObj["source_lang"] = sourceCode;
                }

                string endpoint = Endpoints.DeepLTranslate(Config.deepl_use_free);

                string jsonRequest = requestObj.ToString(Newtonsoft.Json.Formatting.None);
                var httpContent = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

                var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Content = httpContent;
                request.Headers.Add("Authorization", $"DeepL-Auth-Key {Config.deepl_api_key}");

                var response = SendForTranslation(request);
                if (response == null) return null;

                if (!response.IsSuccessStatusCode)
                {
                    int statusCode = (int)response.StatusCode;
                    if (statusCode == 429)
                        _apiRateLimited = true;
                    string errorBody = "";
                    try { errorBody = response.Content.ReadAsStringAsync().Result; }
                    catch (Exception bodyEx) { errorBody = $"(body unreadable: {bodyEx.GetType().Name}: {bodyEx.Message})"; }
                    Adapter?.LogWarning($"[DeepL] HTTP {statusCode}: {errorBody}");
                    return null;
                }

                string responseJson = response.Content.ReadAsStringAsync().Result;
                var responseObj = ApiClient.ParseJsonSafe(responseJson);
                string translation = responseObj["translations"]?[0]?["text"]?.ToString();

                if (Config.debug_ai)
                    Adapter?.LogInfo($"[DeepL] '{textToTranslate}' -> '{translation}'");

                return translation;
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[DeepL] Translation error: {Connectivity.ForLog(e)}");
                return null;
            }
        }

        /// <summary>
        /// Translate text using a translation API (Google or DeepL).
        /// Handles pre/post-processing (placeholders, tags, whitespace) like TranslateWithAI but without prompts.
        /// </summary>
        private static string TranslateWithAPI(string textWithPlaceholders)
        {
            // Same as the AI path: refused at the queue door, nothing stored if we get here anyway
            if (textWithPlaceholders.Length > Limits.AiTextLength)
            {
                Adapter?.LogWarning($"[API] Text too long ({textWithPlaceholders.Length} chars), skipping");
                return null;
            }

            try
            {
                // The same preparation the model path uses, written once — see the socle's Backends.
                var prepared = Backends.Prepare(textWithPlaceholders);
                if (prepared.NothingToSend) return null;

                string translation = null;
                switch (Config.translation_backend)
                {
                    case "google":
                        translation = TranslateWithGoogle(prepared.ToSend);
                        break;
                    case "deepl":
                        translation = TranslateWithDeepL(prepared.ToSend);
                        break;
                }

                // Validated and restored by the socle, as the Manager does for the same services.
                LineAnswer answer = LineTranslation.CheckServiceAnswer(prepared, translation);
                string excerpt = textWithPlaceholders.Substring(0, Math.Min(60, textWithPlaceholders.Length));

                switch (answer.Outcome)
                {
                    case LineOutcome.Translated:
                        if (answer.Repaired)
                            Adapter?.LogInfo($"[API] Repaired missing trailing [!nl] token(s), validation OK for: {excerpt}...");
                        return answer.Text;

                    case LineOutcome.Refused:
                        // A broken result must never reach the cache: it would be permanent.
                        _queue.NoteRefused(textWithPlaceholders);
                        Failures.Note(new FailedLine { Key = textWithPlaceholders, Source = textWithPlaceholders, Attempts = answer.Attempts });
                        Adapter?.LogWarning($"[API] Invalid placeholders ({string.Join("; ", answer.Attempts[0].Errors)}), left untranslated: {excerpt}...");
                        return null;

                    default:
                        return null;
                }
            }
            catch (Exception e)
            {
                Adapter?.LogWarning($"[API] Translation error: {Connectivity.ForLog(e)}");
                return null;
            }
        }



        /// <summary>
        /// Reserve the next capture-order index. Lock-protected because entries
        /// are created both from the worker thread (AddToCache) and the main
        /// thread (in-game editor); Monitor is re-entrant, so callers already
        /// holding lockObj are fine.
        /// </summary>
        private static long NextOrderIndex()
        {
            lock (lockObj)
            {
                return nextTranslationIndex++;
            }
        }

        /// <summary>
        /// Re-sync the capture-order counter with the current cache (max+1).
        /// Call after bulk cache replacements (merge apply): the other branch
        /// can bring in indices above our counter, and future captures must
        /// never reuse them. Never lowers the counter.
        /// </summary>
        public static void SyncOrderIndexCounter()
        {
            long highest = 0;
            foreach (var kvp in TranslationCache)
            {
                if (kvp.Value.Index.HasValue && kvp.Value.Index.Value > highest)
                    highest = kvp.Value.Index.Value;
            }
            lock (lockObj)
            {
                if (nextTranslationIndex <= highest)
                    nextTranslationIndex = highest + 1;
            }
        }

        /// <summary>
        /// Add a translation, to the file its tag says it belongs in.
        ///
        /// 🔴 **The tag IS the destination.** <see cref="ModUi.Tag"/> means the mod's own interface
        /// and goes to <see cref="ModUiCache"/>; everything else is the game's and goes to
        /// <see cref="TranslationCache"/>. One door, one rule, and it holds whatever route got
        /// here — which is the point: the leaks this replaced were all a caller that knew the
        /// answer and a writer that did not ask.
        /// </summary>
        /// <param name="original">Original text (key)</param>
        /// <param name="translated">Translated text (value)</param>
        /// <param name="tag">Tag: A=AI, H=Human, V=Validated, S=Skipped, M=the mod's interface</param>
        public static void AddToCache(string original, string translated, string tag = "A")
        {
            if (string.IsNullOrEmpty(original))
                return;

            // Allow empty translated value for capture-only mode (H tag with empty value)
            if (string.IsNullOrEmpty(translated) && tag != "H")
                return;

            bool toModUi = tag == ModUi.Tag;

            // Normalize line endings for cross-platform consistency
            string normalizedKey = NormalizeLineEndings(original);
            string normalizedValue = NormalizeLineEndings(translated ?? "");

            lock (lockObj)
            {
                var store = toModUi ? ModUiCache : TranslationCache;

                if (store.ContainsKey(normalizedKey))
                    return;

                // What the answer is refused for, decided with the replay and every engine
                // (Engine/TextAdmission); what is said about it stays here.
                var admission = TextAdmission.ForStore(normalizedKey, toModUi, _admissionFacts);
                if (admission == Admission.Template)
                {
                    LogInfo($"[TW-TEMPLATE] answer discarded, the game expands this in place: '{(normalizedKey.Length > 60 ? normalizedKey.Substring(0, 60) : normalizedKey)}'");
                    return;
                }
                if (admission == Admission.Head)
                {
                    // The one request that had left when its text was proved a head: refused once.
                    Router.ForgetWithdrawnHead(normalizedKey);
                    LogInfo($"[TW-HEAD] answer discarded, it was for the head of a reveal: '{(normalizedKey.Length > 60 ? normalizedKey.Substring(0, 60) : normalizedKey)}'");
                    return;
                }
                if (admission == Admission.AlreadyTarget)
                {
                    // Every route that creates an entry passes here, so the stack is logged — once
                    // per key: the caller that got this far is named, not guessed at.
                    if (DiagnosticOnce.First("Readback.store", normalizedKey))
                    {
                        Adapter.LogWarning($"[Readback] Refused to store a re-decorated translation as a new key: '{(normalizedKey.Length > 70 ? normalizedKey.Substring(0, 70) + "..." : normalizedKey)}'\n{Environment.StackTrace}");
                    }
                    return;
                }

                var entry = new TranslationEntry
                {
                    Value = normalizedValue,
                    Tag = tag ?? "A",
                    // The capture order is what the web editors sort by, so it is the GAME's
                    // counter. The interface is not in that list and never will be; numbering it
                    // from the same counter would leave gaps in the game's own sequence.
                    Index = toModUi ? (long?)null : NextOrderIndex()
                };

                // A machine line of the game in a file that has terms is linked to the terms its source cites, as a retranslation is
                // (Engine/LineWriter.Retranslated): the file keeps its links between two passes of the Manager. One trie walk over the
                // text (Common.LinkFinding); free for a file with no term (`_termKeys` is kept by event, nothing is built).
                if (!toModUi && entry.Tag == "A" && _termKeys.Count > 0)
                {
                    var linked = LineWriter.Retranslated(normalizedKey, null, normalizedValue, Terms(), WriterWorld());
                    if (linked.Refused == null)
                    {
                        entry.Value = linked.Value;
                        entry.Fields = linked.Fields;
                    }
                    else if (DiagnosticOnce.First("AddToCache.links", normalizedKey + "\u0001" + linked.Refused))
                        LogInfo($"[Links] '{(normalizedKey.Length > 40 ? normalizedKey.Substring(0, 40) + "…" : normalizedKey)}' stored without links: {linked.RefusedWords}");
                }

                // Asked BEFORE the line lands: this is the last instant at which the translation
                // has no line, and a target language that settles "on the first line" has to be
                // settled by the first line rather than by the second.
                bool firstGameLine = !toModUi && TranslationCache.Count == 0;

                store[normalizedKey] = entry;

                if (toModUi)
                {
                    modUiCacheModified = true;
                }
                else
                {
                    cacheModified = true;
                    ContentChanged();
                    // A new line may be a term that sentences cite and were waiting for.
                    LineChangedForLinks(normalizedKey);
                    if (firstGameLine) SettleTargetLanguageOnFirstLine();

                    // The running figure the screens show between two writes; the file recounts.
                    Store.NoteLocalEdit(normalizedKey, entry);
                }

                // Into the reverse index of the side this entry belongs to, never the other's — what the screen shows (a linked line's words hold markers).
                IndexTranslatedValue(normalizedKey, entry.ShownOrValue, toModUi);

                // Note: No longer clearing lastSeenText here.
                // OnTranslationComplete updates tracked components directly.
                // New components will be translated on their next scan cycle.

                // Patterns are built from the GAME's lines only: a pattern of ours matching a
                // game text is exactly the mixing this split removes.
                if (!toModUi && normalizedKey.Contains(PlaceholderPrefix))
                {
                    BuildPatternEntries();
                }

                if (DebugMode)
                    Adapter?.LogInfo($"[{(toModUi ? "ModUI+" : "Cache+")}] {normalizedKey.Substring(0, Math.Min(40, normalizedKey.Length))}... [{tag}]");
            }
        }



        /// <summary>
        /// Is there a usable translation for this SOURCE text?
        /// </summary>
        /// <param name="ownUI">
        /// True to ask about one of the mod's own labels, which lives in the interface file. The
        /// caller always knows which of the two it is holding — a game component or one of ours —
        /// so this is passed rather than guessed from the string.
        /// </param>
        public static bool HasCachedTranslation(string text, bool ownUI = false)
        {
            if (string.IsNullOrEmpty(text)) return false;

            var store = ownUI ? ModUiCache : TranslationCache;

            // Exact match as key
            if (store.TryGetValue(text, out var exact))
            {
                if (exact.IsEmpty || exact.Tag == "S") return false;
                // key==value with tag "A" = AI couldn't translate (source language text).
                // Exception: natural identity (only digits/punctuation/placeholders) is expected
                // to be identical — not an AI failure.
                // key==value with tag "V"/"H" = human validated, intentionally same text.
                if (exact.Value == text && exact.Tag == "A" && !IsNaturalIdentity(text)) return false;
                return true;
            }

            // Normalized match as key
            string normalized = NormalizeForCacheLookup(text);
            if (store.TryGetValue(normalized, out var norm))
            {
                if (norm.IsEmpty || norm.Tag == "S") return false;
                if (norm.Value == normalized && norm.Tag == "A" && !IsNaturalIdentity(normalized)) return false;
                return true;
            }

            // Text is already a known translation (reverse cache) — the component
            // already shows translated text and should have the clone font.
            string trimmed = normalized.TrimEnd();
            if (_readback.IsTarget(trimmed, ownUI))
                return true;

            return false;
        }

        /// <summary>
        /// Reverse cache lookup: given a translated string a component is displaying, find the SOURCE
        /// it was translated from. Enables restoring a component that received ALREADY-translated text
        /// (e.g. a title's shadow/duplicate layer copied from the main layer) and so never had an
        /// original stored (issue #21: such a component could not revert on disable). O(cache) scan —
        /// call only for the rare untracked-yet-translated component. Returns null if not found.
        /// </summary>
        public static string GetSourceForTranslation(string translatedText,
                                                     Dictionary<string, TranslationEntry> store = null)
        {
            if (string.IsNullOrEmpty(translatedText)) return null;
            string norm = NormalizeForCacheLookup(translatedText).TrimEnd();
            foreach (var kv in store ?? TranslationCache)
            {
                var entry = kv.Value;
                if (entry == null || entry.IsEmpty || entry.Tag == "S")
                    continue;
                if (entry.ShownOrValue == translatedText || NormalizeForCacheLookup(entry.ShownOrValue).TrimEnd() == norm)
                    return kv.Key;
            }
            return null;
        }

        public static string NormalizeForCacheLookup(string text)
        {
            // The key shape — one implementation, in TextGate. ⚠ isOwnUI is false here on purpose:
            // this probe has always lifted the variables out whichever side asked.
            return TextGate.KeyShape(text, isOwnUI: false, GameVariables.Instance, Config.normalize_numbers, out _, out _);
        }

        /// <summary>
        /// Put a text in front of the translation backend.
        ///
        /// Returns false when the text was turned away at the door — switched off, offline, too
        /// long, already in the target language. Every scanner path ignores that answer (a text
        /// refused here is simply left as it is on screen), but a caller that DELETED something to
        /// make room for the answer must know: see RemoveTranslationForRetranslate, which puts the
        /// previous translation back rather than leave the line with nothing.
        /// </summary>
        public static bool QueueForTranslation(string text, object component = null, bool isOwnUI = false)
        {
            // WHETHER the text may be asked at all is ONE decision (Engine/AiRefusal, read by every button that asks the AI too); what is said
            // about a refusal, once per text, and the tally of what this door met stay here, with the log.
            //
            // Capture-only mode needs the queue too: entries are stored as H+empty by the worker without any backend call.
            //
            // 🔴 **A file not in the language its lineage was published in.** Writing more in the file's language grows something that can never
            // be published; writing in the lineage's puts two languages in one file. There is no safe answer, so nothing new is made — while
            // everything the file already holds goes on being applied, so the game stays translated and playable.
            //
            // ⚠ At the single door rather than in the worker: refusing here also stops the capture mode, which would otherwise fill the file
            // with keys belonging to neither language. Google/DeepL require online mode.
            var why = WhyNotAsk(text, isOwnUI, needsAnswer: false, explicitRequest: false);
            if (AiAsk.IsStateRefusal(why))
            {
                if (why == AiRefusal.LanguageConflict && _languages.ShouldSayRefusal())
                    Adapter?.LogWarning($"[Languages] Not translating: {LanguageConflict}");
                return false;
            }

            // ⚠ Counted BEFORE the refusals below, so the tally covers every text this door meets
            // rather than only the ones it lets through. See NotePrivateUseShare.
            NotePrivateUseShare(text);

            // What the TEXT is refused for — one rule with the replay and every engine
            // (Engine/TextAdmission). What is said about a refusal stays here, with the log.
            if (why == AiRefusal.PresentationForms)
            {
                // The second way in (a game shipping its own shaping) is a real source this project
                // cannot translate yet: logged so the limitation is visible instead of silent.
                if (DiagnosticOnce.First("Queue.presentationForms", text))
                    LogWarning($"[Queue] Refused presentation-form text as a source key (own composed output, or a game already shipping shaped RTL — not translatable yet): '{(text.Length > 40 ? text.Substring(0, 40) + "…" : text)}'");
                return false;
            }
            if (why == AiRefusal.TooLong)
            {
                // Once per text: this runs on every scan, and a warning repeated forever is noise.
                // Silence would be worse — a line that never gets translated has to say why.
                if (_queue.NoteTooLong(text))
                    Adapter?.LogWarning($"[Queue] Text too long ({text.Length} chars, limit {Limits.AiTextLength}), left untranslated");
                return false;
            }
            if (why != AiRefusal.None) return false;

            // 🔴 The server has stopped answering. Nothing new goes in while one line is being asked
            // or waits — a queue filling behind a server that does not answer is work nobody will
            // get, and every entry would carry its own notice — but ONE at a time is let through,
            // and that one IS the next request: it is answered and everything resumes, or it runs
            // out of time and we are no worse off (BackendHold.Admits).
            //
            // ⚠ No timer of ours anywhere. The cadence of the retry is the ceiling itself, and what
            // lifts the state is an ANSWER. Refusing everything instead would be a deadlock:
            // nothing would ever ask again, so nothing would ever answer.
            if (!_hold.Admits(_queue.Count, isTranslating))
                return false;

            _queue.Submit(text, component, isOwnUI, out bool isNew, out int queueSize);

            if (isNew && (DebugMode || Config.debug_ai))
            {
                string preview = text.Length > 40 ? text.Substring(0, 40) + "..." : text;
                LogDebug($"[Queue] #{queueSize}: {preview}{(isOwnUI ? " (UI)" : "")}");
            }

            return true;
        }

        /// <summary>
        /// Whether this text may be asked of the translation backend NOW, and why not (<see cref="AiAsk.Why"/>, handed the mod's state).
        /// Read by the queue's door, by the door of a retranslation and by every button that asks the AI, so a button that cannot succeed says so
        /// before the click.
        /// </summary>
        /// <param name="needsAnswer">The caller waits for an answer (a retranslation): switched off refuses even in capture-only mode.</param>
        /// <param name="explicitRequest">A person asked for this very text: what the session gave up is asked again.</param>
        public static AiRefusal WhyNotAsk(string text, bool isOwnUI, bool needsAnswer, bool explicitRequest)
        {
            var state = new AiAskState
            {
                TranslationEnabled = Config != null && Config.IsTranslationEnabled,
                CaptureKeysOnly = Config != null && Config.capture_keys_only,
                LanguageConflict = LanguageConflict != null,
                BackendRequiresOnline = Config != null && Config.ActiveBackendRequiresOnline,
                OnlineMode = Config != null && Config.online_mode,
            };
            return AiAsk.Why(state, needsAnswer, text, isOwnUI, explicitRequest, _admissionFacts);
        }

        /// <summary>
        /// Main translation method - translate text from cache or queue for AI.
        /// Treats multiline text as a single unit to preserve context and ensure consistency.
        /// </summary>
        public static string TranslateText(string text)
        {
            // Switched off, or nobody has agreed to any of this yet
            if (!TranslationsActive)
                return text;

            if (string.IsNullOrEmpty(text))
                return text;

            if (IsNumericOrSymbol(text))
                return text;

            // Third door into translation, alongside the queue and the tracking path: this one
            // translates synchronously and so never met the guard placed on QueueForTranslation.
            // It is how target-language text kept being re-translated after that guard was added.
            if (IsAlreadyTargetText(text))
                return text;

            // No line splitting - treat multiline as single unit for context preservation
            string result = TranslateSingleText(text);
            if (result != text)
            {
                translatedCount++;
                // The GAME's index: this path has no component and no own-UI notion — it serves the
                // localization fallback, which only ever sees a game's own types.
                // Index straight away: the read-back happens within the same session, often within
                // the same frame, so waiting for the next cache load would miss the whole point.
                IndexTranslatedValue(text, result, ownUi: false);
            }
            return result;
        }

        /// <summary>
        /// The game's variables as <see cref="TextGate"/> asks for them. A thin face over the static
        /// <see cref="VariableManager"/>: no resolution here, only the two string transformations.
        /// </summary>
        private sealed class GameVariables : IVariableSubstitution
        {
            public static readonly GameVariables Instance = new GameVariables();
            public bool HasVariables => VariableManager.HasVariables;
            public string Extract(string text, out List<KeyValuePair<int, string>> extracted) => VariableManager.ExtractVariables(text, out extracted);
            public string Restore(string text, List<KeyValuePair<int, string>> extracted) => VariableManager.RestoreVariables(text, extracted);
        }

        /// <summary>What the worker needs to know about this moment, read once per item.</summary>
        private static WorkerContext WorkerContextNow() => new WorkerContext
        {
            CaptureOnly = Config.capture_keys_only,
            NormalizeNumbers = Config.normalize_numbers,
            Debug = Config.debug_ai,
            Backend = Config.translation_backend,
            RateLimitRetryDelay = Config.rate_limit_retry_delay,
            StrictSourceLanguage = Config.strict_source_language ? Config.GetSourceLanguage() : null,
            Variables = GameVariables.Instance,
            Cache = TranslationCache,
            Queue = _queue,
        };

        /// <summary>
        /// The worker's host on this runtime — see <see cref="IWorkerHost"/>. The backend is chosen
        /// here, the rate-limit flag the backends raise is read and reset here, and every effect a
        /// verdict calls for lands here.
        /// </summary>
        private sealed class WorkerHost : IWorkerHost
        {
            public static readonly WorkerHost Instance = new WorkerHost();

            public string Translate(string normalized, bool ownUi, out bool rateLimited)
            {
                string answer;
                // Asked again, of whoever answers now, while the settings keep changing under it
                // (AbandonRequestInFlight) — and not at all once translation is switched off.
                do
                {
                    answer = LineTranslation.IsTranslationService(Config.translation_backend)
                        ? TranslateWithAPI(normalized)
                        : TranslateWithAI(normalized, ownUi);   // LLM backend (default)
                }
                while (answer == null && TakeAbandoned() && Config.IsTranslationEnabled && !ShuttingDown);
                rateLimited = answer == null && _apiRateLimited;
                if (rateLimited) _apiRateLimited = false;
                return answer;
            }

            public void Store(string key, string value, string tag) => AddToCache(key, value, tag);

            public void Notify(string original, string shown, List<object> targets)
                => OnTranslationComplete?.Invoke(original, shown, targets);

            /// <summary>
            /// The elements that showed a line the AI gave up on, named by path so the Failures
            /// tab can offer to exclude them. On the main thread: a path is read from the
            /// transform, and the worker thread holds only the component references.
            /// </summary>
            public void Refused(string normalized, List<object> targets)
            {
                if (targets == null || targets.Count == 0) return;
                var held = new List<object>(targets);
                Host?.RunOnMainThread(() =>
                {
                    var paths = new List<string>();
                    foreach (var target in held)
                    {
                        var component = target as Component;
                        if (component == null || component.gameObject == null) continue;
                        paths.Add(GetGameObjectPath(component.gameObject));
                    }
                    Failures.AttachElements(normalized, paths);
                });
            }

            public bool Unreachable => _hold.Unreachable != ConnectionProblem.None;

            public void Backoff(float seconds)
            {
                // In small increments to respond to shutdown
                int delayMs = (int)(seconds * 1000);
                for (int i = 0; i < delayMs && !ShuttingDown; i += 100)
                    Thread.Sleep(Math.Min(100, delayMs - i));
            }

            public void Debug(string line) => Adapter?.LogInfo(line);
            public void Info(string line) => Adapter?.LogInfo(line);
            public void Warn(string line) => Adapter?.LogWarning(line);
        }

        public static string TranslateSingleText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            if (IsNumericOrSymbol(text))
                return text;

            // 🔴 The same ladder as the tracking path — exact, normalized, trimmed, pattern — in
            // Engine/TextGate.cs, where its order is held by cases. This door has no component and
            // no own-UI notion: it serves the localization fallback, which only ever sees the game.
            // (Until 2026-09-11 it carried its own copy, which had drifted; see the gate's remarks.)
            var look = TextGate.Lookup(text, isOwnUI: false, TranslationCache, Config.normalize_numbers, GameVariables.Instance, TryPatternMatch, DisplayMatch.For(TranslationCache));
            switch (look.Outcome)
            {
                case GateOutcome.Hit:
                    if (look.Stage != GateStage.Pattern) cacheHitCount++;
                    translatedCount++;
                    return look.Value;
                case GateOutcome.Known:
                    cacheHitCount++;
                    return text;
            }

            // The same miss path as the tracking door, with no component: nothing to hide,
            // nothing to reveal — see TextGate.ResolveMiss for the order.
            var miss = TextGate.ResolveMiss(text, isOwnUI: false, normalizedText: look.NormalizedText,
                gateOpen: MissGateOpen,
                skipTypewriting: false, skipQueueing: false,
                readback: _readback, stale: _stale, current: TranslationCache, normalizeNumbers: Config.normalize_numbers,
                host: Router.Gate, component: null);
            switch (miss.Kind)
            {
                case MissKind.AlreadyTarget:
                    skippedAlreadyTranslated++;
                    return text;
                case MissKind.Refreshed:
                    translatedCount++;
                    return miss.NewText;
                case MissKind.Gone:
                    _readback.MarkTarget(miss.TrimmedNormalized, ownUi: false);
                    return text;
                case MissKind.Retry:
                    // RefreshOnMiss is throttled to once per frame, so the recursion cannot loop.
                    return TranslateSingleText(text);
                case MissKind.Queue:
                    // queued, and composed when nothing translates (TextRouter.Unanswered)
                    return Router.Unanswered(text, null, false) ?? text;
                default:
                    return text;
            }
        }

        /// <summary>
        /// Translate with component tracking for async updates.
        /// Treats multiline text as a single unit to ensure proper component tracking.
        /// </summary>
        /// <param name="isOwnUI">If true, use UI-specific prompt for mod interface translation.</param>
        /// <summary>
        /// Translate a DYNAMIC own-UI label synchronously, at the moment the code sets it. For text the
        /// mod rewrites itself — a state button ("Apply (N)" / "Close"), a live counter, a status line —
        /// the async translation pipeline would RACE with the code (two writers on one Text), leaving it
        /// stuck or inconsistent. So the code translates HERE instead: cache hit → returns the translation
        /// immediately (numbers handled as placeholders, e.g. "Apply (NUM)"); cache miss → returns the
        /// English and queues it for next time. Returns English unchanged when translate_mod_ui is off, so
        /// the label follows the current language automatically (no separate restore needed). The label
        /// must be RegisterExcluded so the set_text patch doesn't translate it a second time.
        /// </summary>
        public static string TranslateOwnUIDynamic(string englishText, object component = null)
        {
            if (string.IsNullOrEmpty(englishText) || Config == null || !ShouldTranslateOwnUI)
                return englishText;

            string result = TranslateTextWithTracking(englishText, component, isOwnUI: true);

            // Submit explicitly on a miss. The shared path refuses to queue ANY own-UI text — an
            // anti-loop guard against our own translated writes coming back through the set_text
            // patch — so a code-owned label has no submitter at all: the whitelist refresh only
            // walks RegisterUIText'd components, and these labels are RegisterExcluded by contract.
            // Same direct-enqueue route as TranslatorUIManager.RetriggerOwnUIText.
            //
            // Once per text per session: an answer that yields no cache entry (backend returned
            // nothing) would otherwise leave the miss standing, and a label rewritten every frame
            // — the overlay status line — would re-submit forever.
            if (result == englishText && !IsOwnUITextKnown(englishText))
            {
                bool firstSubmission;
                firstSubmission = _queue.NoteOwnUiSubmitted(englishText);
                if (firstSubmission)
                    QueueForTranslation(englishText, component, isOwnUI: true);
            }

            return result;
        }

        /// <summary>
        /// True when the cache already holds an entry for this own-UI text, WHATEVER its verdict
        /// (translated, skipped, or "same as the source"). Deliberately not HasCachedTranslation,
        /// which answers "is there a usable translation" and stays false for a skipped or identical
        /// entry — a label written on every refresh would then be re-queued forever.
        /// </summary>
        private static bool IsOwnUITextKnown(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            // Same key shape as the storage path: line endings, then numbers as placeholders.
            // No variable extraction — own UI never goes through it (see the worker).
            string key = NormalizeLineEndings(text);
            if (Config != null && Config.normalize_numbers)
                key = ExtractNumbersToPlaceholders(key, out _);

            if (ModUiCache.ContainsKey(key)) return true;
            string trimmed = key.Trim();
            return trimmed != key && ModUiCache.ContainsKey(trimmed);
        }

        /// <summary>
        /// Translate with component tracking for async updates — the door every text of a
        /// component goes through. The decisions are Engine/TextRouter's (engine-agnostic, replayed
        /// by the routing corpus); what stays here is the log said once when translation is off.
        /// </summary>
        public static string TranslateTextWithTracking(string text, object component, bool isOwnUI = false, bool skipTypewriting = false, bool skipQueueing = false)
        {
            if (!TranslationsActive && _enableTranslationsLogOnce)
            {
                _enableTranslationsLogOnce = false;
                LogInfo(SetupCompleted
                    ? "[TranslatorCore] enable_translations=false, skipping translation"
                    : "[TranslatorCore] setup not completed yet, skipping translation until the wizard is done");
            }
            return Router.Translate(text, component, isOwnUI, skipTypewriting, skipQueueing);
        }

        /// <summary>
        /// The routing of every text a component shows — lookup, reveals held until they settle,
        /// texts built in parts, read-backs, late translations put back (Engine/TextRouter).
        /// </summary>
        internal static readonly TextRouter Router = ForgetByNumber.Tracked(new TextRouter(new RouterHost()), (router, id) => router.Forget(id));

        /// <summary>The facts TextAdmission reads, as this mod holds them.</summary>
        private static readonly IAdmissionFacts _admissionFacts = new AdmissionFacts();

        private sealed class AdmissionFacts : IAdmissionFacts
        {
            public bool IsExpandedInPlace(string text) => Router.IsExpandedInPlace(text);
            public bool IsAlreadyTarget(string text) => IsAlreadyTargetText(text);
            public bool IsReadback(string key, bool ownUi) => IsReadbackOfOwnTranslation(key, ownUi);
            public bool WasGivenUp(string text, bool ownUi)
                => _queue.WasRefused(TextGate.KeyShape(text, ownUi, GameVariables.Instance, Config.normalize_numbers, out _, out _));
            public bool IsWithdrawnHead(string key) => Router.IsWithdrawnHead(key);
        }

        /// <summary>
        /// What the router asks of Unity and of this mod, answered from the same places the code
        /// it came out of read them — see <see cref="ITextRouterHost"/>.
        /// </summary>
        /// <summary>
        /// Nothing translates the game's text (no backend): a line the miss path would send is composed from what the file
        /// knows instead, the other words as shown (TextRouter.Unanswered).
        /// </summary>
        private static bool KeepsUnknownWordsNow => Config != null && !Config.IsTranslationEnabled;

        /// <summary>
        /// Whether a miss is worth anything: translation on, capture on — and nothing translating at all, since the miss
        /// path's guards (ours read back, a reveal, a concat delta) are what make a line one to compose.
        /// </summary>
        private static bool MissGateOpen => Config.IsTranslationEnabled || Config.capture_keys_only || KeepsUnknownWordsNow;

        private sealed class RouterHost : ITextRouterHost
        {
            public int Frame => Time.frameCount;
            public float Now => Time.realtimeSinceStartup;

            public bool DebugMode => TranslatorCore.DebugMode;
            public bool TypewritingDetection => TranslatorCore.TypewritingDetection;
            public bool ConcatDetection => TranslatorCore.ConcatDetection;
            public bool TranslationsActive => TranslatorCore.TranslationsActive;
            public bool GateOpen => MissGateOpen;
            public bool KeepsUnknownWords => KeepsUnknownWordsNow;
            public bool NormalizeNumbers => Config.normalize_numbers;

            public IDictionary<string, TranslationEntry> GameStore => TranslationCache;
            public DisplayMatch GameDisplay => DisplayMatch.For(TranslationCache);
            public IDictionary<string, TranslationEntry> OwnUiStore => ModUiCache;
            public ReadbackIndex Readback => _readback;
            public StaleSnapshot Stale => _stale;
            public IVariableSubstitution Variables => GameVariables.Instance;
            public string MatchPattern(string text) => TryPatternMatch(text);
            public bool RefreshVariables() => VariableManager.RefreshOnMiss();
            public string SourceOf(string translation, bool ownUi) => GetSourceForTranslation(translation, ownUi ? ModUiCache : TranslationCache);
            public bool Withdraw(string text, Admission why) => TranslatorCore.Withdraw(text, why);

            // Followed per component: what is a Component. A UI Toolkit element is routed under
            // its own id by its caller, but was never followed through the lookup.
            public long IdOf(object component) => component is Component comp ? TypeHelper.GetInstanceID(comp) : -1;

            // A destroyed component has no place left: recognised by Unity's own equality.
            public string PlaceOf(object component)
                => component is Component comp && comp != null ? GetComponentPlace(comp) : null;

            public bool IsHidden(object component)
            {
                if (!(component is Component visComp)) return false;
                // Destroyed: nothing to see, and its gameObject would throw. Recognised, not caught.
                if (visComp == null) return false;
                return visComp.gameObject != null && !visComp.gameObject.activeInHierarchy;
            }

            public string GetText(object component) => TypeHelper.GetText(component);
            public void Write(object target, string text) => TextTargets.Write(target, text);
            public bool IsGone(object target) => target is UnityEngine.Object uobj && uobj == null;
            public object FindTarget(long id) => TranslatorPatches.FindTarget(id);
            public void StoreOriginal(object component, string original) => TranslatorScanner.StoreOriginalText(component, original);
            public string GetOriginal(object component) => TranslatorScanner.GetOriginalText(component);
            public void Showing(string text, object component) => FontManager.EnsureCharsInCloneAtlas(text, component);

            public void Queue(string text, object component, bool ownUi) => QueueForTranslation(text, component, ownUi);
            public void CountTranslated() => translatedCount++;
            public void CountCacheHit() => cacheHitCount++;
            public void CountAlreadyTranslated() => skippedAlreadyTranslated++;

            public void Log(string message) => LogInfo(message);
            void ITextRouterHost.LogWarning(string message) => TranslatorCore.LogWarning(message);
            void ITextRouterHost.LogDebug(string message) => TranslatorCore.LogDebug(message);

            // Which of the game's methods lays texts out: a diagnostic for the layout pass
            // (analyse/banc-routage-texte.md), once per component — the stack is extracted only then,
            // its cost bounded by the components, not by a count — and once per distinct stack.
            // ⚠ Unity's own stack extraction, not System.Diagnostics: on IL2CPP the game's frames are
            // native and only the engine can name them.
            private readonly HashSet<string> _layoutStacks = new HashSet<string>();

            public void LayoutPassSeen(object component, string fullText)
            {
                if (!DiagnosticOnce.First("Layout.component", IdOf(component).ToString())) return;
                string stack;
                try { stack = UnityEngine.StackTraceUtility.ExtractStackTrace(); }
                catch (Exception ex) { stack = $"(stack unavailable: {ex.GetType().Name}: {ex.Message})"; }
                if (!_layoutStacks.Add(stack)) return;
                string head = fullText.Length > 60 ? fullText.Substring(0, 60) + "…" : fullText;
                LogInfo($"[Layout] {Describe(component)} is laid out word by word by the game — '{head}'. Called from:\n{stack}");
                TextTrace.Layout(IdOf(component), fullText, stack);
            }

            public float? MeasureLine(object component, string line, float? atSize) => TextMeasure.Measure(component, line, atSize);

            public float? FontSizeOf(object component)
            {
                float size = TypeHelper.GetFontSize(component);
                return size >= 0f ? size : (float?)null;
            }

            public string Describe(object target)
            {
                // A destroyed component compares equal to null here (Unity's own equality), so its
                // gameObject is never touched: the type alone is described.
                var probeComp = target as Component;
                return probeComp != null
                    ? $"{probeComp.GetType().Name} '{probeComp.gameObject.name}'"
                    : (target != null ? target.GetType().Name : "no target");
            }
        }

        public static string TryPatternMatch(string text) => Patterns.Match(text);


        public static void ClearLastSeenText()
        {
            lastSeenText.Clear();
        }

        /// <summary>
        /// Clear all processing state caches to force re-evaluation of text.
        /// Call this when settings change (enable_translations, enable_ai, etc.)
        /// Does NOT clear the translation cache itself.
        /// </summary>
        public static void ClearProcessingCaches()
        {
            // Clear text tracking
            lastSeenText.Clear();

            // Clear Harmony patch cache
            TranslatorPatches.ClearCache();

            // Clear scanner processed cache
            TranslatorScanner.ClearProcessedCache();

            // Every text that matched no pattern is asked again (the settings may change what it is).
            Patterns.ForgetMisses();

            // Give validation-failed texts another chance (model/language may have changed) —
            // except the ones kept on file: those cost minutes each at every launch, and are
            // asked again only by hand, from the Failures tab (Retranslate), never by a reload.
            _queue.ForgetAllRefused();
            foreach (var line in Failures.All) _queue.NoteRefused(line.Key);

            // Clear user exclusion cache (instance IDs change between scenes)
            ClearUserExclusionCache();

            LogDebug("[TranslatorCore] Processing caches cleared - text will be re-evaluated");
        }

        public static bool HasSeenText(int id, string text, out string lastText)
        {
            return lastSeenText.TryGetValue(id, out lastText) && lastText == text;
        }

        public static void UpdateSeenText(int id, string text)
        {
            lastSeenText[id] = text;
        }

        public static void ClearSeenText(int id)
        {
            lastSeenText.Remove(id);
        }

        /// <summary>
        /// Everything a save needs, taken under the lock in one instant: the document with its
        /// metadata, a copy of the lines, and the serial that says how recent it is. The lines
        /// are copied entry by entry because an entry is mutable and the file is serialised
        /// later, possibly on another thread; a torn line would be valid JSON and wrong.
        /// </summary>
        private sealed class PreparedSave
        {
            public JObject Output;
            public Dictionary<string, TranslationEntry> Lines;
            public int Serial;
        }

        private static readonly object cacheFileLock = new object();
        private static readonly SaveOrder cacheSaveOrder = new SaveOrder();
        private static Task backgroundSave;

        /// <summary>
        /// Writes the translation file now, and returns once it is on disk. For the acts that
        /// need the file to exist when they go on — a fork, a merge, an upload, the shutdown, an
        /// edit session about to read it. The tick's periodic save is
        /// <see cref="SaveCacheInBackground"/>: same content, same file, off the main thread.
        /// </summary>
        public static void SaveCache()
        {
            PreparedSave prepared;
            lock (lockObj) { prepared = PrepareSave(); }
            if (prepared == null) return;

            WriteSave(prepared);

            // Live edit session: the host pushes the change to the browser editor
            // (debounced + hash-checked there, no-op otherwise)
            Host?.LocalFileChanged();
        }

        /// <summary>
        /// The tick's save: snapshot on the main thread, serialise and write on a worker.
        ///
        /// 🔴 Serialising the whole file on the main thread every thirty seconds is the mod's
        /// real ceiling, before any network cost: invisible at a few hundred kilobytes, seconds
        /// of frozen game at tens of megabytes, while an AI is filling the file. Only the copy
        /// of the lines stays on the main thread — references into a new dictionary, one small
        /// object per line — and the JObject, the text and the disk all move off it. One save
        /// in flight at a time: while it runs, the flag stays set and the next tick asks again.
        /// </summary>
        public static void SaveCacheInBackground()
        {
            PreparedSave prepared;
            lock (lockObj) { prepared = PrepareSave(); }
            if (prepared == null) return;

            // 🔴 **A save already in flight used to make this one give up** (2026-09-20), on the
            // reasoning that the tick would ask again — which it does, up to thirty seconds later,
            // and only while the flag still says so. That is fine for the tick's own rhythm and
            // wrong for a screen's Apply: what somebody just validated would sit in memory alone.
            // The request now QUEUES behind the one running instead of being dropped, and the
            // snapshot above is taken at once either way, so what gets written is what was applied.
            //
            // ⚠ Order is settled by SaveOrder, not by the queue: WriteSave refuses to overwrite a
            // newer file, so even out of order nothing older lands on top of something newer.
            var running = backgroundSave;

            backgroundSave = running == null || running.IsCompleted
                ? Task.Run(() => WriteAndTell(prepared))
                : running.ContinueWith(_ => WriteAndTell(prepared));
        }

        /// <summary>The worker's half of a save: the file, then the browser editor if one is open.</summary>
        private static void WriteAndTell(PreparedSave prepared)
        {
            WriteSave(prepared);
            Host?.LocalFileChanged();
        }

        /// <summary>
        /// What this translation IS — uuid, languages, game — written into a document. The file,
        /// the upload and the comparison all start here, so they cannot say three things.
        /// </summary>
        private static void WriteIdentityInto(JObject output)
        {
            output["_uuid"] = FileUuid;

            // 🔴 **What this translation IS, written into it.** A uuid has a source and a
            // target; they settle at the first line and publishing freezes them. Until
            // now only config.json held them — a preference standing in for a fact — so
            // restoring a backup restored lines without their language, and a file copied
            // anywhere arrived anonymous. See TranslationLanguages.
            //
            // ⚠ Only when SETTLED: "auto" is a mode, not a language, and writing it would
            // make the file claim an answer nobody gave.
            //
            // ⚠ Underscore keys are excluded from the content hash on both sides
            // (ContentHash.Of, Translation::hashFile), so this cannot make a single
            // installed mod believe the server moved. A mod too old to know the key drops
            // it on its next save — a loss of credit, never a breakage, exactly like
            // _forked_from.
            if (Languages.IsSettled(FileSourceLanguage))
                output["_source_language"] = FileSourceLanguage;
            if (Languages.IsSettled(FileTargetLanguage))
                output["_target_language"] = FileTargetLanguage;

            if (CurrentGame != null)
            {
                output["_game"] = new JObject
                {
                    ["name"] = CurrentGame.name,
                    ["steam_id"] = CurrentGame.steam_id
                };
            }
        }

        /// <summary>The settings sections that travel with the translation, each by the code that reads it back.</summary>
        private static void WriteSectionsInto(JObject output)
        {
            foreach (var section in SettingsSections.All)
            {
                var token = BuildSettingsSection(section);
                if (token != null)
                    output[SettingsSections.JsonKey(section)] = token;
            }
        }

        /// <summary>
        /// The translation as it is SENT — identity, settings, lines; never the sync stamps, which
        /// are this machine's business.
        ///
        /// 🔴 One builder for the upload and the comparison. The upload assembled its own copy and
        /// had lost the font rules on the way; the comparison sent the lines alone, so the site
        /// compared settings against a file that had none — "Fonts: 0 / 8" — and an exclusion
        /// added a minute earlier was nowhere to be seen (2026-09-17). What the file holds is
        /// what leaves this machine, section for section.
        /// </summary>
        /// <summary>
        /// Under this, nobody notices the pause; over it, the one line that says what it cost.
        /// Same threshold and same reasoning as the scanner's felt pass.
        /// </summary>
        private const double DocumentFeltMs = 100.0;

        public static JObject BuildTranslationDocument()
        {
            // 🔴 **Measured before being moved** (2026-09-19). Every caller hands this straight to
            // an async method AS AN ARGUMENT, so it runs on the calling thread before any await:
            // the upload even serializes it to a string on top. On a session holding 14 426 lines
            // that is a freeze the `async` signature hides, and the "Uploading…" label set just
            // before it is never drawn — the very shape of defect the variable scan had.
            //
            // ⚠ **Moving it to a Task.Run would displace the freeze, not remove it.** The lock
            // below guards TranslationCache, which the engine takes for every line it translates;
            // held for hundreds of milliseconds on a pool thread, the main thread would block on
            // it at the next translation — same stall, harder to find. Doing it properly means
            // snapshotting under the lock and building outside it, which is a real change to a
            // path that carries the file people publish. So: the number first.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int lines;

            var output = new JObject();
            lock (lockObj)
            {
                lines = TranslationCache?.Count ?? 0;
                WriteIdentityInto(output);
                WriteSectionsInto(output);
                // Sent as it was read: the site holds what the file holds.
                Store.WriteOtherMetadataInto(output);
                TranslationFileEntries.WriteInto(output, TranslationCache);
            }

            double ms = watch.Elapsed.TotalMilliseconds;
            if (ms >= DocumentFeltMs)
                LogWarning($"[BUILD-DOC] {ms:F0}ms on the calling thread for {lines} line(s) "
                           + "— the caller awaits AFTER this, so this part is a stall");
            return output;
        }

        /// <summary>The lines that hold a field of the format 2, as the socle reads them — what the stamp is judged on.</summary>
        private static IEnumerable<TranslationLine> LinesWithFields(Dictionary<string, TranslationEntry> lines)
        {
            foreach (var line in lines.Values)
                if (line.Fields != null) yield return line.ToLine();
        }

        /// <summary>The document and the snapshot, under <c>lockObj</c>. Null when it could not be built — said, and the flag kept.</summary>
        private static PreparedSave PrepareSave()
        {
            try
            {
                // A file that may hold work this session does not have is never written over:
                // a newer mod's, or one left unread (TranslationFileProtected).
                if (TranslationFileProtected) return null;

                // Counted here rather than trusted, so what the file says is true of the file.
                //
                // ⚠ _local_changes was going stale on disk, and it took an outside reader to
                // notice: in-game everything looked right because every panel reads the counter
                // in memory, while the file still claimed changes that had been published. The
                // cause was ordering — a save ran, and only afterwards did the ancestor move and
                // the count drop to zero, with nothing writing the file again.
                //
                // Recounting at the moment of writing removes the whole class of mistake: no
                // caller can leave the number behind, because the number is not carried here. It
                // also corrects a second, quieter error — the running counter is incremented on
                // every edit, so editing one line ten times counted ten changes.
                //
                // Cost: two walks of the dictionaries, against serialising the whole file, at
                // most once every thirty seconds.
                RecalculateLocalChanges();

                // Create output with metadata first, then sorted translations
                var output = new JObject();

                // Metadata
                output["_engine_version"] = CurrentEngineVersion;   // the stamp is set below, once the lines are copied (position kept)
                WriteIdentityInto(output);

                // _source (hash, main_hash, site_id), _forked_from, _local_changes — the stamps
                // as the store holds them, recounted just above.
                Store.WriteStampsInto(output);

                if (MetadataDirty)
                {
                    output["_metadata_dirty"] = true;
                }

                // Settings sections, built by the same code that reads and
                // replaces them (see the "Settings sections" region). An
                // empty section is omitted: its absence means "nothing set".
                WriteSectionsInto(output);

                // What this mod read and does not understand (_lists, a newer writer's names) goes
                // back as it came.
                Store.WriteOtherMetadataInto(output);

                // The lines as they stand this instant, copied: the document is finished and
                // written later, possibly on another thread, while the game goes on translating.
                var lines = new Dictionary<string, TranslationEntry>(TranslationCache.Count);
                foreach (var kvp in TranslationCache)
                    lines[kvp.Key] = kvp.Value.Clone();

                // 🔴 The format a file is STAMPED with is that of what it CONTAINS (Common.TranslationFormat.OfContent),
                // never the format this mod speaks: stamping Current would mark every file of the format 1 as 2 the
                // day Current moves, and close it to every older mod for nothing.
                output["_engine_version"] = TranslationFormat.OfContent(Store.HoldsGameLists, LinesWithFields(lines));

                // Cleared at the snapshot, not at the write: a change made while the file is
                // being written is a change the file does not hold, and the next tick must save.
                cacheModified = false;

                return new PreparedSave { Output = output, Lines = lines, Serial = cacheSaveOrder.Take() };
            }
            catch (Exception e)
            {
                Adapter?.LogError($"Failed to prepare the cache for saving: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Serialises and writes one prepared save — on whichever thread called. Writes are
        /// serialised on <c>cacheFileLock</c>, and an older save arriving after a newer one is
        /// skipped (<see cref="SaveOrder"/>) rather than putting older content back on disk.
        /// The file is replaced whole (<see cref="AtomicFile"/>), never truncated first.
        /// </summary>
        private static void WriteSave(PreparedSave prepared)
        {
            try
            {
                // The lines, sorted, in the shape reading gives back — the two are written
                // together in Engine/TranslationFileEntries so the round trip can be checked.
                TranslationFileEntries.WriteInto(prepared.Output, prepared.Lines);

                string json = prepared.Output.ToString(Formatting.Indented);

                lock (cacheFileLock)
                {
                    if (!cacheSaveOrder.MayWrite(prepared.Serial))
                    {
                        LogDebug($"[Cache] Save #{prepared.Serial} skipped: a newer one is already on disk");
                        return;
                    }
                    AtomicFile.WriteAllText(CachePath, json);
                }

                if (DebugMode)
                    Adapter?.LogInfo($"Saved {prepared.Lines.Count} cache entries with UUID: {FileUuid}");
            }
            catch (Exception e)
            {
                Adapter?.LogError($"Failed to save cache: {e.Message}");
                // What was not written is still owed: the next tick tries again.
                cacheModified = true;
            }
        }

        /// <summary>
        /// Creates a new fork by generating a new UUID.
        /// This effectively starts a new lineage separate from any existing server translation.
        /// The current translations are preserved but will be treated as a new upload.
        /// Call with languages from ServerState before it's reset (from downloaded translation).
        /// </summary>
        /// <param name="sourceLanguage">Source language of the forked translation</param>
        /// <param name="targetLanguage">Target language of the forked translation</param>
        public static void CreateFork(string sourceLanguage = null, string targetLanguage = null)
        {
            string oldUuid = FileUuid;

            // Store fork context with languages/game BEFORE resetting ServerState
            // This allows UploadPanel to skip UploadSetupPanel since we already know the context
            PendingFork = new ForkContext
            {
                SourceLanguage = sourceLanguage ?? ServerState?.SourceLanguage,
                TargetLanguage = targetLanguage ?? ServerState?.TargetLanguage,
                Game = CurrentGame
            };

            LogDebug($"[Fork] Context saved: {PendingFork.SourceLanguage} -> {PendingFork.TargetLanguage}, game={PendingFork.Game?.name}");

            // The moment is the store's (TranslationStore.Fork): where the work came from is
            // written down before the reset wipes the sync state; the count is what was actually
            // received, measured now because the original goes on growing; then a new uuid, no
            // server, no Main, every line local, and both ancestor files deleted. The fingerprint
            // ignores the uuid, which is the whole point — it is taken here because this is the
            // last instant the cache holds exactly what was copied.
            try
            {
                int dropped = Store.Fork(Guid.NewGuid().ToString(), CountResolvedEntries(),
                                         ComputeContentFingerprint(), TranslationCache.Count);
                LogDebug($"[Fork] Dropped {dropped} ancestor file(s)");
            }
            catch (Exception e)
            {
                // A file that would not go stays to be reloaded at the next launch — said loudly,
                // because that is exactly the state the fork exists to prevent.
                Adapter?.LogWarning($"Failed to drop the ancestors after forking: {e.Message}");
            }
            AncestorSettings = null;

            // Reset server state - we're starting fresh
            ServerState = new ServerTranslationState();

            // Save with new UUID
            SaveCache();

            Adapter?.LogInfo($"Created fork: old UUID {oldUuid} -> new UUID {FileUuid}");
        }

        /// <summary>
        /// Entries that hold a settled translation, the same way the website counts them: an
        /// empty capture is work identified, not work done, and mod-UI entries are never counted.
        /// </summary>
        private static int CountResolvedEntries()
        {
            int resolved = 0;
            foreach (var kvp in TranslationCache)
            {
                var entry = kvp.Value;
                if (entry == null || entry.Tag == "M") continue;
                if (entry.IsHumanEmpty || string.IsNullOrEmpty(entry.Value)) continue;
                resolved++;
            }
            return resolved;
        }

    }

    /// <summary>
    /// Context for a fork operation. Set before CreateFork() to preserve source translation info.
    /// Cleared after successful upload.
    /// </summary>
    public class ForkContext
    {
        public string SourceLanguage { get; set; }
        public string TargetLanguage { get; set; }
        public GameInfo Game { get; set; }
    }

    // ⚠ The mod's own `TranslationRole` enum lived here until 2026-09-07. It is the socle's
    // LineageRole now — same members, one meaning: this account's row, None when there is none.


    // TranslationEntry moved to TranslationEntry.cs — it has to be reachable from the checks
    // project, and this file references UnityEngine.

    /// <summary>
    /// Game identification info
    /// </summary>
    public class GameInfo
    {
        public string steam_id { get; set; }
        public string name { get; set; }
        public string folder_name { get; set; }

        /// <summary>
        /// What the game calls itself — Unity's `Application.productName` — or null when it does
        /// not say. ⚠ Deliberately NOT the same as <see cref="name"/>, which falls back to the
        /// folder: `HyperEchelon6vYY3`, `Forsaken.Frontiers.v1510`. The two are only told apart
        /// here, so anything that needs a name a human would recognise reads this one.
        /// </summary>
        public string product_name { get; set; }

        /// <summary>
        /// The studio Unity records beside it — `Application.companyName`.
        ///
        /// 🔴 **It is what turns a weak product name into an identity.** A game calling itself
        /// "Game" identifies nothing on its own; with the studio beside it, two machines looking at
        /// the same title agree without anybody typing anything. The site keeps the pair and
        /// resolves lookups with it, so a translation published from here stays findable from
        /// another install whatever the folder is called.
        /// </summary>
        public string company_name { get; set; }

        /// <summary>
        /// How the steam_id was detected: "steam_appid.txt", "appmanifest", or null if not detected
        /// </summary>
        public string detection_method { get; set; }

        /// <summary>
        /// The name a publication sends as `game_name`: what the game states, never the folder it
        /// sits in when it states something. ⚠ A method, not a property, so it is never written
        /// into a file this class is serialised to.
        ///
        /// 🔴 One definition for the upload AND the question asked before it (`GET games/adult`):
        /// the site resolves both the same way, and sent two different names it could answer about
        /// one game and file under another.
        /// </summary>
        public string PublishName() => product_name ?? name;
    }

    /// <summary>
    /// Per-font settings for translation.
    /// Stored in translations.json as _fonts for sharing with translations.
    /// </summary>
    public class FontSettings
    {
        /// <summary>
        /// Whether to translate text using this font.
        /// Set to false for bitmap fonts that can't display non-Latin characters.
        /// </summary>
        public bool enabled { get; set; } = true;

        /// <summary>
        /// System font name to use as fallback for missing glyphs.
        /// Only applies to TMP fonts that support fallback.
        /// </summary>
        public string fallback { get; set; }

        /// <summary>
        /// How right-to-left text aligns on components using this font: null or "mirror"
        /// (default — left becomes right and vice versa, what an RTL reader expects) or "keep"
        /// (the game's own alignment, for layouts built around one side). Per font and SHARED
        /// with the translation, like every setting in this class: one player fixing a game's
        /// RTL rendering fixes it for everyone who downloads the translation. Refinable per
        /// component through a font override rule.
        /// </summary>
        public string rtl_alignment { get; set; }

        /// <summary>
        /// The fallback the translator kept although it has no "_" — the character TextMesh Pro
        /// draws underlines, strikethroughs and highlights with, from the component's own font only —
        /// while this translation uses them (FontManager.Coverage). The translator's choice, shared
        /// with the translation: the corner asks no more for THIS fallback; another fallback is asked
        /// about again. The Fonts tab keeps saying it.
        /// </summary>
        public string decorations_accepted_without { get; set; }

        /// <summary>
        /// Font type detected: "TMP", "Unity", "TextMesh", "tk2d"
        /// </summary>
        public string type { get; set; }

        /// <summary>
        /// EFFECTIVE font size multiplier applied to translated text = the materialized product
        /// <c>(scale_auto ? design-scale : 1) × size_percent</c>. Kept materialized so the render
        /// pipeline reads one value AND an older mod (no scale_auto/size_percent support) still
        /// renders the right size. 1.0 = original size.
        /// </summary>
        public float scale { get; set; } = 1.0f;

        /// <summary>
        /// The translator's DELIBERATE size multiplier (the Fonts-tab slider), orthogonal to the
        /// auto design-scale. 1.0 = 100% (native). Kept for cross-script fit/readability (e.g. a
        /// CJK→Latin translation is much longer and may need down/up-sizing vs the HUD). Combines
        /// multiplicatively with the design-scale baseline. Absent in old JSON → migrated from the
        /// legacy <see cref="scale"/> at load (old translations stored the deliberate % there).
        /// </summary>
        public float size_percent { get; set; } = 1.0f;

        /// <summary>
        /// When true, the design-scale (replaced font's faceInfo.scale — matches the game font's
        /// native visual size) is folded into the effective <see cref="scale"/> as a baseline, on
        /// top of which <see cref="size_percent"/> still applies. Set on a freshly DETECTED
        /// TMP-family font (EnsureFontSettings); toggled by the user in the Fonts tab. Default
        /// false so entries loaded from an existing translation (field absent in old JSON) keep
        /// their stored scale — frozen translations are never re-scaled. See
        /// analyse/font-rendering-target-size.md (Phase B).
        /// </summary>
        public bool scale_auto { get; set; } = false;

        /// <summary>
        /// When true, the texts of this font stay on the GAME's lines: the step from one line to
        /// the next and the place of the first are those of the game's font at the game's size,
        /// whatever draws the letters (the replacement, at whatever <see cref="size_percent"/>).
        /// A menu written as one text stays beside the pointer the game moves by a fixed step; a
        /// title stays in the bar drawn for it. Off (absent in an existing translation): a line
        /// takes the heights of the font that draws it, at the size it is drawn — a script taller
        /// than the game's font needs that room (FontManager.GiveGameLines).
        /// </summary>
        public bool keep_lines { get; set; } = false;

        /// <summary>
        /// Number of times this font has been used for translation.
        /// Used to sort fonts by usage in the UI.
        /// </summary>
        public int usageCount { get; set; } = 0;

        /// <summary>
        /// Origin of this font: "game", "system", "custom", or null for legacy entries.
        /// Used to distinguish fonts with the same name from different sources.
        /// Null/missing in JSON is treated as legacy (unknown origin).
        /// </summary>
        public string origin { get; set; }
    }
}
