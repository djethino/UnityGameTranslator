using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UniverseLib;
using UniverseLib.Config;
using UniverseLib.Input;
using UniverseLib.Runtime;
using UniverseLib.UI;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.UI
{
    /// <summary>
    /// Update direction for translation sync notifications.
    /// </summary>
    public enum UpdateDirection
    {
        None,
        Download,
        Upload,
        Merge
    }

    /// <summary>
    /// Main UI manager for UnityGameTranslator using UniverseLib uGUI system.
    /// Replaces the IMGUI-based TranslatorUI.
    /// </summary>
    public static class TranslatorUIManager
    {
        public static UIBase UiBase { get; private set; }

        // UniverseLib's original UI font, captured at init — restored when the interface font is cleared.
        private static UnityEngine.Font _originalUIFont;
        private static string _originalUIFontFamily;   // its original family (to restore fontNames)
        private static bool _uiFontRebacked;            // true = IL2CPP reback path in effect (vs Mono object swap)
        private static string _rebackedChain;           // the chain the window font is rebacked to now (joined), null when not rebacked
        private static string _missingInterfaceFontReported; // font we already warned about (warn once per value)
        private static string _appliedWindowFont;            // the window font last applied ("" for none); null before the first
        // The interface font is applied before the first panel, and again at the first show with the
        // mod-UI translation: custom fonts may only be loaded by then, and the translation worker
        // only runs by then.
        private static bool _uiFontBootstrapped;

        private static bool _initialized;
        public static bool IsInitialized => _initialized;

        private static bool _lastPanelVisibleState; // Track panel state for EventSystem and cursor management

        // True while the mod's interface owns the game's input. Follows the panels, but lags them
        // on the way down until the mouse is idle — see the handover in UpdateUI.
        private static bool _uiHoldsInput;

        // Update notification state
        public static bool HasPendingUpdate { get; set; } = false;
        public static TranslationCheckResult PendingUpdateInfo { get; set; } = null;
        public static UpdateDirection PendingUpdateDirection { get; set; } = UpdateDirection.None;
        public static bool NotificationDismissed { get; set; } = false;

        // Mod update notification state
        public static bool HasModUpdate { get; set; } = false;
        public static ModUpdateInfo ModUpdateInfo { get; set; } = null;
        public static bool ModUpdateDismissed { get; set; } = false;

        // SSE sync stream
        private static SseClient _syncSseClient;
        public static SseConnectionState SyncConnectionState { get; private set; } = SseConnectionState.Disconnected;

        /// <summary>
        /// Whether a stream is meant to be up at all.
        ///
        /// ⚠ **"Disconnected" answers two different questions**, and only one of them is worth
        /// showing: a link that dropped is news, never having opened one is not. Most players are
        /// in the second case — no published line of their own, so nothing to watch — and telling
        /// them the website is unreachable would be false.
        /// </summary>
        public static bool SyncStreamWanted => _syncSseClient != null;

        /// <summary>
        /// Seconds until the stream tries again, while it is between two attempts.
        ///
        /// ⚠ Zero when there is nothing to wait for — no stream, or one that is up. The screen uses
        /// it to say which of two moments a dropped link is in; see SseClient.NextAttemptUtc.
        /// </summary>
        public static int SyncRetryInSeconds => _syncSseClient?.RetryInSeconds ?? 0;

        /// <summary>
        /// Whether comparing this file with its published version is something that can be done.
        ///
        /// 🔴 **One condition, read by both screens that offer it.** The main panel and the sync
        /// notification are never on screen together — the notification stands down while a panel
        /// is open — so they are the same control seen in two places, not two doors. What must not
        /// happen is the two drifting: a button offered in the corner under conditions the panel
        /// would refuse leads to a page the server will not build.
        ///
        /// It takes three things, and each is a different refusal: a published version to compare
        /// against, that version being OURS (there is nothing to compare with somebody else's — the
        /// answer there is Branch or Fork), and something of our own that differs from it.
        /// </summary>
        public static bool CanCompareWithServer
        {
            get
            {
                var state = TranslatorCore.ServerState;
                return state != null
                       && state.Exists
                       && state.SiteId.HasValue
                       && state.IsOwner
                       && (TranslatorCore.LocalChangesCount > 0 || ServerCopyMoved);
            }
        }

        /// <summary>
        /// The published copy moved and nothing here did — the socle's Download verdict, from the
        /// same facts the Main's card reads. An owner in that state has something to LOOK AT
        /// before taking it in, which is what the comparison is for; the compare button used to
        /// wait for local changes, so a copy published from another machine could only be taken
        /// blind.
        /// </summary>
        public static bool ServerCopyMoved
        {
            get
            {
                var state = TranslatorCore.ServerState;
                if (state == null || !state.Exists || string.IsNullOrEmpty(state.Hash)) return false;
                return Sync.Decide(TranslatorCore.ComputeContentHash() ?? "", state.Hash,
                                   TranslatorCore.LastSyncedHash ?? "",
                                   TranslatorCore.LocalChangesCount > 0 || TranslatorCore.MetadataDirty)
                       == SyncDirection.Download;
            }
        }

        /// <summary>
        /// Which way a comparison opened now writes: into this file when only the site moved,
        /// onto the site otherwise. The page is the same; what Apply does is not.
        /// </summary>
        public static bool ComparisonGoesToLocal => ServerCopyMoved;

        /// <summary>Both sides moved since the last sync — the socle's Merge verdict, from the same facts.</summary>
        public static bool BothMoved
        {
            get
            {
                var state = TranslatorCore.ServerState;
                if (state == null || !state.Exists || string.IsNullOrEmpty(state.Hash)) return false;
                return Sync.Decide(TranslatorCore.ComputeContentHash() ?? "", state.Hash,
                                   TranslatorCore.LastSyncedHash ?? "",
                                   TranslatorCore.LocalChangesCount > 0 || TranslatorCore.MetadataDirty)
                       == SyncDirection.Merge;
            }
        }

        private static string _countingRemoteFor;
        private static string _countedRemoteFor;
        private static int _countedRemote, _countedHere, _countedDiffering;

        /// <summary>
        /// The copy fetched to count, kept until the update that needs it: taking the update or
        /// merging it used to fetch the same file again. Held by its hash — served only while it
        /// is the version the site still holds — and dropped once served or superseded.
        /// </summary>
        private static TranslationDownloadResult _countedCopy;

        /// <summary>
        /// The published copy for an update: the one already read to count when it is still the
        /// site's version, fetched otherwise. Same result shape either way.
        /// </summary>
        private static async Task<TranslationDownloadResult> FetchPublishedCopy(int siteId, string expectedHash)
        {
            var held = _countedCopy;
            if (held != null && !string.IsNullOrEmpty(expectedHash)
                && string.Equals(held.FileHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                _countedCopy = null;
                TranslatorCore.LogDebug("[Sync] Update served from the copy read to count");
                return held;
            }
            return await ApiClient.Download(siteId, update: true);
        }

        /// <summary>
        /// The count on the Compare button: how many lines the comparison page will list — every
        /// line that differs between this file and the published copy, once counted from that
        /// copy; this machine's own count of what changed since the sync until then. Null when
        /// nothing differs, so the button carries no number.
        /// </summary>
        public static int? CompareCount
        {
            get
            {
                var state = TranslatorCore.ServerState;
                int n = state != null && state.LinesChangedFor == state.Hash && state.LinesDifferingFromCopy is int differing
                    ? differing
                    : TranslatorCore.LocalChangesCount + (state?.LinesChanged ?? 0);
                return n > 0 ? n : (int?)null;
            }
        }

        /// <summary>
        /// How many lines the published copy changed since this machine last synced — counted
        /// here, from the copy fetched once per server hash, because the site only says THAT it
        /// moved and somebody asked "what changes?" before deciding. Nothing is written: the copy
        /// is read, counted against this file and its ancestor, and dropped. The screens say
        /// "moved" until the count arrives, then the count.
        ///
        /// ⚠ Only for this account's own row: the site does not count an author fetching their
        /// own file as a download, and it would count anybody else's.
        /// </summary>
        public static void EnsureRemoteChangesCounted()
        {
            var state = TranslatorCore.ServerState;
            if (state == null || !state.Exists || !state.IsOwner || !state.SiteId.HasValue || string.IsNullOrEmpty(state.Hash)) return;
            if (state.LinesChangedFor == state.Hash || _countingRemoteFor == state.Hash) return;
            if (string.Equals(state.Hash, TranslatorCore.LastSyncedHash, StringComparison.OrdinalIgnoreCase)) return;

            // Counted already for this hash, on a state the sync stream has since replaced: the
            // answer is the same, and the copy is not fetched a second time for it.
            if (_countedRemoteFor == state.Hash)
            {
                state.LinesChanged = _countedRemote;
                state.LinesChangedHere = _countedHere;
                state.LinesDifferingFromCopy = _countedDiffering;
                state.LinesChangedFor = state.Hash;
                return;
            }
            if (!TranslatorCore.Config.online_mode) return;

            _countingRemoteFor = state.Hash;
            _ = CountRemoteChangesAsync(state);
        }

        private static async Task CountRemoteChangesAsync(ServerTranslationState state)
        {
            try
            {
                var result = await ApiClient.Download(state.SiteId.Value, update: true);
                if (!result.Success || string.IsNullOrEmpty(result.Content))
                {
                    TranslatorCore.LogWarning($"[Sync] Could not fetch the published copy to count its changes: {result.Error}");
                    return;
                }

                var remote = TranslatorCore.ParseTranslationsFromJson(result.Content);
                RunOnMainThread(() =>
                {
                    // Superseded while the copy travelled: the next refresh asks again.
                    if (!ReferenceEquals(TranslatorCore.ServerState, state)) return;

                    // Kept for the update this count announces; a copy of another version is
                    // replaced, never served.
                    _countedCopy = string.Equals(result.FileHash, state.Hash, StringComparison.OrdinalIgnoreCase) ? result : null;

                    // The merge classifies every key: a line both sides added identically is
                    // Unchanged, and counts nowhere — the comparison page will not list it either.
                    var stats = TranslationMerger.MergeWithTags(TranslatorCore.TranslationCache, remote, TranslatorCore.AncestorCache).Statistics;
                    // ⚠ A deletion counts on the side that made it, and a line gone from BOTH is
                    // no difference: counting every deletion as the site's announced lines "changed
                    // there" between two identical files, beside a card saying Up to date.
                    int there = stats.RemoteAddedCount + stats.RemoteUpdatedCount + stats.DeletedThereCount;
                    int here = stats.LocalOnlyCount + stats.LocalModifiedCount + stats.DeletedHereCount;
                    state.LinesChanged = there + stats.ConflictCount;
                    state.LinesChangedHere = here + stats.ConflictCount;
                    state.LinesDifferingFromCopy = here + there + stats.ConflictCount;
                    state.LinesChangedFor = state.Hash;
                    _countedRemoteFor = state.Hash;
                    _countedRemote = state.LinesChanged.Value;
                    _countedHere = state.LinesChangedHere.Value;
                    _countedDiffering = state.LinesDifferingFromCopy.Value;
                    TranslatorCore.LogInfo($"[Sync] Against the published copy: {state.LinesChangedHere} line(s) differ here, {state.LinesChanged} there, {state.LinesDifferingFromCopy} in all");

                    Intents.StateChanged();
                    StatusOverlay?.RefreshOverlay();
                });
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Sync] Could not count the published copy's changes: {e.Message}");
            }
            finally
            {
                _countingRemoteFor = null;
            }
        }

        // Panels
        public static Panels.WizardPanel WizardPanel { get; private set; }
        public static Panels.MainPanel MainPanel { get; private set; }
        public static Panels.OptionsPanel OptionsPanel { get; private set; }
        public static Panels.LoginPanel LoginPanel { get; private set; }
        public static Panels.UploadPanel UploadPanel { get; private set; }
        public static Panels.UploadSetupPanel UploadSetupPanel { get; private set; }
        public static Panels.MergePanel MergePanel { get; private set; }

        /// <summary>This game's translation as it stood at earlier moments.</summary>
        public static Panels.BackupsPanel BackupsPanel { get; private set; }
        public static Panels.StatusOverlay StatusOverlay { get; private set; }
        public static Panels.ConfirmationPanel ConfirmationPanel { get; private set; }
        public static Panels.SettingsChoicePanel SettingsChoicePanel { get; private set; }
        public static Panels.InspectorPanel InspectorPanel { get; private set; }
        public static Panels.TranslationParametersPanel TranslationParamsPanel { get; private set; }
        /// <summary>The one window's bar of sections — not a screen: placed beside the section up (TickSectionBar).</summary>
        public static Panels.SectionBarPanel SectionBar { get; private set; }

        /// <summary>
        /// Which screen is up and the rules of their sequence (Engine/Screens.cs). Every panel is
        /// registered here under its ScreenId; a panel that wants another screen emits an intent
        /// (UI/Intents.cs), never names the panel. Null until CreatePanels has run.
        /// </summary>
        public static ScreenRouter Screens { get; private set; }

        /// <summary>
        /// List of all interactive panels (excludes StatusOverlay which is a notification overlay).
        /// Used for centralized panel state management.
        /// </summary>
        private static readonly List<Panels.TranslatorPanelBase> _interactivePanels = new List<Panels.TranslatorPanelBase>();

        /// <summary>
        /// Execute an action on the main Unity thread.
        /// Essential for IL2CPP builds where async continuations run on background threads.
        /// Safe to call from any thread - if already on main thread, executes immediately via coroutine.
        /// </summary>
        /// <summary>
        /// Run an async block as a fire-and-forget on the SynchronizationContext
        /// of the caller, with a top-level try/catch that prevents unobserved
        /// exceptions from escaping to the host runtime (where they may crash
        /// Unity / IL2CPP).
        ///
        /// Use this instead of declaring `async void` methods. The original
        /// `async void` pattern exposes the entire mod to silent process crashes
        /// whenever an exception escapes — typical when an HTTP call fails, the
        /// server returns malformed JSON, or any UI lookup hits an unexpected
        /// null.
        ///
        /// Example:
        ///   private void OnButtonClicked() =&gt; TranslatorUIManager.RunSafe(
        ///       async () =&gt; { ... await something ...; },
        ///       nameof(OnButtonClicked));
        /// </summary>
        public static async void RunSafe(Func<Task> work, string context = null)
        {
            if (work == null) return;
            try
            {
                await work();
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[{context ?? "RunSafe"}] {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
            }
        }

        // Thread-safe queue of actions to execute on the main thread.
        // Drained by DrainMainThreadQueue() called every frame from
        // TranslatorCore.OnUpdate (itself called by every adapter's frame
        // callback). The previous implementation called Unity's StartCoroutine
        // directly, which throws "can only be called from the main thread"
        // when invoked from a background thread (typical IL2CPP situation
        // after an HTTP await). The throw bubbled up to async void callers
        // and crashed the process silently.
        private static readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

        public static void RunOnMainThread(Action action)
        {
            if (action == null) return;
            _mainThreadQueue.Enqueue(action);
        }

        /// <summary>
        /// Drain queued actions on the main thread. Each action runs inside try/catch
        /// so a faulty callback does not kill the entire batch nor surface as an
        /// unobserved exception.
        /// </summary>
        public static void DrainMainThreadQueue()
        {
            // Snapshot count first so a callback that re-enqueues itself
            // doesn't make this loop run unbounded for a frame.
            int budget = _mainThreadQueue.Count;
            while (budget-- > 0 && _mainThreadQueue.TryDequeue(out var action))
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    TranslatorCore.LogError($"[UIManager] RunOnMainThread callback error: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
                }
            }

            // Polled update check, when the player did not ask for a live stream
            try
            {
                TickSyncCheck();
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Sync] Update check tick failed: {e.Message}");
            }

            // Live edit session housekeeping (debounced pushes, browser grace timer)
            try
            {
                TickEditSession();
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[UIManager] TickEditSession error: {e.Message}");
            }
        }

        /// <summary>
        /// Run an action after a delay (in seconds).
        /// </summary>
        public static void RunDelayed(float seconds, Action action)
        {
            if (action == null) return;
            RuntimeHelper.StartCoroutine(RunDelayedCoroutine(seconds, action));
        }

        private static IEnumerator RunDelayedCoroutine(float seconds, Action action)
        {
            // ⚠ Realtime, not scaled: WaitForSeconds stops dead at timeScale 0, so every deferred
            // action of ours would freeze along with the game the moment the pause option is used.
            // Nothing here is game time — these are UI delays.
            yield return new WaitForSecondsRealtime(seconds);
            try
            {
                action();
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[UIManager] RunDelayed error: {e.Message}");
            }
        }

        /// <summary>
        /// Initialize the UI system. Called from TranslatorCore after UniverseLib is ready.
        /// </summary>
        public static void Initialize()
        {
            if (_initialized)
                return;

            // The engine's host, from here on: every fact the engine states lands on this class
            // through EngineHostAdapter, never by name.
            TranslatorCore.AttachHost(new EngineHostAdapter());

            TranslatorCore.LogInfo("[UIManager] Initializing UniverseLib...");

            ApiClient.OnAuthenticationRejected += HandleAuthenticationRejected;

            // Drive the ENTIRE UniverseLib color palette from our UIStyles theme, so every UI color is
            // controlled from ONE place (the plugin). Runs before any panel is built. Elements created
            // by UniverseLib itself (toggles/checkboxes, sliders, default buttons, dropdowns, inputs)
            // now follow the theme too — previously only DefaultLayoutBackground was wired, so e.g. the
            // unchecked checkbox stayed on UniverseLib's own hardcoded default.
            // Same idea for the SHAPE of things, and it has to happen before the palette is used:
            // UniverseLib rounds a control by putting a sprite on the Image it is about to create,
            // so a shape supplied later would only reach whatever is built after it. uGUI has no
            // border-radius, hence a drawn 9-slice sprite — see UIShapes for why it is drawn here
            // rather than in the fork. Nothing supplied means square corners, i.e. yesterday.
            UIShapes.Initialize();

            UIFactory.Colors.DefaultLayoutBackground = UIStyles.ViewportBackground;
            UIFactory.Colors.DefaultLayoutPadding = new Vector4(
                UIStyles.SmallSpacing, UIStyles.SmallSpacing,
                UIStyles.SmallSpacing, UIStyles.SmallSpacing);
            UIFactory.Colors.PanelBackground       = UIStyles.CardBackground;
            UIFactory.Colors.SlightBackground      = UIStyles.ItemBackground;
            UIFactory.Colors.DarkBackground        = UIStyles.PanelBackground;
            UIFactory.Colors.TitleBarBackground    = UIStyles.TabBarBackground;
            UIFactory.Colors.Accent                = UIStyles.ButtonPrimary;
            UIFactory.Colors.AccentHighlight       = UIStyles.ButtonHover;
            UIFactory.Colors.AccentPressed         = UIStyles.AccentPressed;
            UIFactory.Colors.ButtonNormal          = UIStyles.ButtonSecondary;
            UIFactory.Colors.ButtonHighlight       = UIStyles.InputBackground;
            UIFactory.Colors.ButtonPressed         = UIStyles.ButtonPressed;
            UIFactory.Colors.SliderBackground      = UIStyles.SliderBackgroundColor;
            UIFactory.Colors.SliderFill            = UIStyles.SliderFillColor;
            UIFactory.Colors.SliderHandle          = UIStyles.SliderHandleColor;
            UIFactory.Colors.InputBackground       = UIStyles.InputBackground;
            UIFactory.Colors.InputBorder           = UIStyles.InputBorderColor;
            UIFactory.Colors.PlaceholderText       = UIStyles.TextMuted;
            UIFactory.Colors.ToggleBackground      = UIStyles.CheckboxUnchecked;
            UIFactory.Colors.ToggleCheckmark       = UIStyles.CheckboxCheckmark;
            UIFactory.Colors.ToggleBorder          = UIStyles.CheckboxBorder;
            UIFactory.Colors.DropdownBackground    = UIStyles.DropdownBackground;
            UIFactory.Colors.DropdownItemNormal    = UIStyles.DropdownItemNormal;
            UIFactory.Colors.DropdownItemHighlight = UIStyles.DropdownItemHighlight;

            // UniverseLib finds its children the way the mod does (TransformFind: Unity 2023.1+ IL2CPP).
            UniverseLib.Utility.UnityHelpers.FindChild = TransformFind.Path;
            UniverseLib.Utility.UnityHelpers.NewGameObject = EngineStrings.NewGameObject;

            // What the input strategies find (actions read, controllers switched) is said under
            // Debug logging only, like the mod's own diagnostics.
            UniverseLib.Input.InputCapture.Verbosity = () => TranslatorCore.DebugMode;

            // Use per-game setting for EventSystem override (stored in translations.json as _settings.disable_eventsystem_override)
            // Default is false (UniverseLib CAN override). Set to true in translations.json if the game's UI animations break.
            Universe.Init(1f, OnUniverseLibInitialized, LogHandler, new UniverseLib.Config.UniverseLibConfig
            {
                Disable_EventSystem_Override = TranslatorCore.DisableEventSystemOverride, // Per-game setting, requires restart
                Force_Unlock_Mouse = false, // We manage cursor ourselves to avoid unlocking when only StatusOverlay is shown
                Allow_UI_Selection_Outside_UIBase = true, // Don't block game's UI navigation when our overlay is shown
                Unhollowed_Modules_Folder = null
            });
        }

        private static void OnUniverseLibInitialized()
        {
            TranslatorCore.LogInfo("[UIManager] UniverseLib initialized, creating UI...");

            UiBase = UniversalUI.RegisterUI("UnityGameTranslator", UpdateUI);

            // Register the mod's top-level UI root for hierarchy-based own-UI detection.
            // Every mod panel, overlay and popup is a descendant of this root, so
            // IsOwnUIByHierarchy identifies ALL our UI no matter when (or whether) an
            // individual label calls RegisterUIText/RegisterExcluded. This closes the leak
            // window where a runtime label (e.g. a corner-overlay notification) set its text
            // — and thus exposed its font "arial" — before its registration ran, letting the
            // mod's own font leak into the game's font map.
            if (UiBase?.RootObject != null)
                TranslatorCore.RegisterPanelRoot(UiBase.RootObject);

            // Remember UniverseLib's original UI font so we can restore it if the user clears
            // the interface font. Captured before any panel is created.
            if (_originalUIFont == null)
                _originalUIFont = UniversalUI.DefaultFont;

            // Answer, per frame and per kind, whether the game's input belongs to us right now.
            // Asked by UniverseLib at each read, so it follows the panels with no state of ours to
            // keep in sync — the bug that a cached "are we open?" flag always ends up producing.
            UniverseLib.Input.InputCapture.ShouldCapture = ShouldCaptureInput;
            // Independent of the capture switches: a game asking "is the pointer over UI?" must
            // hear yes while our window owns it, so it dismisses the click instead of keeping it.
            // ⚠ Gated on the MENUS option specifically: what this governs is whether the game's
            // own interface still answers the pointer, not whether the game may read a click.
            // Ungated, it answered "the pointer is on UI" to a game asking whether it should
            // handle its own hover — so the game's hover died with every option switched off, and
            // nothing in the interface could account for it.
            UniverseLib.Input.InputCapture.UiOwnsPointer =
                () => _uiHoldsInput && TranslatorCore.CaptureGameMenus;

            // Our canvases that live outside UniverseLib's root: the click absorber, and the
            // inspector's highlight overlay. Both must answer the pointer, not be silenced with
            // the game's.
            UniverseLib.Input.InputCapture.OwnsRaycaster = caster =>
                caster != null && TranslatorCore.IsOwnUIByHierarchy(caster);

            // A click that closes a panel must not also reach the game behind it. Two frames for
            // the panel to go away, six before the game gets its input back — about 30 ms and
            // 100 ms, neither of which anybody can feel, and both well clear of the single frame
            // that theory says is needed. Established by pulling them apart to 1 s and 10 s until
            // the leak stopped, then closing the gap; see analyse/input-capture-and-priority.md.
            UniverseLib.UI.Panels.PanelBase.CloseDelayFrames = 2;

            // Single source of truth for the per-frame tick: run OnUpdate (feeds the scanner's
            // adaptive frame-time budget, persists cache) and Scan (applies pending translations
            // + scans the scene) inside a permanent coroutine, plus the main-thread queue drain
            // on every frame. We intentionally do NOT also tick from each mod loader's Update()
            // callback — that would double-call. The coroutine works even in games whose host
            // suppresses our MonoBehaviour.Update (one was observed to do so) because Unity
            // drives coroutines through a separate path hosted by UniverseLib's own runtime,
            // which is proven to tick wherever our UI already works.
            //
            // ⚠ STARTED BEFORE THE PANELS, and that ordering is load-bearing. Translating a game
            // needs no window: when a panel constructor threw, CreatePanels() aborted and took
            // the tick down with it, so a cosmetic bug became a mod that translated nothing.
            // The tick asks TranslatorCore.SetupCompleted before touching the game, so starting
            // it early grants nothing the player has not agreed to.
            try
            {
                RuntimeHelper.StartCoroutine(MainTickLoop());
                TranslatorCore.LogInfo("[UIManager] Main tick coroutine started");
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[UIManager] Failed to start main tick coroutine: {e.GetType().Name}: {e.Message}");
            }

            // 🔴 Before the panels: building them already asks the site (the library, the state of
            // this translation). Restored after them, those first calls went out without the
            // token — a 401 on the library, and a state asked for anonymously, which left the
            // corner waiting to know who "you" were until the next scheduled check, an hour later.
            RestoreAccount();

            // 🔴 The window's font BEFORE the first label exists. Applied only at the first opening of
            // the window, the interface font found an atlas already filled by the corner and every
            // panel built at start: where fonts cannot be made it is rebacked over that atlas, whose
            // glyphs stay those of the old backing until rebuilt — the window drew wrong letters
            // for seconds, until something redrew it (2026-10-01). Before any label, the atlas is
            // empty and every glyph is drawn from the chosen font from the first.
            ApplyInterfaceFont();

            CreatePanels();

            // Before the panels would need it and once for the process: a retranslation the
            // browser asked for is answered here, not by any panel.
            TranslatorCore.OnRetranslateFinished += OnRetranslateFinishedForBrowser;

            _initialized = true;

            // The engine's listeners (the patches replay the font replacements they held back).
            TranslatorCore.NotifyHostReady();

            // Initialize UI state based on config
            InitializeUIState();
        }

        /// <summary>
        /// Does the game's input belong to us at this instant?
        ///
        /// Deliberately NOT "is any of our UI showing". Three states, not two:
        ///
        /// - <b>Nothing open</b> — the game owns everything. Obviously.
        /// - <b>Only the corner overlay</b> — still the game's. A notification is something you
        ///   glance at while playing; taking the controls away to show one would be an ambush, and
        ///   the overlay is not even clickable. This is why the test is AnyPanelVisible() and not
        ///   UniversalUI.AnyUIShowing, which counts the overlay.
        /// - <b>A panel open</b> — ours. Someone reading a settings window is not also driving; the
        ///   keys they press are meant for the field they are typing in, and the mouse they move is
        ///   aiming at a button, not at a target in the game.
        ///
        /// Each kind stays subject to its own per-game setting, so a game whose menus break under
        /// capture can have it turned off one kind at a time rather than all or nothing.
        /// </summary>
        private static bool ShouldCaptureInput(UniverseLib.Input.InputCapture.CaptureKind kind)
        {
            if (!_uiHoldsInput)
                return false;



            switch (kind)
            {
                case UniverseLib.Input.InputCapture.CaptureKind.Keyboard:
                    if (!TranslatorCore.CaptureKeyboard)
                        return false;
                    return !TranslatorCore.CaptureKeyboardFocusOnly || InterfaceHoldsKeyboardFocus();
                case UniverseLib.Input.InputCapture.CaptureKind.GameMenus:
                    return TranslatorCore.CaptureGameMenus;
                case UniverseLib.Input.InputCapture.CaptureKind.GameClicks:
                    // 🔴 A click ON one of our windows is ours, whatever the option says — the option
                    // decides only for the rest of the screen, as its help has always promised
                    // ("Without it, clicking beside this window still acts in the game"). A game
                    // reading the mouse button itself, rather than through its menus' raycasts, got
                    // every click aimed at our buttons as well (2026-10-09).
                    // And while the inspector is choosing, the click is its own (InspectorPicker.AnyPicking).
                    return TranslatorCore.CaptureGameClicks || _pointerOverInterface || InspectorPicker.AnyPicking;
                case UniverseLib.Input.InputCapture.CaptureKind.MouseAxes:
                    return TranslatorCore.CaptureMouseAxes;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Is the mouse doing nothing at all this frame — no button held, none released?
        /// </summary>
        /// <remarks>
        /// Gates handing the EventSystem back to the game. Closing a panel used to give it back
        /// the instant the panel went away, which is mid-click: the click that pressed our close
        /// button was still being resolved, and ReleaseEventSystem re-activates the game's input
        /// module (UniverseLib's EventSystemHelper), which then finished the click on whatever sat
        /// behind — a game menu opening the moment our window closed.
        ///
        /// Reported precisely: buttons that do NOT close a panel never leaked, only the close
        /// button did, and the game saw it AFTER the window was gone. That is a handover problem,
        /// not a click-through one, which is why nothing here touches raycasts.
        ///
        /// This is a trigger, not a delay: the handover happens on the first frame the mouse is
        /// idle, which is usually the very next one. Nothing is timed and nothing is guessed.
        /// </remarks>
        /// <summary>
        /// Colour of the click absorber: none. It has to be a raycast target, not a visible thing.
        /// </summary>
        /// <remarks>
        /// Tint it (e.g. red at 0.2 alpha) to debug. Fifteen attempts at this bug ASSUMED the
        /// absorber was in place at the moment a panel closed; one glance at a coloured wash
        /// showed it was there and that the click still went past it, which is what finally
        /// pointed at the real cause. A log line could not have shown that.
        /// </remarks>
        private static readonly Color AbsorberTint = new Color(0f, 0f, 0f, 0f);

        // A full-screen, fully transparent surface that swallows what is left of a click.
        private static GameObject _clickAbsorber;
        private static UnityEngine.UI.Image _clickAbsorberImage;

        /// <summary>
        /// Catch the click a closing panel leaves behind, before the game does.
        /// </summary>
        /// <remarks>
        /// The click that presses a close button is HELD by the input module and delivered to
        /// whatever the raycast finds once a target is available again — measured: ten seconds
        /// later with the mouse still, and it still landed on the game's button. It is never
        /// cancelled, only redirected, so the answer is to be what it finds.
        ///
        /// ⚠ On its OWN canvas, like the inspector's highlight overlay, and for the same stated
        /// reason — "so they can block clicks from reaching game elements below". A child of
        /// UniverseLib's canvas is no good: when the last panel closes the module lets go, that
        /// canvas stops being consulted, and the absorber vanishes at the exact moment it is
        /// needed. DontDestroyOnLoad for the same reason as the inspector's: a scene change must
        /// not take it away mid-click.
        ///
        /// Sorting order sits below the inspector's highlights (29000) and below UniverseLib's own
        /// UI (30000), so it never covers anything of ours — only the game.
        /// </remarks>
        private static void SetClickAbsorber(bool on)
        {
            if (_clickAbsorber == null)
            {
                if (!on) return;

                _clickAbsorber = EngineStrings.NewGameObject("UGT_ClickAbsorber");
                UnityEngine.Object.DontDestroyOnLoad(_clickAbsorber);

                var canvas = _clickAbsorber.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 28000;
                _clickAbsorber.AddComponent<UnityEngine.UI.GraphicRaycaster>();

                var surface = EngineStrings.NewGameObject("Surface");
                surface.transform.SetParent(_clickAbsorber.transform, false);
                var rect = surface.AddComponent<RectTransform>();
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;

                _clickAbsorberImage = surface.AddComponent<UnityEngine.UI.Image>();
                _clickAbsorberImage.color = AbsorberTint;
                _clickAbsorberImage.raycastTarget = true;

                TranslatorCore.RegisterPanelRoot(_clickAbsorber);
            }

            if (_clickAbsorber.activeSelf != on)
                _clickAbsorber.SetActive(on);
        }

        /// <summary>
        /// Drop whatever the game had selected, so nothing can be submitted to it behind our back.
        /// </summary>
        /// <remarks>
        /// ⚠ The last chink. Measured with everything else finally correct: the game's button
        /// reported "blocked" on every raycast, our absorber reported "ours", and it was pressed
        /// anyway. A blocked raycast cannot deliver a pointer click — so it was never a pointer
        /// click. uGUI has exactly one other route: Submit, sent by the module to the SELECTED
        /// object with no raycast at all, and on this input module Submit is bound to the same
        /// button as clicking.
        ///
        /// Allow_UI_Selection_Outside_UIBase stops the game being selected ANEW, but whatever was
        /// already selected when our window opened stays selected. Hence clearing it outright.
        ///
        /// The library's own guard rejects a null selection while a UI is showing, so the flag is
        /// lifted for the duration of the call — deliberately, and put straight back.
        /// </remarks>
        private static void DeselectGameObject()
        {
            try
            {
                // ⚠ EventSystem.current only. Sweeping the scene needed
                // Object.FindObjectsOfType(Type), which does not exist on every runtime — it threw
                // MissingMethodException here every frame, and since that is raised when the
                // METHOD IS COMPILED the local try/catch never saw it. The whole tick died with
                // it, so the input was never handed back and the game froze for good.
                // Same trap as AddListener, see CLAUDE.md.
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es == null || es.currentSelectedGameObject == null)
                    return;

                bool previous = ConfigManager.Allow_UI_Selection_Outside_UIBase;
                ConfigManager.Allow_UI_Selection_Outside_UIBase = true;
                try { es.SetSelectedGameObject(null); }
                finally { ConfigManager.Allow_UI_Selection_Outside_UIBase = previous; }
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[UIManager] Could not clear the game's selection: {e.Message}");
            }
        }

        /// <summary>
        /// How long the absorber outlives the capture. Must cover the frames the input module
        /// takes to notice the release it could not see while input was held.
        /// </summary>
        private const float SecondsAbsorberOutlivesCapture = 0.1f;

        private static float _absorberUntil;

        /// <summary>Take the absorber down once the released click has had time to land on it.</summary>
        /// <remarks>
        /// A fresh press takes it down at once, whatever the countdown says. It is the only thing
        /// this surface could cost: a click aimed at the game during the tenth of a second it
        /// lingers would be swallowed by it. Removing it ON the press — before that press has been
        /// read — means the click reaches the game and nothing is lost.
        /// </remarks>
        private static void TickAbsorber()
        {
            if (_absorberUntil <= 0f)
                return;

            if (Time.realtimeSinceStartup < _absorberUntil && !NewPressStarted())
                return;

            _absorberUntil = 0f;
            SetClickAbsorber(false);
        }

        /// <summary>Has a mouse button gone down this frame?</summary>
        private static bool NewPressStarted()
        {
            for (int btn = 0; btn <= 2; btn++)
            {
                if (InputManager.GetMouseButtonDown(btn))
                    return true;
            }
            return false;
        }

        // Which side the last click gave the keyboard to. Follows the click, like any window.
        private static bool _interfaceHasFocus;

        // Which panel it landed in — the one that shows as focused and takes the keyboard.
        private static Panels.TranslatorPanelBase _focusedPanel;

        /// <summary>
        /// Does our interface currently hold the keyboard focus?
        /// </summary>
        /// <remarks>
        /// ⚠ Focus FOLLOWS THE CLICK: inside one of our panels it is ours, anywhere else it is the
        /// game's. That is what people expect of a window, and it is the only rule that behaves
        /// the same everywhere.
        ///
        /// The obvious-looking measure — EventSystem.currentSelectedGameObject — fails in both
        /// directions, as reported: clicking a panel's background selects nothing, so the focus
        /// never came to us; and clicking a checkbox leaves it selected for good, so the keyboard
        /// stayed captured even after clicking back into the game. Selection is about what the
        /// keyboard would act ON, not about who owns it.
        ///
        /// Same geometric test UniverseLib uses for its own panel focus (PanelManager.UpdateFocus).
        /// </remarks>
        private static bool InterfaceHoldsKeyboardFocus()
        {
            return _interfaceHasFocus;
        }

        // Whether WE are currently holding the game's EventSystem, and in which scene.
        private static bool _eventSystemTaken;
        private static string _sceneWhenTaken;

        /// <summary>The situation last answered by <see cref="GiveBackALostEventSystem"/>: answered once each.</summary>
        private static string _lostEventSystemAnswered;

        /// <summary>
        /// Take or return the game's EventSystem to match what is wanted right now.
        /// </summary>
        /// <remarks>
        /// ⚠ Driven by comparing state, not by reacting to a transition. The take and the return
        /// used to sit in the "a panel opened" / "input handed back" branches, so toggling the
        /// per-game override while a window was already open did nothing at all until the next
        /// open — switching it ON appeared to work, switching it back OFF did not.
        ///
        /// Keyed on _uiHoldsInput rather than on panels being visible, so the return still happens
        /// at the right moment after a close rather than the instant the window disappears.
        /// </remarks>
        private static void ReconcileEventSystem()
        {
            // ⚠ A scene load destroys the game's EventSystem, and with it the reference the helper
            // kept to give it back. Our flag still said "taken", so nothing was re-taken and
            // nobody delivered clicks any more — the game's menus AND our own buttons went dead
            // while hovering still worked, hovering needing only the raycast. Forget the state on
            // a scene change and let the reconciliation below take it again.
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (scene != _sceneWhenTaken)
            {
                _sceneWhenTaken = scene;
                _eventSystemTaken = false;
            }

            // 🔴 "Let the game handle its own EventSystem" holds only while the game's EventSystem
            // handles the pointer AT ALL. A game can switch pointer input off in play — its
            // input module then raycasts nothing, frame after frame, and delivers no click to
            // anyone, our windows included: every button of the mod dead once a level loaded,
            // hovering and dragging (both polled) still fine, everything back at the menu, where
            // its module raycasts again (measured: 3 raycasts a frame at the menu, 0 in play).
            // Taking our EventSystem there costs the game nothing — it was serving nobody — and
            // is the only way a window of ours can be clicked. Observed from the real state, no
            // delay: two consecutive frames without a raycast while our window holds the input.
            // Latched once taken, until the interface lets go: our own EventSystem raycasts, so
            // re-reading the count would hand the pointer back and forth every other frame.
            GiveBackALostEventSystem();

            bool wanted;
            if (!_uiHoldsInput)
                wanted = false;
            else if (!TranslatorCore.DisableEventSystemOverride || _eventSystemTaken)
                wanted = true;
            else
                wanted = GamePointerDead();

            if (wanted == _eventSystemTaken)
                return;

            _eventSystemTaken = wanted;
            if (wanted)
            {
                if (TranslatorCore.DisableEventSystemOverride)
                    TranslatorCore.LogInfo("[Ownership] the game's EventSystem is not processing the pointer (no raycast for 2 frames) — taking ours while a window is open, despite the per-game override being off");
                EventSystemHelper.EnableEventSystem();
            }
            else
                EventSystemHelper.ReleaseEventSystem();
        }

        /// <summary>
        /// No window of ours holds the input, and yet the EventSystem in charge is ours, or there is
        /// none: the game's is handed back, once per such situation.
        ///
        /// 🔴 **A scene load could leave the game with no EventSystem at all** (2026-10-09, back to a
        /// game's main menu: « je ne peux plus cliquer sur le menu », until a window was opened and
        /// closed). The new scene's EventSystem announces itself and UniverseLib's hook on
        /// EventSystem.current puts its own in place while the cursor is to be freed — and nothing
        /// here gave it back, the "taken" state having just been forgotten with the old scene.
        /// Answered from the real state, as the rest of this reconciliation is: what is current,
        /// and whether we hold the input — not from which event led there.
        /// </summary>
        private static void GiveBackALostEventSystem()
        {
            if (_uiHoldsInput || _eventSystemTaken) { _lostEventSystemAnswered = null; return; }

            var current = UniverseLib.Input.EventSystemHelper.CurrentEventSystem;
            var ours = UniverseLib.UI.UniversalUI.EventSys;
            // Compared as engine objects (ReferenceEqual): an IL2CPP proxy is not the same managed object twice.
            bool lost = current == null || (ours != null && current.ReferenceEqual(ours));
            if (!lost) { _lostEventSystemAnswered = null; return; }

            // Once per situation — which EventSystem stood there, in which scene — never each frame:
            // a scene with no EventSystem of its own stays in this state, and a hand-back that
            // finds nothing to hand to has nothing more to do until something changes.
            string situation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "|"
                               + (current == null ? "none" : "ours");
            if (situation == _lostEventSystemAnswered) return;
            _lostEventSystemAnswered = situation;

            UniverseLib.Input.EventSystemHelper.ReleaseEventSystem();
            var after = UniverseLib.Input.EventSystemHelper.CurrentEventSystem;
            TranslatorCore.LogInfo($"[Ownership] no window holds the input but the game had {(current == null ? "no EventSystem" : "ours")} in charge "
                                   + $"— given back: {(after != null && !after.ReferenceEqual(ours) ? after.name : "none found")}");
        }

        private static int _framesWithoutRaycast;

        /// <summary>
        /// Has the EventSystem in charge stopped raycasting — for two frames running — while our
        /// window holds the input? Counted here, once per tick; any raycast resets it.
        /// </summary>
        private static bool GamePointerDead()
        {
            if (UniverseLib.Input.InputCapture.RaycastsLastFrame > 0)
            {
                _framesWithoutRaycast = 0;
                return false;
            }
            if (_framesWithoutRaycast < 2) _framesWithoutRaycast++;
            return _framesWithoutRaycast >= 2;
        }

        /// <summary>Hand the keyboard to whichever side the click landed on.</summary>
        private static void UpdateInterfaceFocus(bool panelsVisible)
        {
            if (!panelsVisible)
            {
                _interfaceHasFocus = false;
                _focusedPanel = null;
                return;
            }

            if (!NewPressStarted())
                return;

            _focusedPanel = PanelUnderPointer();
            _interfaceHasFocus = _focusedPanel != null;
        }

        /// <summary>
        /// Show which window has the keyboard: full-strength title bar, and a touch more solid.
        /// </summary>
        /// <remarks>
        /// The title bar carries the signal, as it does on every desktop — it reads at a glance,
        /// it does not depend on what the game is showing behind (a shadow vanishes on a dark
        /// game), and it leaves the text alone.
        ///
        /// The opacity is the second half of the same idea, and it earns its keep separately: an
        /// unfocused window fading slightly is what lets someone keep a second one open — the
        /// options, say — and still read the game beneath it. Which is why both ends are settable
        /// rather than just the unfocused one: whoever wants to see through the window they are
        /// working in should be able to.
        /// </remarks>
        private static void ApplyFocusAppearance()
        {
            float focused = TranslatorCore.PanelOpacityFocused;
            float unfocused = TranslatorCore.PanelOpacityUnfocused;

            // 🔴 One window: the keyboard is the WINDOW's, whichever section it shows. A section put
            // away for another hands it on at once — read from the state, not from the opening:
            // this pass runs before TickNewlyOpenedPanels, and for one frame the new section was
            // painted unfocused and the bar faded with it at every change of section (2026-10-15).
            // ⚠ Asked of the router, not of Enabled: a close asked from inside a click is carried
            // out a frame later (PanelBase), so the section left was still Enabled on the very
            // frame it handed over — measured in the [Focus] lines, the first try missed it.
            var focusedSection = _focusedPanel != null ? SectionOf(_focusedPanel) : null;
            if (focusedSection != null && Screens != null && Screens.OneWindow && !Screens.IsVisible(focusedSection.Value))
            {
                var up = VisibleSectionPanel();
                if (up != null) _focusedPanel = up;
            }

            for (int i = 0; i < _interactivePanels.Count; i++)
            {
                var panel = _interactivePanels[i];
                if (panel == null || !panel.Enabled) continue;

                bool hasFocus = ReferenceEquals(panel, _focusedPanel);

                // A window still sizing itself is not shown mid-rearrangement: out of sight until
                // its appearance says it may be seen. Written here because this is the one writer
                // of a panel's alpha — see Appearances.Settling for what holding it at scale zero
                // instead did to every scroll area of the window.
                float alpha = Components.Appearances.HeldOutOfSight(panel.UIRoot) ? 0f : (hasFocus ? focused : unfocused);
                SetPanelOpacity(panel, alpha);
                SetTitleBarFocused(panel, hasFocus);

                // The section bar is the window's too: written here, in the same pass, with its
                // section's alpha — never a frame behind it (TickSectionBar copies the same value).
                if (SectionBar != null && SectionBar.Enabled && ReferenceEquals(panel, VisibleSectionPanel()))
                    SetPanelOpacity(SectionBar, alpha);
            }
        }

        private static bool _saidNoCanvasGroup;

        private static void SetPanelOpacity(Panels.TranslatorPanelBase panel, float alpha)
        {
            var root = panel.UIRoot;
            if (root == null) return;

            var group = UIHelpers.GetComponentSafe<CanvasGroup>(root);
            if (group == null)
                group = root.AddComponent<CanvasGroup>();

            // ⚠ AddComponent<T> is documented in FontManager as returning null on IL2CPP for some
            // types. Said once rather than dereferenced every frame: this is cosmetic, so it may
            // be skipped, but a window that never dims must not look like a bug with no cause.
            if (group == null)
            {
                if (!_saidNoCanvasGroup)
                {
                    _saidNoCanvasGroup = true;
                    TranslatorCore.LogWarning("[UIManager] No CanvasGroup available on this runtime — panel focus opacity is off.");
                }
                return;
            }

            // Only when it actually changes: assigning alpha dirties the whole subtree.
            if (!Mathf.Approximately(group.alpha, alpha))
            {
                // Under Debug logging, every change of a window's opacity with the frame and who
                // held the focus: a fade nobody can catch by eye is read here (2026-10-15).
                if (TranslatorCore.DebugMode)
                    TranslatorCore.LogDebug($"[Focus] frame {Time.frameCount}: {panel.Name} {group.alpha:0.00} -> {alpha:0.00} "
                        + $"(focus: {(_focusedPanel != null ? _focusedPanel.Name : "none")}, shown: {VisibleSectionPanel()?.Name ?? "none"})");
                group.alpha = alpha;
            }
        }

        /// <summary>Title bar of the window holding the keyboard: lighter, still clearly a bar.</summary>
        private static readonly Color TitleBarFocused = new Color(0.115f, 0.14f, 0.19f, 1f);

        private static void SetTitleBarFocused(Panels.TranslatorPanelBase panel, bool hasFocus)
        {
            var bar = panel.TitleBar;
            if (bar == null) return;

            var image = UIHelpers.GetComponentSafe<UnityEngine.UI.Image>(bar);
            if (image == null) return;

            // ⚠ CardBackground vs TabBarBackground, i.e. 0.14 against 0.08 in value. The first
            // attempt used TabBarBackground against PanelBackground — 0.08 against 0.062, two
            // shades nobody could tell apart, so the signal was invisible. A title bar that
            // LIGHTENS when active is the desktop convention, and it survives any game behind it.
            // ⚠ Between the bar's own tone (0.08) and the window body (0.14). Going all the way
            // to the body colour made the bar vanish INTO the window — a title bar has to stay a
            // title bar in both states, it only has to be lighter when the window is active.
            Color target = hasFocus ? TitleBarFocused : UIStyles.TabBarBackground;
            if (image.color != target)
                image.color = target;
        }

        /// <summary>The frontmost visible panel — the one an opening gives the focus to.</summary>
        private static Panels.TranslatorPanelBase TopmostVisiblePanel()
        {
            for (int i = _interactivePanels.Count - 1; i >= 0; i--)
            {
                var panel = _interactivePanels[i];
                if (panel != null && panel.Enabled)
                    return panel;
            }
            return null;
        }

        /// <summary>The pointer is over one of our windows or the corner notifications, this frame.</summary>
        private static bool _pointerOverInterface;

        /// <summary>
        /// Is the pointer over something of ours a click is meant for — a window, or the corner
        /// notifications, whose buttons the cursor shortcut makes clickable?
        /// </summary>
        private static bool PointerOverInterface()
        {
            if (PanelUnderPointer() != null) return true;
            var overlay = StatusOverlay;
            if (overlay == null || !overlay.Enabled || overlay.Rect == null) return false;
            Vector3 local = overlay.Rect.InverseTransformPoint(InputManager.MousePosition);
            return overlay.Rect.rect.Contains(local);
        }

        /// <summary>The panel the pointer is inside, or null.</summary>
        private static Panels.TranslatorPanelBase PanelUnderPointer()
        {
            Vector3 mouse = InputManager.MousePosition;

            // Backwards: the last one drawn is the one on top, so it wins an overlap.
            for (int i = _interactivePanels.Count - 1; i >= 0; i--)
            {
                var panel = _interactivePanels[i];
                if (panel == null || !panel.Enabled) continue;

                var rect = panel.Rect;
                if (rect == null) continue;

                Vector3 local = rect.InverseTransformPoint(mouse);
                if (rect.rect.Contains(local))
                    return panel;
            }

            // 🔴 The section bar is part of the window beside it: a press on it is a press on the
            // section (2026-10-14: the bar was no panel of the list, a press on it took the focus
            // away, and the window — the bar with it — faded at every change of section).
            if (SectionBar != null && SectionBar.Enabled && SectionBar.WindowRect != null)
            {
                var bar = SectionBar.WindowRect;
                if (bar.rect.Contains(bar.InverseTransformPoint(mouse)))
                    return VisibleSectionPanel();
            }

            return null;
        }

        /// <summary>The section of the one window that is up, or null (separate windows, or none up).</summary>
        private static Panels.TranslatorPanelBase VisibleSectionPanel()
        {
            var up = Screens != null && Screens.OneWindow ? Screens.VisibleSection : null;
            return up == ScreenId.Main ? (Panels.TranslatorPanelBase)MainPanel
                : up == ScreenId.TranslationParameters ? TranslationParamsPanel
                : up == ScreenId.Options ? OptionsPanel : null;
        }

        private static bool MouseAtRest()
        {
            for (int btn = 0; btn <= 2; btn++)
            {
                if (InputManager.GetMouseButton(btn) || InputManager.GetMouseButtonUp(btn))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Frames to keep the input after the last panel closes, before the game gets it back.
        /// </summary>
        /// <remarks>
        /// ⚠ A timer, and it is the last resort it looks like — but the alternative was measured
        /// and found blind, not merely suspected. Logged at the instant a panel closed:
        ///
        ///     [Handover] panel closed — btn0=False up0=False backend=InputSystem
        ///
        /// The mouse reads as idle WHILE the click that pressed the close button is still being
        /// resolved, because that game's backend reports neither the press nor the release to us.
        /// Waiting "until the mouse is idle" therefore expired instantly and guarded nothing. There
        /// is nothing observable here to trigger on; counting frames is what is left.
        ///
        /// ⚠ Ten frames were tried against the click that survives a panel closing, and changed
        /// nothing — so this is NOT what that bug is about, and the number is not tuned against it.
        /// Two frames is kept for what it does justify on its own: not handing input back in the
        /// middle of the frame a panel disappeared in. Raising it would be cargo cult.
        /// <see cref="MouseAtRest"/> is still required on top: on a backend that DOES answer, the
        /// wait ends on the event and this ceiling never bites.
        /// </remarks>
        /// <summary>
        /// How long the game waits for its input back after the last panel closes.
        /// </summary>
        /// <remarks>
        /// In SECONDS, not frames: the thing being waited out is a timeout inside the game's input
        /// handling, so counting frames would make it a third of this at 20 fps and twice at 120.
        ///
        /// Measured by isolation. With the close kept short, a 10 s handover stopped the leak and
        /// 0.1 s did not — so it is the handover, not the closing, that matters. That points at
        /// the Input System holding an interaction for a while before dropping it: its
        /// defaultTapTime is 0.2 s, which sits exactly between the two results. 0.3 s clears it
        /// with margin and is still nothing: nobody clicks into the game within a third of a
        /// second of closing a window.
        /// </remarks>
        /// <remarks>
        /// ⚠ Long on purpose, and it costs nothing: a fresh press hands the input back at once
        /// (see <see cref="ShouldCaptureInput"/>), so this only ever elapses while nobody is
        /// touching the mouse. It is a ceiling for the case where the player closes a window and
        /// walks away, not a pause anyone waits through.
        ///
        /// Measured on the game that leaks: 0.1 s and 0.3 s both let the click through, 10 s did
        /// not. The Input System keeps an interaction alive for its configured tap window —
        /// 0.2 s by default, 0.75 s for a multi-tap — so a game tuning that upwards explains the
        /// two failures. 0.9 s clears the longest of those defaults.
        /// </remarks>
        /// <summary>
        /// How long the absorber stays after the last panel closes, before the game gets its
        /// input back. Long enough for the held click to be released onto it, short enough that
        /// nobody notices the game was not listening.
        /// </summary>
        private const float SecondsBeforeHandover = 0.05f;

        private static float _closedAt;

        /// <summary>
        /// Hard limit on holding the game's input, whatever else is true.
        /// </summary>
        /// <remarks>
        /// A safety net, not a tuning knob: past this the input goes back even if the mouse still
        /// reads as busy. One second is far beyond any click, and far below the point where a
        /// player would give up on the game.
        /// </remarks>
        private const float SecondsBeforeHandoverDeadline = 1f;



        /// <summary>
        /// Frames since the panel closed. Deliberately NOT reset by mouse activity: on a backend
        /// that never reports any, resetting on "not idle" is what made the previous guard expire
        /// on its first frame, every time.
        /// </summary>
        /// <summary>Seconds since the panel closed. Started on the first call after a close.</summary>
        private static float SecondsSinceClose()
        {
            if (_closedAt <= 0f)
                _closedAt = Time.realtimeSinceStartup;

            float elapsed = Time.realtimeSinceStartup - _closedAt;

            // Info, not Debug: it has to show up on a machine nobody thought to put in debug mode,
            // and it is one line per handover.
            if (elapsed <= 0f && TranslatorCore.DebugMode)
            {
                TranslatorCore.LogInfo($"[Handover] panel closed — "
                    + $"btn0={InputManager.GetMouseButton(0)} up0={InputManager.GetMouseButtonUp(0)} "
                    + $"backend={InputManager.CurrentType}");
            }

            return elapsed;
        }

        /// <summary>
        /// Who owns the game's input right now — cursor, EventSystem, capture, pause, absorber.
        /// </summary>
        /// <remarks>
        /// ⚠ Driven by the main tick coroutine, never by the UI update. UniverseLib's
        /// UniversalUI.Update bails out on !AnyUIShowing, so anything living there stops running
        /// the instant the last panel closes — which is precisely when the game has to be given
        /// its input back. Left there, closing the mod froze a game's menus for good: the handover
        /// never ran, so the "was visible" flag stayed set, so reopening saw no transition either
        /// and never undid anything.
        /// </remarks>
        // Bench diagnostic (to remove with the other probes): the input-ownership state as this
        // tick sees it, every two seconds while a panel shows. Added when a session's log held
        // no click, no handover and no raycast after a scene change although the user was
        // clicking our buttons — the state had to be read, not inferred.
        private static float _ownershipStateLoggedAt;

        private static void LogOwnershipState(bool panelsVisible)
        {
            if (!TranslatorCore.DebugMode || !panelsVisible) return;
            if (Time.realtimeSinceStartup - _ownershipStateLoggedAt < 2f) return;
            _ownershipStateLoggedAt = Time.realtimeSinceStartup;
            string es = "none";
            try
            {
                var current = UnityEngine.EventSystems.EventSystem.current;
                if (current != null)
                    es = $"{current.name} enabled={current.isActiveAndEnabled} module={(current.currentInputModule != null ? current.currentInputModule.GetType().Name : "none")}";
            }
            catch (Exception ex) { es = "unreadable: " + ex.GetType().Name; }
            TranslatorCore.LogInfo($"[Ownership] scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name} "
                + $"visible={panelsVisible} wasVisible={_lastPanelVisibleState} holds={_uiHoldsInput} taken={_eventSystemTaken} "
                + $"btn0={InputManager.GetMouseButton(0)} pointer={InputManager.MousePosition.x:F0},{InputManager.MousePosition.y:F0} "
                + $"lock={Cursor.lockState} cursorVisible={Cursor.visible} raycastsLastFrame={UniverseLib.Input.InputCapture.RaycastsLastFrame} "
                + $"screen={Screen.width}x{Screen.height} "
                + $"absorber={(_clickAbsorber != null && _clickAbsorber.activeSelf)} eventSystem={es}");
        }

        // Whether a window showed at the last tick — for the focus a window gets when it opens,
        // which is not the same moment as the input being taken: the cursor shortcut may hold it.
        private static bool _panelsWereVisible;

        private static void TickInputOwnership()
        {
            bool panelsVisible = AnyPanelVisible();
            // The interface holds the input while a window shows OR while the cursor shortcut took
            // it (ToggleCursorHotkey): one holding, so the capture options, the EventSystem and the
            // handover are the same for both. What is a WINDOW's — its focus, its appearance, the
            // help bar — still follows the windows alone.
            bool interfaceHolds = panelsVisible || _cursorFreed;
            LogOwnershipState(interfaceHolds);

            // Once per frame, here — never inside the capture's answer, which runs at each of the
            // game's reads and must not read the mouse through the strategies it is deciding for.
            _pointerOverInterface = interfaceHolds && PointerOverInterface();
            // ONE state for "the interface holds the input", used by the EventSystem handover AND
            // by the capture. Two separate notions would drift, and the drift would show up as the
            // half-captured frame that let a click through.
            //
            // It outlives the panel by design: a panel closes on the click that pressed its close
            // button, and that click is not finished being resolved. Handing everything back right
            // then is what delivered it to whatever sat behind. So we hold until the mouse is idle.
            // Raised when the panels GO, not on every press. It is a full-screen raycast target:
            // leaving it up for the whole session swallowed the game's hover too, whatever the
            // capture options said — reported as "the options do nothing" and "the hover only
            // breaks once I click in the panel", which is this surface appearing.
            //
            // What makes it work is not when it goes up but that it comes down AFTER the capture
            // is lifted: while input is captured the module cannot even see the release, so the
            // held click has nowhere to land until then.
            ReconcileEventSystem();
            UpdateInterfaceFocus(panelsVisible);

            // Opening a window means wanting to use it, whether it was opened by clicking or by
            // the hotkey — so it starts with the focus rather than waiting for a click that
            // someone opening it with the keyboard is not going to make.
            // ⚠ On the WINDOW's arrival, not on the input being taken: with the cursor shortcut
            // already holding it, there is no taking left to hang this on.
            if (panelsVisible && !_panelsWereVisible)
            {
                _focusedPanel = TopmostVisiblePanel();
                _interfaceHasFocus = _focusedPanel != null;
            }
            _panelsWereVisible = panelsVisible;

            if (!interfaceHolds && _lastPanelVisibleState)
            {
                SetClickAbsorber(true);
                DeselectGameObject();
            }

            if (interfaceHolds != _lastPanelVisibleState)
            {
                if (interfaceHolds)
                {
                    _lastPanelVisibleState = true;
                    _uiHoldsInput = true;
                    _closedAt = 0f;
                    _absorberUntil = 0f;
                    SetClickAbsorber(false);
                    // Enable cursor unlock - UniverseLib will handle the rest
                    ConfigManager.Force_Unlock_Mouse = true;
                    // While OUR panels hold the input, the game must not be selectable either.
                    // Left on permanently — as it was — the EventSystem may pick a game object as
                    // the selected one the instant our panel stops being it, which is one way a
                    // button behind a closing window gets activated without any raycast reaching it.
                    // It goes back on below, because the corner overlay alone must never take the
                    // game's menu navigation away.
                    // ⚠ Only when the clicks are ours. Some games SELECT the item under the
                    // cursor to show it as hovered — Silksong's menus do — so blocking selection
                    // kills their hover entirely. Doing it unconditionally meant the game lost its
                    // hover with every capture option switched off, which no setting could explain.
                    ConfigManager.Allow_UI_Selection_Outside_UIBase = !TranslatorCore.CaptureGameMenus;
                    UniverseLib.Input.InputCapture.ResetActivity();
                }
                // ⚠ Only mark it handled once we actually hand back, or a deferred release becomes
                // a release that never happens — the panel would close and the game would never
                // get its EventSystem back for the rest of the session.
                // ⚠ MouseAtRest is a nicety; the deadline is not. If a game's input backend never
                // reports the mouse as idle, the condition above never comes true and the handover
                // never happens — leaving the game's EventSystem disabled and its menus dead for
                // the rest of the session, with no setting able to undo it. Reported exactly that
                // way: unchecking every option changed nothing, because no option governs this.
                //
                // So: never let a condition of ours hold the game hostage.
                else if (SecondsSinceClose() >= SecondsBeforeHandover
                         && (MouseAtRest() || SecondsSinceClose() >= SecondsBeforeHandoverDeadline))
                {
                    // ⚠ The absorber stays. Lifting the capture and removing it in the same frame
                    // is what defeated it: while input is captured the module cannot even see the
                    // release, so the held click was never offered to the absorber — and the frame
                    // it finally was, the absorber had just gone, leaving the game's button as the
                    // only thing under the cursor.
                    //
                    // So: hand the input back FIRST, with the absorber still covering everything.
                    // The module processes the release, raycasts, finds our surface, and the click
                    // dies there. The absorber is taken down a moment later, by TickAbsorber.
                    TranslatorCore.LogDebug($"[Handover] input returned after {SecondsSinceClose():0.00}s "
                        + $"(mouse idle: {MouseAtRest()})");
                    _lastPanelVisibleState = false;
                    _uiHoldsInput = false;
                    _absorberUntil = Time.realtimeSinceStartup + SecondsAbsorberOutlivesCapture;
                    // Disable cursor unlock - UniverseLib will restore game's cursor state
                    ConfigManager.Force_Unlock_Mouse = false;
                    ConfigManager.Allow_UI_Selection_Outside_UIBase = true;

                    // What the capture actually managed while the panel was open. Without this,
                    // "the game reads through another API" and "the capture never armed" look
                    // exactly alike from a chair in front of the game.
                    TranslatorCore.LogInfo($"[InputCapture] {UniverseLib.Input.InputCapture.DescribeActivity()}");
                }
            }

            // Under debug only: narrate a whole click's raycasts, and say who is listening at the
            // release. Kept because it is what finally showed the capture had stopped working —
            // no reasoning had caught that, and none would have.
            if (TranslatorCore.DebugMode && panelsVisible)
            {
                if (InputManager.GetMouseButtonDown(0) || InputManager.GetMouseButtonDown(1))
                    UniverseLib.Input.InputCapture.DiagnoseNext(8);
            }

            // Freeze the game while our panels hold it — same state as everything else, so the
            // pause follows the interface instead of keeping a notion of its own.
            if (_uiHoldsInput && TranslatorCore.PauseGame && GamePause.PauseRefusal == null)
                GamePause.Engage();
            else if (GamePause.Active)
                GamePause.Release();

            TickAbsorber();

            // ⚠ APPEARANCE LAST, and this order is load-bearing. Everything above decides who owns
            // the game's input; everything below only decides how our windows look. Run the wrong
            // way round, a cosmetic failure costs the player their cursor: SetPanelOpacity threw on
            // IL2CPP, the tick aborted before Force_Unlock_Mouse was set, and since the "panels are
            // visible" flag had already been written the transition was never replayed — the mouse
            // simply never came back, for a tint.
            //
            // The rule, not the fix: nothing the game depends on may sit downstream of decoration.
            if (panelsVisible)
                ApplyFocusAppearance();

            // Contextual help bar: resolve the hovered control by geometric poll.
            // Only while a panel is open (nothing to hover otherwise). Event-based hover
            // (injected IPointerEnterHandler) is silent on IL2CPP, so we poll instead.
            if (panelsVisible)
            {
                Components.HelpZone.PollHover();
                // The seams between shared scroll areas watch the mouse the same way (Splitters).
                Components.Splitters.Tick();
                // An open list folds at a click anywhere else, and the value on a rail follows
                // the wheel — both polled for the same reason.
                Components.SearchableDropdown.PollOutsideClick();
                Components.Sliders.PollWheel();
                // After the rails: a rail holding the wheel has silenced its area, which then gives nothing.
                Components.ScrollGive.Tick();
            }
            else
            {
                // Every window hidden: a list left open over nothing is closed with them, and a
                // rail that held the wheel lets it go (its scroll area gets its wheel back).
                Components.SearchableDropdown.PollOutsideClick();
                Components.Sliders.PollWheel();
                // And any end left open is handed back, so a window reopens whole.
                Components.ScrollGive.Tick();
            }

        }

        /// <summary>
        /// Lets each visible panel's scope strip follow its width, while it is being dragged.
        ///
        /// ⚠ **Per frame, because the dragger offers nothing else.** PanelDragger raises exactly
        /// one event, OnFinishResize, at the END of a drag — so a strip hooked on it only changes
        /// form once the corner is released, which reads as the window lagging behind the pointer.
        ///
        /// ⚠ **And it is cheap by construction, which is what earns it a place in the single tick.**
        /// A panel that has not moved compares one float and returns; a panel that has moved but
        /// stays inside its tier compares a few more. The strip is only rebuilt on the rare frame
        /// where the form actually changes, and even then nothing is created — the words are hidden
        /// and shown.
        /// </summary>
        /// <summary>Which panels were on screen last frame, so a NEW one can be spotted.</summary>
        private static readonly List<bool> _panelWasVisible = new List<bool>();

        /// <summary>
        /// Gives the focus to a panel that has just appeared.
        ///
        /// 🔴 **The focus was decided on a TRANSITION, not from the state.** It was set when the
        /// interface went from "nothing open" to "something open" — so opening a second window
        /// while a first one was already up produced no transition at all, and the new window came
        /// up behind the old one's focus. Opened by hotkey or by a button made no difference: there
        /// was simply no moment at which anybody asked.
        ///
        /// ⚠ This is the failure this project has recorded before and paid for more than once:
        /// reacting to a change of state instead of reconciling from the state itself. Each panel
        /// is compared to what it was, so every appearance is seen, however many were already open.
        ///
        /// ⚠ Opening a window means wanting to use it — including with the keyboard, where nobody
        /// is going to click it afterwards to say so.
        /// </summary>
        private static void TickNewlyOpenedPanels()
        {
            while (_panelWasVisible.Count < _interactivePanels.Count) _panelWasVisible.Add(false);

            for (int i = 0; i < _interactivePanels.Count; i++)
            {
                var panel = _interactivePanels[i];
                bool visible = panel != null && panel.Enabled;

                if (visible && !_panelWasVisible[i])
                {
                    _focusedPanel = panel;
                    _interfaceHasFocus = true;
                }

                _panelWasVisible[i] = visible;
            }

            if (_focusAfterOpening != null)
            {
                if (_focusAfterOpening.Enabled) { _focusedPanel = _focusAfterOpening; _interfaceHasFocus = true; }
                _focusAfterOpening = null;
            }

            // ⚠ Here rather than in a tick of its own: this asks the same question — which windows
            // are up — one line after it has been answered for the focus.
            MainPanel?.RefreshOpenerStates();
        }

        private static void TickResponsiveStrips()
        {
            // ⚠ **The "only while resizing" gate was removed**, and this is the correction of a
            // wrong economy. PanelManager.Resizing is not raised for every way a panel's width can
            // change, so gating on it made the strips stop following at moments nobody could
            // predict — and the thing it saved is one float comparison per open panel.
            //
            // What actually protects a game being played is the early return inside
            // RefreshScopeStrip: a width that has not moved costs a read and a compare, and there
            // are rarely more than one or two panels open at all.
            for (int i = 0; i < _interactivePanels.Count; i++)
            {
                var panel = _interactivePanels[i];
                if (panel == null || !panel.Enabled) continue;

                panel.RefreshScopeStrip();

                // ⚠ The same bargain one line down: a screen that divides its height between
                // several lists has to be told when its body's size moves, and the alternative —
                // only at the end of a resize — stopped the lists following the handle at all.
                panel.FollowBodySize();

                // A window going back and forth between two layouts says so in the log — the
                // next occurrence of a tremble nobody could reproduce names what fights what.
                panel.WatchForTrembling();

                // And the facts a screen shows that the engine changes on its own — a translation
                // growing while its screen is open. A compare per open panel, a redraw on change.
                panel.FollowFacts();
            }
        }

        private static IEnumerator MainTickLoop()
        {
            while (true)
            {
                // Catch around each iteration so a transient failure (e.g. a scene with
                // unexpected components) does not silently terminate the loop — Unity
                // stops a coroutine the first time an exception escapes. It logs: this is a
                // process boundary, not a way of not knowing.
                try
                {
                    // ALWAYS, gate or no gate: this is the plumbing that carries async results
                    // back to the main thread, and the wizard itself runs on it (its connection
                    // test and model list are RunOnMainThread callbacks). Freezing it would
                    // freeze the very screen that grants permission.
                    DrainMainThreadQueue();

                    // Always, and outside the setup latch: this is what returns the game's input.
                    // A game must never stay held because the mod was not configured yet.
                    TickInputOwnership();

                    // Our own pointer over a game that hides the system cursor, once the holding of
                    // this frame is known (SoftwareCursor).
                    SoftwareCursor.Tick();

                    // A window that has just appeared takes the focus, however many were open.
                    TickNewlyOpenedPanels();

                    // The scope strips follow the width of the panel holding them, live.
                    TickResponsiveStrips();

                    // 🔴 And the card follows the translation growing under it. Lines arrive from
                    // the worker thread, which knows nothing about screens, so nothing was telling
                    // the card — it showed whatever the count was when something else happened to
                    // refresh it, and stayed there while capture ran on. Reported from a game where
                    // the panel read 98 and the file held 145.
                    //
                    // ⚠ Same shape as the strips above: the tick asks, the panel answers with one
                    // integer compare and returns.
                    MainPanel?.RefreshCountIfChanged();

                    // And every themed button's label follows whether it can be pressed. See
                    // ButtonStates for why this is a registry ticked here rather than a component.
                    ButtonStates.Tick();

                    // The mark beside a line that is waiting for something. Same reason as above:
                    // a registry, not a component, because this assembly cannot inject a type of
                    // its own into an IL2CPP game.
                    Components.Spinners.Tick();

                    // Everything below TOUCHES THE GAME — reads its scene, rewrites its text,
                    // writes the cache to disk. None of it may happen before someone said yes.
                    if (TranslatorCore.SetupCompleted)
                    {
                        TranslatorCore.OnUpdate(Time.realtimeSinceStartup);
                        TranslatorScanner.Scan();
                    }
                }
                catch (Exception e)
                {
                    TranslatorCore.LogError($"[MainTick] {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
                }
                yield return null;
            }
        }

        private static void CreatePanels()
        {
            // Create all panels
            WizardPanel = new Panels.WizardPanel(UiBase);
            MainPanel = new Panels.MainPanel(UiBase);
            OptionsPanel = new Panels.OptionsPanel(UiBase);
            LoginPanel = new Panels.LoginPanel(UiBase);
            UploadPanel = new Panels.UploadPanel(UiBase);
            UploadSetupPanel = new Panels.UploadSetupPanel(UiBase);
            MergePanel = new Panels.MergePanel(UiBase);
            BackupsPanel = new Panels.BackupsPanel(UiBase);
            StatusOverlay = new Panels.StatusOverlay(UiBase);
            ConfirmationPanel = new Panels.ConfirmationPanel(UiBase);
            SettingsChoicePanel = new Panels.SettingsChoicePanel(UiBase);
            InspectorPanel = new Panels.InspectorPanel(UiBase);
            TranslationParamsPanel = new Panels.TranslationParametersPanel(UiBase);
            SectionBar = new Panels.SectionBarPanel(UiBase);

            // Register interactive panels (excludes StatusOverlay which is a notification overlay)
            _interactivePanels.Clear();
            _interactivePanels.Add(WizardPanel);
            _interactivePanels.Add(MainPanel);
            _interactivePanels.Add(OptionsPanel);
            _interactivePanels.Add(LoginPanel);
            _interactivePanels.Add(UploadPanel);
            _interactivePanels.Add(UploadSetupPanel);
            _interactivePanels.Add(MergePanel);
            _interactivePanels.Add(BackupsPanel);
            _interactivePanels.Add(ConfirmationPanel);
            _interactivePanels.Add(SettingsChoicePanel);
            _interactivePanels.Add(InspectorPanel);
            _interactivePanels.Add(TranslationParamsPanel);

            // The router knows each panel as a screen and nothing more; the sequence rules
            // (the wizard in place of the Main, the Main behind the inspector) live there.
            Screens = new ScreenRouter();
            Screens.Register(ScreenId.Wizard, WizardPanel);
            Screens.Register(ScreenId.Main, MainPanel);
            Screens.Register(ScreenId.Options, OptionsPanel);
            Screens.Register(ScreenId.Login, LoginPanel);
            Screens.Register(ScreenId.Upload, UploadPanel);
            Screens.Register(ScreenId.UploadSetup, UploadSetupPanel);
            Screens.Register(ScreenId.Merge, MergePanel);
            Screens.Register(ScreenId.Backups, BackupsPanel);
            Screens.Register(ScreenId.Confirmation, ConfirmationPanel);
            Screens.Register(ScreenId.SettingsChoice, SettingsChoicePanel);
            Screens.Register(ScreenId.Inspector, InspectorPanel);
            Screens.Register(ScreenId.TranslationParameters, TranslationParamsPanel);
            // One window (the default) or separate ones — Mod Options › Interface, config `window_layout`.
            Screens.OneWindow = TranslatorCore.Config.OneWindow;

            // Hide all panels initially (using centralized list + StatusOverlay)
            CloseAllPanels();
            StatusOverlay.SetActive(false);
            SectionBar.SetActive(false);
        }

        /// <summary>
        /// Apply the mod's interface font. When translate_mod_ui is on and the user has assigned a
        /// font in config (Config.interface_font), load that font and use it for the whole mod UI;
        /// otherwise restore UniverseLib's original UI font. Sets
        /// UniversalUI.DefaultFont for future text and re-fonts every existing mod UI Text.
        /// Applied separately from the game font pipeline (which never touches our UI).
        /// </summary>
        /// <param name="keepIfSame">The first opening, after the start applied the same chain: keep
        /// it. Every other caller asks for a redraw — a derived copy rewritten under the same
        /// name (EngineHostAdapter.DerivedFontRewritten) is new glyphs behind unchanged names.</param>
        public static void ApplyInterfaceFont(bool keepIfSame = false)
        {
            if (UiBase?.RootObject == null || _originalUIFont == null) return;
            if (_originalUIFontFamily == null) _originalUIFontFamily = _originalUIFont.name;

            // IL2CPP can't create a fresh OS-backed Font (CreateDynamicFontFromOSFont / new Font are
            // stripped → MissingMethodException). So we don't swap the Font object: we REBACK UniverseLib's
            // UI font in place — rewrite its fontNames to the chosen system font's family, and FreeType
            // re-rasterizes with it. Same mechanism the game font-replacement uses (FontManager reback via
            // TextureHelper.SetFontNames). Works on Mono AND IL2CPP.
            // The font in effect (TranslatorCore.WindowFont): the interface font when one is set,
            // the window's own otherwise. The game's text the window shows has fonts of its own
            // (GameTextFonts), put after the interface's.
            string requestedFont = TranslatorCore.WindowFont;
            _appliedWindowFont = requestedFont ?? "";
            string interfaceFont = TranslatorCore.EffectiveInterfaceFont;

            // The font may simply not be here: the translation names one whose files come from the
            // author's resources link, or a config arrived from another machine. The interface then
            // stays English (ShouldTranslateOwnUI is false) rather than showing boxes — so say what
            // is missing, since this window is where the user comes to find out.
            if (!string.IsNullOrEmpty(interfaceFont) && TranslatorCore.InterfaceFontMissing)
            {
                // Said once the corner exists to say it: the pass before the panels has nowhere to.
                if (_missingInterfaceFontReported != interfaceFont && StatusOverlay != null)
                {
                    _missingInterfaceFontReported = interfaceFont;
                    TranslatorCore.LogWarning($"[UIManager] Interface font '{interfaceFont}' is missing — " +
                        "mod interface kept in English (get the translation's resources to install it)");
                    StatusOverlay?.ShowToast(
                        $"Missing font '{interfaceFont}' — interface kept in English. Install the translation's resources.",
                        ToastTone.Off);
                }
            }
            else
            {
                _missingInterfaceFontReported = null;
            }

            bool wantCustom = !string.IsNullOrEmpty(requestedFont);
            bool wantGameFont = wantCustom && FontManager.IsGameFontRef(requestedFont);
            // Source/target text fonts this runtime cannot make into fonts of their own: the window's
            // single font must draw from them too (GameTextFonts) — empty wherever fonts can be made.
            var unmadeSideFonts = GameTextFonts.Unmade();

            // The split is by RUNTIME CAPABILITY, not by platform: wherever a fresh OS-backed Font can
            // be created (Mono, and IL2CPP builds that kept CreateDynamicFontFromOSFont) we swap the
            // font object — an empty atlas re-renders cleanly at runtime. Where it was stripped, we
            // reback the existing UI font's OS backing (fontNames) instead.
            UnityEngine.Font freshFont = wantCustom ? FontManager.LoadUIFont(requestedFont) : null;
            TranslatorCore.LogDebug($"[UIManager] Interface font: want={wantCustom} fresh={(freshFont != null ? freshFont.name : "null")} " +
                $"path={(wantCustom && freshFont != null ? "swap" : wantCustom ? "reback" : "restore")}");

            if (wantCustom && freshFont != null)
            {
                UniversalUI.DefaultFont = freshFont;
                int changed = 0;
                SwapModUIFont(UiBase.RootObject.transform, freshFont, ref changed);
                GameTextFonts.PutAll();
                WindowFontChanged();
                _uiFontRebacked = false;
                _rebackedChain = null;
            }
            else if ((wantCustom && !wantGameFont) || unmadeSideFonts.Count > 0)
            {
                var chain = new List<string> { wantCustom && !wantGameFont ? requestedFont : _originalUIFontFamily };
                chain.AddRange(unmadeSideFonts);
                string chainKey = string.Join("|", chain.ToArray());
                // Already drawing from this very chain (the start applied it, the first opening asks
                // again): nothing to redo.
                if (keepIfSame && _rebackedChain == chainKey)
                {
                    GameTextFonts.PutAll();
                    return;
                }
                // IL2CPP where no font can be made: the window's own font is rebacked in place — its
                // names rewritten, its atlas rebuilt by FontManager.RewriteFontNames, every label
                // redrawn by the engine with the new letters; the widths measured again once the
                // rebuild is done (WindowFontRebuilt). This replaced a restore → 60-frame wait →
                // reback cycle with a size bump, from before the atlas could be rebuilt (2026-10-02).
                // The window's font first — the interface font, or its own family when none — then
                // the side fonts it must carry, in the order Unity tries them for a missing character.
                _rebackedChain = FontManager.RebackFontToChain(_originalUIFont, chain) ? chainKey : null;
                UniversalUI.DefaultFont = _originalUIFont;
                _uiFontRebacked = true;
                GameTextFonts.PutAll();
            }
            else
            {
                // A game font the game has not loaded (or unloaded with its scene): the window keeps
                // its own font, and the next scene asks again (EngineHostAdapter.SceneChanged).
                if (wantGameFont)
                    TranslatorCore.LogInfo($"[UIManager] Interface font '{requestedFont}' is a game font not loaded right now — the window keeps its own font until it is");
                // Restore original (its atlas rebuilt by RewriteFontNames when the names change).
                if (_uiFontRebacked)
                {
                    FontManager.RestoreFontToOriginal(_originalUIFont, _originalUIFontFamily);
                    _uiFontRebacked = false;
                    _rebackedChain = null;
                }
                UniversalUI.DefaultFont = _originalUIFont;
                int changed = 0;
                SwapModUIFont(UiBase.RootObject.transform, _originalUIFont, ref changed);
                GameTextFonts.PutAll();
                WindowFontChanged();
            }
        }

        /// <summary>
        /// Swap the uGUI Text font across the mod UI subtree to <paramref name="font"/> (Mono path /
        /// restore). Warms the atlas at each label's size and toggles enabled to rebind — a fresh font
        /// object has an empty atlas so this renders at runtime.
        /// </summary>
        /// <summary>
        /// Tells every scope strip its measurements are stale.
        ///
        /// 🔴 **A font change invalidates every width the strips reason about.** They decide when to
        /// give up their words by comparing measured widths to the room available, and those
        /// measurements belong to the font that produced them. Without this the strip keeps the OLD
        /// font's metrics until somebody happens to resize the window — the one failure of that
        /// mechanism that testing the layout can never find, because testing the layout never
        /// changes the font.
        /// </summary>
        private static void InvalidateScopeStrips()
        {
            for (int i = 0; i < _interactivePanels.Count; i++)
            {
                var panel = _interactivePanels[i];
                if (panel == null) continue;

                try { panel.InvalidateScopeStrip(); }
                catch (Exception e)
                {
                    // A frontier with the layout system, and one panel must not stop the others
                    // from being told. Logged, never swallowed.
                    TranslatorCore.LogError($"[ScopeStrip] {e.GetType().Name}: {e.Message}");
                }
            }
        }

        private static void SwapModUIFont(Transform node, UnityEngine.Font font, ref int changed)
        {
            if (node == null) return;
            var text = node.GetComponent<UnityEngine.UI.Text>();
            // The game's text the window shows keeps the font of its side (GameTextFonts).
            if (text != null && text.font != font && ModWindowText.SideOf(text) == null)
            {
                text.font = font;
                if (!string.IsNullOrEmpty(text.text))
                {
                    try { FontAtlas.Request(font, text.text, text.fontSize, text.fontStyle); }
                    catch (Exception ex) { Faults.Say("TranslatorUIManager.SwapModUIFont", ex, font.name); }
                }
                text.SetAllDirty();
                if (text.gameObject.activeInHierarchy)
                {
                    text.enabled = false;
                    text.enabled = true;
                }
                changed++;
            }
            int count = node.childCount;
            for (int i = 0; i < count; i++)
                SwapModUIFont(node.GetChild(i), font, ref changed);
        }

        /// <summary>
        /// Counts the changes of the font the window draws with. Whatever sized itself from its text
        /// (BadgeStrip chips, scope strips) compares it with the count it was measured at.
        /// </summary>
        public static int WindowFontEpoch { get; private set; }

        /// <summary>The engine's frame number, for a panel that must tell one frame from the next (panels name nothing of the engine).</summary>
        public static int Frame => Time.frameCount;

        /// <summary>
        /// The window's font has changed what its words measure. Chips keep the width their word had
        /// in the old font — "Published" cut into "Publish / ed" after applying a wider font, until
        /// the card happened to be redrawn (2026-10-01) — so every panel is asked to measure again,
        /// through the same path a resize takes (FollowBodySize).
        /// </summary>
        private static void WindowFontChanged()
        {
            WindowFontEpoch++;
            InvalidateScopeStrips();
        }

        /// <summary>
        /// A font whose atlas FontManager rebuilt (FontAtlasRebuilt): when it is the window's own font
        /// (rebacked in place, or given its own names back), the window's words are measured again
        /// with their new letters.
        /// </summary>
        public static void WindowFontRebuilt(string fontName)
        {
            if (_originalUIFont != null && fontName == _originalUIFont.name) WindowFontChanged();
        }

        /// <summary>
        /// Kick off translation of the mod's own UI text. Static labels are created during
        /// construction mode (translation skipped) and never re-set, so they never reach the
        /// text patch — nothing submits them for translation. Re-assigning each Text's value
        /// re-invokes the patched setter: with translate_mod_ui on it queues the string and
        /// tracks the component (PatchedComponentRefs), so the async result is applied back
        /// like any other text. No-op when the mod UI isn't being translated.
        /// </summary>
        public static void RefreshOwnUITranslation()
        {
            if (UiBase?.RootObject == null) return;
            if (!TranslatorCore.ShouldTranslateOwnUI || !TranslatorCore.TranslationsActive) return;

            int count = 0;
            RetriggerOwnUIText(UiBase.RootObject.transform, ref count);
            TranslatorCore.LogInfo($"[UIManager] Re-submitted {count} mod UI text(s) for translation");
        }

        private static void RetriggerOwnUIText(Transform node, ref int count)
        {
            if (node == null) return;
            var text = node.GetComponent<UnityEngine.UI.Text>();
            // WHITELIST: only submit text that was EXPLICITLY registered as translatable UI chrome
            // (labels, buttons, hints). Never the rest — dropdown VALUES, input-field text, language/
            // font names, hotkeys, tags: those are data/identifiers/user input and translating them
            // corrupts the UI. IsOwnUITranslatable(int) checks explicit registration only (no hierarchy).
            if (text != null && !string.IsNullOrEmpty(text.text)
                && TranslatorCore.IsOwnUITranslatable(ObjectNumbers.Of(text)))
            {
                // Enqueue directly (not via a text re-assignment): re-setting the same value does
                // not fire the set_text patch (the setter short-circuits on equal values), so the
                // patch route never queued anything. QueueForTranslation puts the component AND the
                // own-UI origin on the queued item, so the worker uses the interface prompt and
                // files the answer in the mod's own file. When the worker finishes, the result is
                // applied back to this component via the normal completion path.
                if (!TranslatorCore.HasCachedTranslation(text.text, ownUI: true))
                {
                    TranslatorCore.QueueForTranslation(text.text, text, isOwnUI: true);
                    count++;
                }
                else
                {
                    // Already translated in the cache — apply it now. Wrap the assignment in
                    // BypassTextPrefix so the set_text patch doesn't re-process the translated value.
                    string translated = TranslatorCore.TranslateTextWithTracking(text.text, text, isOwnUI: true);
                    if (!string.IsNullOrEmpty(translated) && translated != text.text)
                    {
                        TranslatorPatches.BypassTextPrefix = true;
                        try { text.text = translated; }
                        finally { TranslatorPatches.BypassTextPrefix = false; }
                        count++;
                    }
                }
            }
            int n = node.childCount;
            for (int i = 0; i < n; i++)
                RetriggerOwnUIText(node.GetChild(i), ref count);
        }

        /// <summary>
        /// Restore every own-UI label we translated back to its original (English) text. Called when
        /// the mod-UI translation is turned off. Wraps each assignment in BypassTextPrefix so the
        /// set_text patch doesn't re-translate on the way back.
        /// </summary>
        public static void RestoreOwnUIEnglish()
        {
            if (UiBase?.RootObject == null) return;

            int restored = 0;
            TranslatorPatches.BypassTextPrefix = true;
            try { RestoreOwnUIWalk(UiBase.RootObject.transform, ref restored); }
            finally { TranslatorPatches.BypassTextPrefix = false; }
            TranslatorCore.LogInfo($"[UIManager] Restored {restored} mod UI text(s) to original (English)");
        }

        /// <summary>
        /// Walk the mod UI and restore each Text that has a stored original (i.e. was translated by
        /// ANY path — the startup set_text patch or the runtime re-submit) back to English. Uses the
        /// mod's own original tracking (StoreOriginalText/GetOriginalText), which a per-enqueue
        /// snapshot misses (that only covered the panels built at bootstrap time).
        /// </summary>
        private static void RestoreOwnUIWalk(Transform node, ref int restored)
        {
            if (node == null) return;
            var text = node.GetComponent<UnityEngine.UI.Text>();
            if (text != null)
            {
                int id = ObjectNumbers.Of(text);
                string original = TranslatorScanner.GetOriginalText(id);
                if (original != null && text.text != original)
                {
                    text.text = original;
                    text.SetAllDirty();
                    TranslatorScanner.ClearOriginalText(id);
                    restored++;
                }
            }
            int n = node.childCount;
            for (int i = 0; i < n; i++)
                RestoreOwnUIWalk(node.GetChild(i), ref restored);
        }

        /// <summary>
        /// The saved account's token onto the client — before anything asks the site.
        ///
        /// ⚠ No declaration here, on purpose. The game and machine headers travel only with a
        /// token (SetAuthToken → DeclareGame) and on the link request itself, which builds its
        /// own — an anonymous call has nothing to declare to anybody. See ApiClient.DeclareGame.
        /// </summary>
        private static void RestoreAccount()
        {
            if (string.IsNullOrEmpty(TranslatorCore.Config.api_token)) return;

            ApiClient.SetAuthToken(TranslatorCore.Config.api_token);
            TranslatorCore.LogInfo($"[UIManager] Restored API token for user: {Sanitize.UserName(TranslatorCore.Config.api_user ?? "unknown")}");

            // Which line this access is on the account's "Linked devices" page. Fired and
            // forgotten: the label shows it when the answer lands, and shows nothing until
            // then — nothing here waits on the site to finish starting up.
            _ = ApiClient.RefreshAccessCodeAsync();
        }

        private static void InitializeUIState()
        {
            TranslatorCore.LogInfo($"[UIManager] InitializeUIState, first_run_completed={TranslatorCore.Config.first_run_completed}");

            // Interface font + mod-UI translation are applied lazily on first show
            // (BootstrapInterfaceFontOnce): at this point custom fonts and the worker aren't ready yet.

            if (!TranslatorCore.Config.first_run_completed)
            {
                // Show wizard on first run
                ShowWizard();
            }
            else
            {
                // Normal startup - trigger background tasks
                TriggerStartupTasks();
            }
        }

        /// <summary>
        /// Everything the mod goes and does on the network once it is allowed to: mod update
        /// check, edit session left open by a previous run, sync watch and notifications.
        ///
        /// Two callers, and they are the two sides of the same latch — InitializeUIState when the
        /// setup was already done, and WizardPanel.FinishWizard the moment it has just been done.
        /// Without the second one, somebody who turns online mode on in the wizard gets no sync
        /// and no update notice until the next time they launch the game, for no reason they
        /// could ever guess.
        /// </summary>
        internal static async void TriggerStartupTasks()
        {
            try
            {
                // ⚠ No wait here, and there never needed to be one: this method is called
                // from InitializeUIState, which runs once the interface exists — the game IS
                // initialised by then. "Wait a bit to let the game initialize" was three seconds
                // spent proving something the call site already guaranteed (2026-09-18).
                //
                // Everything below is fire-and-forget (`async void`, each returning at its first
                // await), so nothing holds the caller either.

                // Check for mod updates first (non-blocking, independent of auth)
                if (TranslatorCore.Config.online_mode && TranslatorCore.Config.sync.check_mod_updates)
                {
                    CheckForModUpdates();
                }

                // Pick up an edit session the last run left open (crash, kill,
                // power cut — none of them send the DELETE). No account needed:
                // live edit sessions are anonymous, hence no token check here.
                if (TranslatorCore.Config.online_mode)
                {
                    ResumePersistedEditSession();
                }

                // Watch the translation the way the player asked to. For someone signed in this
                // is the SSE state event (check-uuid + check in one payload); for someone with no
                // account, StartSyncWatch falls through to the public check.
                //
                // ⚠ NOT gated on api_token. It was, and that token test duplicated a decision
                // StartSyncWatch already makes — badly: the whole point of its CanWatchSync branch
                // is to serve the person who has NO account, and the guard shut that branch out
                // before it could run. Someone who installed a community translation without
                // signing in was therefore never told it had been updated, for the entire life of
                // the install; the public watch only ever started if they happened to toggle
                // online mode in the options mid-session. See
                // analyse/false-branch-role-after-download.md.
                if (TranslatorCore.Config.online_mode)
                {
                    StartSyncWatch();
                }

                // This one IS an account's business — it re-checks the token in its own loop.
                if (TranslatorCore.Config.online_mode && !string.IsNullOrEmpty(TranslatorCore.Config.api_token))
                {
                    StartNotificationsPolling();
                }
            }
            catch (Exception _e)
            {
                TranslatorCore.LogError($"[TriggerStartupTasks] {_e.GetType().Name}: {_e.Message}\n{_e.StackTrace}");
            }
        }

        #region Website notifications relay

        /// <summary>Latest unread website notifications, shown by the StatusOverlay.</summary>
        public static ModNotificationsResult WebsiteNotifications { get; private set; }

        /// <summary>Set when the user dismisses the notifications box (until new items arrive).</summary>
        public static bool WebsiteNotificationsDismissed { get; set; }

        private static bool _notificationsPollingStarted;

        /// <summary>
        /// Light poll of the website's in-app notifications (contributions to
        /// review, announcements): once at startup, then every 30 minutes.
        /// </summary>
        private static async void StartNotificationsPolling()
        {
            if (_notificationsPollingStarted) return;
            _notificationsPollingStarted = true;

            try
            {
                while (TranslatorCore.Config.online_mode && !string.IsNullOrEmpty(TranslatorCore.Config.api_token))
                {
                    var result = await ApiClient.GetNotificationsAsync();
                    if (result.Success)
                    {
                        bool hasNew = result.Unread > 0 &&
                            (WebsiteNotifications == null || result.Unread != WebsiteNotifications.Unread);
                        WebsiteNotifications = result;
                        if (hasNew)
                        {
                            WebsiteNotificationsDismissed = false;
                        }
                        RunOnMainThread(() => StatusOverlay?.RefreshNotificationsBox());
                    }

                    await Task.Delay(TimeSpan.FromMinutes(30));
                }
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Notifications] Polling stopped: {e.Message}");
            }
            finally
            {
                _notificationsPollingStarted = false;
            }
        }

        /// <summary>
        /// Mark website notifications as read (called from the overlay's dismiss) — the ones the
        /// corner showed, never the whole list: what it did not show was another lineage's, and
        /// stays unread for the screen that does show it.
        /// </summary>
        public static async void MarkWebsiteNotificationsRead(List<string> ids)
        {
            WebsiteNotificationsDismissed = true;
            WebsiteNotifications = null;
            await ApiClient.MarkNotificationsReadAsync(ids);
        }

        #endregion

        #region Sync Watch (polled check, or permanent stream when asked for)

        // Polled update check. 0 means "no timer running": either the player chose
        // a frequency that never repeats, or nothing is being watched at all.
        private static float _nextSyncCheckTime;
        private static float _syncCheckIntervalSeconds;
        private static bool _syncCheckInFlight;

        // An account check asked for while the one out was the ANONYMOUS check. Dropped, it left
        // the state as an anonymous caller is told it — nothing about who "you" are to this
        // lineage — until the next scheduled check, up to hours later. Lowered only by the account
        // check it stands for being sent, or by there being no account left to ask as
        // (SendOwedAccountCheck).
        private static bool _accountCheckOwed;

        // The call out is the anonymous check (CheckPublicUpdateNow), not an account one.
        private static bool _publicCheckOut;

        /// <summary>
        /// The rhythm the player asked for, kept apart from the one the timer is currently using.
        ///
        /// 🔴 **Because a failed check borrows the timer for a moment.** Without somewhere to put
        /// the chosen rhythm, catching up would have to overwrite it, and the mod would keep asking
        /// every thirty seconds for the rest of the session.
        /// </summary>
        private static float _syncNormalInterval;

        /// <summary>How many checks have failed in a row. Reset by the first one that works.</summary>
        private static int _syncFailures;

        /// <summary>
        /// Whether a watch is actually running — set by the two Start methods, cleared by Stop.
        ///
        /// 🔴 **What tells a missed appointment from a one-off question.** Checks are also made
        /// outside any watch: opening a panel asks through EnsureServerStateKnown, and the player
        /// may have chosen "never". Catching up on THOSE would install a rhythm nobody asked for —
        /// worse, on the one setting whose entire meaning is "do not ask" — because a panel happened
        /// to be opened while the network was down. There is nothing to repair there: the answer is
        /// missing from one screen, and opening it again asks again.
        /// </summary>
        private static bool _syncWatchActive;

        /// <summary>
        /// How long to wait before each catch-up attempt, in seconds.
        ///
        /// 🔴 **A check that fails used to cost the whole interval — up to six hours, and with
        /// "at startup only" the entire session.** The first request goes out three seconds after
        /// the game starts, which is exactly when a machine is least likely to have a working
        /// connection: wifi still associating, VPN still coming up, a laptop just woken. Losing the
        /// one notification a player actually wants to that is not a rare case.
        ///
        /// ⚠ **Spaced out rather than three times in a row.** The two failures worth surviving have
        /// very different lengths: a connection that is not up yet comes back in seconds, a server
        /// being restarted takes minutes. Three attempts at a fixed delay either miss the second
        /// case or hammer the first. Growing delays cover both and cost four requests at worst.
        ///
        /// ⚠ **And then it stops.** After the last one the mod goes back to the chosen rhythm — or
        /// to silence, if the choice was "at startup only". A server that is down must not be
        /// retried forever by every copy of the mod running.
        /// </summary>
        private static readonly float[] SyncRetryDelays = { 30f, 120f, 300f };

        // The stream is opened only when there is something of one's OWN to watch, and the role
        // only the site can tell us. Set once per watch so a later state event does not restart
        // the very stream it arrived on.
        private static bool _streamDecided;

        // Which translation this watch is a watch OF - the lineage, and the row it was downloaded
        // from for somebody with no account. Same reasoning as _publicCheckETagSiteId just below:
        // an answer means nothing away from the thing it is an answer about.
        private static string _watchedUuid;
        private static int? _watchedSiteId;

        // The periodic tick serves two different calls: the authenticated sync
        // state, or the public check for someone with no account
        private static bool _publicWatchActive;

        // The validator the public check handed back, and what it is an answer ABOUT: a
        // translation id ON a server. An ETag means nothing away from either.
        //
        // ⚠ The server half is not paranoia — ids are per-instance, so the same number exists on
        // a self-hosted site and on ours. Kept on a switch, it would draw a 304 from the wrong
        // server and freeze the hash, the vote count and the author's name on values belonging to
        // someone else's translation, silently and for the whole session.
        private static string _publicCheckETag;
        private static int? _publicCheckETagSiteId;
        private static string _publicCheckETagBase;

        /// <summary>
        /// Ask the site what changed — on two channels that do not mix.
        ///
        /// 🔴 **What is mine can be immediate; what is other people's follows the rhythm.** They
        /// used to be one setting, so a Main was woken by every contribution anybody sent, and
        /// since the site began weighing those contributions each wake-up read their files. Worse,
        /// somebody publishing every ten minutes woke every contributor of their lineage each time.
        ///
        /// So: the stream carries one's OWN line only (<c>lineage=0</c>), and everything coming
        /// from other people — contributions received, a Main that moved, a newer published
        /// version — rides the periodic check, which always asks for the lineage.
        ///
        /// ⚠ The stream is a permission, not an order: it is opened only for somebody who has a
        /// published line to watch. A player merely using another person's translation has nothing
        /// of their own in flight, and opens nothing.
        ///
        /// Called at startup, after a successful login, and whenever the setting changes
        /// (Apply in the options).
        /// </summary>
        public static void StartSyncWatch()
        {
            StopSyncStream();
            _nextSyncCheckTime = 0f;
            _streamDecided = false;
            _publicWatchActive = false;

            // Noted before anything else is decided: this is the translation everything below is
            // about, and RewatchIfLineageChanged compares against it.
            _watchedUuid = TranslatorCore.FileUuid;
            _watchedSiteId = TranslatorCore.SourceSiteId;

            // Starting over: the failures of the watch being replaced are not this one's, and the
            // branches below may well decide not to watch at all.
            _syncWatchActive = false;
            _syncFailures = 0;

            string frequency = UpdateCheckFrequency.Normalize(
                TranslatorCore.Config.sync.update_check_frequency);

            bool wantsStream = TranslatorCore.Config.sync.realtime_own_translation;

            // ⚠ "Never" silences the periodic channel, not the immediate one: they are two
            // questions now. Somebody who wants no interruptions at all turns the stream off too,
            // and that combination leaves the mod entirely quiet.
            if (frequency == UpdateCheckFrequency.Never && !wantsStream)
            {
                TranslatorCore.LogInfo("[Sync] Update checks disabled by the player");
                return;
            }

            // No account, but a translation downloaded from the site: the public check is the only
            // signal they can receive. Nothing of their own is in flight, so no stream either way —
            // the endpoint is ETag'd, so an unchanged translation costs a 304.
            if (!CanWatchSync(logReason: false))
            {
                if (frequency == UpdateCheckFrequency.Never) return;
                StartPublicWatch(frequency);
                return;
            }

            // One call now, lineage included: it is the moment an update can be applied without
            // interrupting play, and it is also what tells us whether there is a line of our own
            // to keep a stream open for. OpenStreamIfOurs settles that when the answer arrives.
            float interval = UpdateCheckFrequency.IntervalSeconds(frequency);
            _syncNormalInterval = interval;
            _syncCheckIntervalSeconds = interval;
            _nextSyncCheckTime = interval > 0f ? Time.realtimeSinceStartup + interval : 0f;

            // ⚠ True even when the interval is 0. "At startup only" is still a watch — one
            // appointment rather than none — and with "never" we only get here because the player
            // asked for the live stream, which cannot open until this call succeeds.
            _syncWatchActive = true;

            // ⚠ After the timer is set, not before: a check that fails moves the timer to a catch-up
            // delay, and setting the rhythm afterwards would wipe that out — leaving the very case
            // this is here for as broken as it was.
            CheckSyncStateNow();

            TranslatorCore.LogInfo(interval > 0f
                ? $"[Sync] Asking the website every {interval / 60f:0} min"
                : "[Sync] Asking the website at startup only");
        }

        /// <summary>
        /// Watch for updates WITHOUT an account, through the public endpoint.
        ///
        /// Needs only the site id kept at download time. Silent when there is
        /// none: a translation typed locally has no upstream to watch.
        /// </summary>
        private static void StartPublicWatch(string frequency)
        {
            if (!TranslatorCore.Config.online_mode) return;
            if (!TranslatorCore.SourceSiteId.HasValue) return;

            // The chosen rhythm, plainly: with no account there is nothing of one's own to keep in
            // step, only a new version to hear about — and that is exactly what this channel is.
            float interval = UpdateCheckFrequency.IntervalSeconds(frequency);

            _publicWatchActive = true;
            _syncWatchActive = true;
            _syncNormalInterval = interval;
            _syncCheckIntervalSeconds = interval;
            _nextSyncCheckTime = interval > 0f ? Time.realtimeSinceStartup + interval : 0f;

            // After the timer, for the reason given in StartSyncWatch.
            CheckPublicUpdateNow();

            TranslatorCore.LogInfo(interval > 0f
                ? $"[Sync] No account — checking the published translation every {interval / 60f:0} min"
                : "[Sync] No account — checking the published translation at startup only");
        }

        /// <summary>
        /// One public check. Builds the minimal server state an anonymous user
        /// can have: which translation, its hash, and nothing about ownership.
        /// </summary>
        private static async void CheckPublicUpdateNow()
        {
            if (_syncCheckInFlight) return;
            if (!TranslatorCore.SourceSiteId.HasValue) return;

            _syncCheckInFlight = true;
            _publicCheckOut = true;
            int siteId = TranslatorCore.SourceSiteId.Value;

            try
            {
                string localHash = TranslatorCore.ComputeContentHash();

                // Paired with the translation AND the server it came from: a validator kept across
                // a fork, a fresh download or a change of instance would have a server answer
                // "unchanged" about a file that is not the one we hold.
                string apiBase = TranslatorCore.Config?.api_base_url ?? "";
                string knownETag = _publicCheckETagSiteId == siteId && _publicCheckETagBase == apiBase
                    ? _publicCheckETag
                    : null;

                var result = await ApiClient.CheckPublicUpdate(siteId, localHash, knownETag);

                var success = result.Success;
                var notModified = result.NotModified;
                var hasUpdate = result.HasUpdate;
                var fileHash = result.FileHash;
                var lineCount = result.LineCount;
                var voteCount = result.VoteCount;
                var uploader = result.Uploader;
                var origin = result.Origin;
                var etag = result.ETag;
                var lineageGame = result.Game;
                var heldUuid = TranslatorCore.FileUuid;
                var anotherLineage = result.IsAnotherLineage(heldUuid);
                var rowUuid = result.FileUuid;

                RunOnMainThread(() =>
                {
                    _syncCheckInFlight = false;
                    _publicCheckOut = false;
                    // Whatever this answer says, an account check that arrived meanwhile goes now.
                    try { ApplyPublicCheck(); }
                    finally { SendOwedAccountCheck(); }
                });

                void ApplyPublicCheck()
                {
                    // ⚠ NotModified is a success: a 304 is the server answering "nothing moved",
                    // which is exactly what asking cheaply is for. Only Success says whether the
                    // question reached it at all.
                    if (!success) { SyncCheckFailed(); return; }

                    SyncCheckSucceeded();

                    // 🔴 The row this file names is ANOTHER translation on this server (2026-11-22): the file came from another
                    // server — self-hosting, a test copy — or the row became a fork. Nothing it says is this file's state: no
                    // update, no conflict, no Sync offered to merge somebody else's work into this game. Exactly what a file the
                    // server does not hold gets: no server state at all.
                    if (anotherLineage)
                    {
                        if (DiagnosticOnce.First("public-check-another-lineage", siteId + "|" + rowUuid))
                            TranslatorCore.LogWarning($"[Sync] Translation #{siteId} on this server is another lineage than this file ({rowUuid}, file {heldUuid}): not this file's state, nothing is offered");
                        TranslatorCore.ServerState = null;
                        _publicCheckETag = null;
                        MainPanel?.RefreshUI();
                        return;
                    }

                    _publicCheckETag = etag;
                    _publicCheckETagSiteId = siteId;
                    _publicCheckETagBase = apiBase;

                    var state = TranslatorCore.ServerState ?? new ServerTranslationState();
                    state.Checked = true;
                    // ⚠ Written, not left alone: this reuses whatever state is already there, so
                    // an account answer that came first would otherwise still be claimed here —
                    // and the three lines below have just overwritten it with what an anonymous
                    // caller is told.
                    state.AskedAsAccount = false;
                    state.Exists = true;
                    state.IsOwner = false;
                    state.Role = LineageRole.None;
                    state.SiteId = siteId;

                    // Nothing came back but the confirmation that nothing moved. Writing the
                    // empty fields through would blank the hash, the vote count and the name we
                    // already hold — the exact opposite of what asking cheaply was for. No
                    // refresh either: a 304 can only follow a 200, so the screen is already right.
                    if (notModified)
                    {
                        TranslatorCore.ServerState = state;
                        return;
                    }

                    if (!string.IsNullOrEmpty(fileHash)) state.Hash = fileHash;

                    // Same as the signed-in path above: with no account, the translation this file
                    // came from IS the Main, so the upstream merge has everything it needs. It is
                    // the one path that writes only local files, which is exactly what somebody
                    // with no account is allowed to do.
                    state.MainSiteId = siteId;
                    state.MainHash = state.Hash;
                    state.MainLineCount = lineCount;

                    // Whose work this is. Without an account this endpoint is the ONLY place that
                    // name can come from — a download leaves behind the site id and nothing else —
                    // and the panel falls back to "Website" when it is missing.
                    if (!string.IsNullOrEmpty(uploader)) state.Uploader = uploader;
                    // Same rule: a value is taken, an absence leaves what was held.
                    if (origin.HasValue) state.Origin = origin;

                    // The game it is filed under, to anybody holding it (common GameChoices): a
                    // difference with the game confirmed here is said under the game's name.
                    if (lineageGame != null) state.Game = lineageGame;
                    TranslatorCore.AdoptLineageGame(lineageGame);

                    // With no account there is nothing to vote WITH, but the count is public and
                    // worth seeing: it is what tells someone the translation they installed was
                    // appreciated, and it is the only reason they would consider signing in.
                    state.Vote = new VoteState
                    {
                        TargetId = siteId,
                        Count = voteCount,
                        UserVote = null,
                        CanVote = false,
                    };

                    TranslatorCore.ServerState = state;

                    if (hasUpdate)
                    {
                        TranslatorCore.LogInfo("[Sync] The published translation has a newer version");
                        DetermineAndApplyUpdateDirection(fileHash, lineCount, voteCount);
                    }
                    else
                    {
                        // Same content as the site's (see SettleWhenContentIsPublished). Hashed
                        // again here: lines may have landed while the question travelled.
                        TranslatorCore.SettleWhenContentIsPublished(state.Hash, TranslatorCore.ComputeContentHash());
                    }

                    MainPanel?.RefreshUI();
                }
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    _syncCheckInFlight = false;
                    _publicCheckOut = false;
                    TranslatorCore.LogWarning($"[Sync] Public update check failed: {errorMsg}");
                    SyncCheckFailed();
                    SendOwedAccountCheck();
                });
            }
        }

        /// <summary>
        /// The account check that arrived while the anonymous one was out, sent now that it is back
        /// — and only if there is still an account to ask as.
        /// </summary>
        private static void SendOwedAccountCheck()
        {
            if (!_accountCheckOwed) return;
            _accountCheckOwed = false;
            if (CanWatchSync(logReason: false)) CheckSyncStateNow();
        }

        /// <summary>
        /// Open the stream, now that the site has said whether there is a line of our own to watch.
        ///
        /// 🔴 **A published line of one's own is the whole condition.** Owning one means having
        /// work in flight — corrections made on the website or on another machine must come back
        /// without anybody thinking about it — and measured, an open connection costs the server
        /// LESS than polling fast (one descriptor out of 32768 and no CPU, against a PHP request
        /// every couple of minutes). Somebody merely using another person's translation has
        /// nothing of theirs to hear about, so the permission stays unused rather than spending a
        /// connection on nothing. See analyse/edit-session-lifecycle-scale.md.
        ///
        /// Runs once per watch: a later state event must not tear down the very stream it arrived
        /// on.
        /// </summary>
        private static void OpenStreamIfOurs()
        {
            if (_streamDecided) return;
            if (!TranslatorCore.Config.sync.realtime_own_translation) return;

            var role = TranslatorCore.ServerState?.Role ?? LineageRole.None;
            bool ours = role == LineageRole.Main || role == LineageRole.Branch;

            _streamDecided = true;

            // ⚠ **"Never" means never, once this question is settled.** With no rhythm, the only
            // timer running is the retry that got us this far — and leaving it alive would poll
            // every two minutes for somebody who asked to be left alone.
            if (UpdateCheckFrequency.Normalize(TranslatorCore.Config.sync.update_check_frequency)
                == UpdateCheckFrequency.Never)
            {
                _syncCheckIntervalSeconds = 0f;
                _nextSyncCheckTime = 0f;
            }

            if (!ours)
            {
                TranslatorCore.LogInfo("[Sync] Nothing published of our own — no stream to open");
                return;
            }

            TranslatorCore.LogInfo($"[Sync] {role}: staying connected for our own translation");
            StartSyncStream();
        }

        /// <summary>
        /// True when the Main this branch derives from has moved since the last
        /// merge from it.
        ///
        /// Compares against LastMergedMainHash, never against the local content:
        /// a branch differs from its Main permanently — that is what being a branch
        /// means — so comparing content would notify forever.
        /// Unknown upstream (older site, or Main never merged) answers false: the
        /// mod stays quiet rather than crying wolf on its first launch.
        /// </summary>
        public static bool HasMainUpdate()
        {
            var state = TranslatorCore.ServerState;
            if (state == null || state.Role != LineageRole.Branch) return false;
            if (string.IsNullOrEmpty(state.MainHash)) return false;

            // Never merged from upstream: nothing to compare, so nothing to claim.
            // The offer to merge is still reachable from the panel at any time.
            if (string.IsNullOrEmpty(TranslatorCore.LastMergedMainHash)) return false;

            return state.MainHash != TranslatorCore.LastMergedMainHash;
        }

        /// <summary>
        /// Offer to leave the lineage: the ONE door to a fork, whichever screen shows it.
        ///
        /// 🔴 Two screens used to carry their own copy of this confirmation, and only one of them
        /// had been corrected: the overlay still said "You will become the owner", which presumed
        /// the publishing, and opened the upload screen whatever the file held. A fork sends
        /// nothing — it is this file leaving a lineage, here, now — so the sentence says what is
        /// given up at that instant, and the upload screen opens only when there is something of
        /// one's own to publish (a fork made from an untouched file is somebody else's work line
        /// for line, and sending it would put a second identical entry on the site).
        ///
        /// ⚠ No account, no network: forking is local from end to end (decided 2026-09-07, and it
        /// aligns with the Manager, which never takes this act — "decided in the game"). Publishing
        /// the fork is the act that needs a name, and it is a separate one.
        /// </summary>
        /// <param name="afterwards">Run on the main thread once the fork exists — the caller's refresh.</param>
        public static void OfferFork(Action afterwards)
        {
            var serverState = TranslatorCore.ServerState;

            // The person being left, not the person signed in. Uploader is the row this file
            // matches — which IS the Main's owner for somebody holding another's lineage, and is
            // ONESELF for a branch author, whose own row is their branch.
            string ownerName = !string.IsNullOrEmpty(serverState?.MainUsername)
                ? serverState.MainUsername
                : (serverState?.Uploader ?? "the original owner");

            // "Fork" on the window and on its button: the vocabulary's word, the one the Actions
            // row, the corner notification and the Manager all use. This door said "independent
            // copy" — a second name for the same act, three inches from the first (2026-09-18).
            ConfirmationPanel?.Show(
                "Fork this translation?",
                "A copy of @" + ownerName + "'s translation, starting from the file in this game as "
                + "it is now. It becomes yours."
                + "\n\nNothing is sent to the site. Publish it when you want to, or never."
                + "\n\nYou will no longer be told when @" + ownerName + "'s version changes, and "
                + "you can no longer merge with it. That part cannot be undone.",
                "Fork",
                () =>
                {
                    TranslatorCore.CreateFork();
                    afterwards?.Invoke();

                    if (!TranslatorCore.ForkIsStillTheCopy)
                        UploadPanel?.OpenForUpload();
                },
                isDanger: true
            );
        }

        /// <summary>
        /// Pull the Main into this branch: download it, merge it in, and ALWAYS
        /// let the player look before anything is written.
        ///
        /// Two rules, both deliberate (analyse/main-to-branch-sync.md):
        /// - the ancestor is the UPSTREAM one, never AncestorCache — feeding this
        ///   merge the branch's own ancestor would read every key the branch owns
        ///   as a deletion made by the Main;
        /// - it is proposed, never auto-applied, even with zero conflicts: content
        ///   coming from someone else does not enter a translation unattended.
        /// </summary>
        public static async Task MergeFromMain()
        {
            var state = TranslatorCore.ServerState;
            if (state?.MainSiteId == null)
            {
                TranslatorCore.LogWarning("[MainMerge] No upstream Main to merge from");
                return;
            }

            int mainId = state.MainSiteId.Value;
            string expectedHash = state.MainHash;

            // The Main this branch hangs from: a lineage this game holds, refreshed, not taken.
            var result = await ApiClient.Download(mainId, update: true);

            var success = result.Success;
            var content = result.Content;
            var fileHash = result.FileHash;
            var error = result.Error;

            RunOnMainThread(() =>
            {
                if (!success || string.IsNullOrEmpty(content))
                {
                    TranslatorCore.LogWarning($"[MainMerge] Could not download the Main: {error}");
                    StatusOverlay?.ShowToast($"Could not fetch the Main: {error}",
                        ToastTone.Off);
                    return;
                }

                var mainContent = TranslatorCore.ParseTranslationsFromJson(content);
                var upstreamAncestor = TranslatorCore.LoadMainAncestor();

                // 🔴 **Without an ancestor, every line the player corrected themselves becomes a
                // conflict PRE-SET TO THE MAIN'S TEXT** (MergePanel seeds each one to TakeRemote).
                // So a first merge would not merely ask a lot of questions: applying it without
                // going through them one by one replaces that person's own work. The default has
                // to be wrong for the answer to be wrong, and here it is.
                //
                // ⚠ **A Branch keeps .mainancestor and nothing else.** Its ordinary ancestor is its
                // OWN published row, not the Main — feeding that in would make every line the
                // branch owns look like a remote deletion (analyse/main-to-branch-sync.md §2).
                //
                // ⚠ Whoever holds the lineage WITHOUT having published into it is the opposite
                // case: their source IS the Main, so .ancestor is the Main as it stood when they
                // took it — exactly the baseline this merge wants. It is used only while
                // .mainancestor is empty, which is the first merge and only that one.
                if (upstreamAncestor.Count == 0
                    && TranslatorCore.ServerState?.Role != LineageRole.Branch
                    && TranslatorCore.AncestorCache.Count > 0)
                {
                    upstreamAncestor = TranslatorCore.AncestorCache;
                    TranslatorCore.LogInfo(
                        $"[MainMerge] First merge: using the download baseline ({upstreamAncestor.Count} entries)");
                }

                var mergeResult = TranslationMerger.MergeWithTags(
                    TranslatorCore.TranslationCache, mainContent, upstreamAncestor);

                TranslatorCore.LogInfo($"[MainMerge] {mergeResult.Statistics.GetSummary()} " +
                    $"(upstream ancestor: {upstreamAncestor.Count} entries)");

                // Shown whatever the conflict count: the summary IS the decision point
                Screens.Show(ScreenId.Merge);
                MergePanel?.SetMergeDataWithTags(mergeResult, mainContent, fileHash ?? expectedHash);
                MergePanel?.SetUpstreamMerge(mainContent, fileHash ?? expectedHash);
                // The Main's baseline is its own (.mainancestor), never this
                // branch's: mixing them is exactly what analyse/main-to-branch-sync.md
                // §2 warns against
                MergePanel?.SetSettingsContext(
                    TranslationSettings.FromCurrentState(),
                    TranslationSettings.FromJsonText(content),
                    TranslatorCore.LoadMainAncestorSettings(),
                    "the Main translation");
            });
        }

        /// <summary>
        /// Fetch the sync state once if it has never arrived. Called when a panel
        /// needs it: "Never" must mean "do not interrupt me", not "leave the mod
        /// ignorant of its own translation". Cheap and idempotent — it does
        /// nothing once the state is known, and never runs twice at a time.
        /// </summary>
        public static void EnsureServerStateKnown()
        {
            if (TranslatorCore.ServerState != null && TranslatorCore.ServerState.Checked) return;

            // ⚠ **Falls through to the public check, exactly as StartSyncWatch does.** This used to
            // stop at CanWatchSync, which is false without an account — so a panel opened by
            // somebody signed out found ServerState null, decided the translation was "local only",
            // and said nothing about the community version it had actually been downloaded from.
            //
            // The same mistake was already fixed once, at the startup call: the token test there
            // duplicated a decision StartSyncWatch makes properly, and shut out the very branch
            // written for people with no account. It was fixed in one place and not the other.
            if (!CanWatchSync(logReason: false))
            {
                // Silent on the reason: this runs on every panel refresh, and a line logged that
                // often is noise rather than information.
                if (TranslatorCore.Config.online_mode) CheckPublicUpdateNow();
                return;
            }

            CheckSyncStateNow();
        }

        /// <summary>True while the one public call below is out.</summary>
        private static bool _forkOriginInFlight;

        /// <summary>
        /// Learn whose work this file was forked from, once, when it is a fork the site has not
        /// already spoken about.
        ///
        /// 🔴 **A fork that has never been published knows the ROW it came from and not the name.**
        /// <c>_forked_from.site_id</c> is written at the fork and the name deliberately is not — a
        /// name read live follows a rename, a name written into a file does not. So the credit
        /// existed on the site's pages and nowhere in the game, which is the one place the file
        /// actually lives until somebody publishes it.
        ///
        /// ⚠ **No account and no permission**: the public check endpoint answers anybody, which is
        /// what makes this work for the very people it is for — a fork needs neither to exist.
        ///
        /// ⚠ **Asked once per row and server**, whatever the answer. A row that is gone answers 404
        /// and asking again would never produce anything; a connection that dropped records
        /// nothing, so the next panel that needs it asks again. Nothing waits and nothing polls:
        /// the trigger is a screen being drawn.
        /// </summary>
        public static void EnsureForkOriginKnown()
        {
            if (_forkOriginInFlight) return;
            if (!TranslatorCore.Config.online_mode) return;
            if (!TranslatorCore.ForkedFromSiteId.HasValue) return;

            // The site already states this file's provenance on its own row: that answer is the
            // authority, and it carries the count as recorded rather than as measured here.
            if (TranslatorCore.ServerState?.Origin != null) return;

            if (TranslatorCore.ForkOriginAsked) return;

            AskForkOrigin(TranslatorCore.ForkedFromSiteId.Value);
        }

        private static async void AskForkOrigin(int siteId)
        {
            _forkOriginInFlight = true;

            try
            {
                // ⚠ No hash: this is not an update check. We hold a translation that LEFT this
                // lineage, so "has it moved" has no meaning here — the only field wanted is who
                // published it. Sending our hash would ask the server a question about two files
                // that have nothing to do with each other.
                var result = await ApiClient.CheckPublicUpdate(siteId, null);

                var success = result.Success;
                var uploader = result.Uploader;
                var status = result.Status;

                RunOnMainThread(() =>
                {
                    _forkOriginInFlight = false;

                    if (success)
                    {
                        TranslatorCore.NoteForkOrigin(siteId, uploader);
                        TranslatorCore.LogInfo(string.IsNullOrEmpty(uploader)
                            ? $"[Fork] Forked from #{siteId}, which names nobody"
                            : $"[Fork] Forked from #{siteId}, published by {uploader}");
                    }
                    else if (status == 404)
                    {
                        TranslatorCore.NoteForkOriginMissing(siteId);
                        TranslatorCore.LogInfo($"[Fork] The translation this was forked from (#{siteId}) is no longer on the site");
                    }
                    else
                    {
                        // Nothing recorded: the next screen that needs it asks again.
                        return;
                    }

                    MainPanel?.RefreshUI();
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    _forkOriginInFlight = false;
                    TranslatorCore.LogWarning($"[Fork] Could not ask who #{siteId} belongs to: {errorMsg}");
                });
            }
        }

        /// <summary>Preconditions shared by both the stream and the polled check.</summary>
        private static bool CanWatchSync(bool logReason = true)
        {
            if (!TranslatorCore.Config.online_mode)
            {
                if (logReason) TranslatorCore.LogInfo("[Sync] Online mode disabled, not watching for updates");
                return false;
            }

            if (string.IsNullOrEmpty(TranslatorCore.Config.api_token))
            {
                if (logReason) TranslatorCore.LogInfo("[Sync] Not authenticated, not watching for updates");
                return false;
            }

            // Having a token in the config is not having presented it: the header is
            // installed during UI init, and a panel refreshing before that would send
            // an anonymous call to an authenticated endpoint. The 401 that comes back
            // is indistinguishable from a revoked token, and signs the player out.
            if (!ApiClient.HasAuthToken)
            {
                if (logReason) TranslatorCore.LogInfo("[Sync] Auth token not installed yet, not watching for updates");
                return false;
            }

            if (string.IsNullOrEmpty(TranslatorCore.FileUuid))
            {
                if (logReason) TranslatorCore.LogInfo("[Sync] No FileUuid, not watching for updates");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Poll the sync state once. The payload is identical to the SSE 'state'
        /// event, so it goes through the same handler: the two paths cannot drift.
        /// </summary>
        private static async void CheckSyncStateNow()
        {
            if (_syncCheckInFlight)
            {
                // An account check already out answers this one. The anonymous check does not:
                // this one is owed, and sent when that comes back — dropped, it cost an hour of a
                // corner that could not say who "you" were.
                if (_publicCheckOut) _accountCheckOwed = true;
                return;
            }
            _syncCheckInFlight = true;

            try
            {
                string uuid = TranslatorCore.FileUuid;
                string localHash = TranslatorCore.ComputeContentHash();

                string json = await ApiClient.FetchSyncState(uuid, localHash);

                RunOnMainThread(() =>
                {
                    _syncCheckInFlight = false;
                    if (string.IsNullOrEmpty(json)) { SyncCheckFailed(); return; }

                    SyncCheckSucceeded();
                    HandleSyncStateEvent(json);
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    _syncCheckInFlight = false;
                    TranslatorCore.LogWarning($"[Sync] Update check failed: {errorMsg}");
                    SyncCheckFailed();
                });
            }
        }

        /// <summary>
        /// Ask about the lineage now, because somebody is about to read it.
        ///
        /// 🔴 The periodic channel can be six hours apart, and the stream carries none of this by
        /// design — so the screen that shows what other people did (contributions waiting, a Main
        /// deleted or gone silent) asks when it opens rather than showing whatever last arrived.
        ///
        /// ⚠ Cheap by construction: the site answers these from a cache keyed on the files' own
        /// hashes, so an unchanged lineage costs a query and no reading at all.
        ///
        /// Silent when there is nothing to ask about — no account, offline, or no translation of
        /// one's own. A call already out does not swallow it: it is owed and sent after.
        /// </summary>
        public static void RefreshLineageNow()
        {
            if (!CanWatchSync(logReason: false)) return;

            // Not dropped when a call is out: CheckSyncStateNow owes it instead (_accountCheckOwed).
            CheckSyncStateNow();
        }

        /// <summary>
        /// Per-frame housekeeping for the polled update check (called from
        /// DrainMainThreadQueue, next to the edit-session tick).
        /// </summary>
        private static void TickSyncCheck()
        {
            if (_nextSyncCheckTime <= 0f || _syncCheckInFlight) return;

            float now = Time.realtimeSinceStartup;
            if (now < _nextSyncCheckTime) return;

            _nextSyncCheckTime = now + _syncCheckIntervalSeconds;

            if (_publicWatchActive) CheckPublicUpdateNow();
            else CheckSyncStateNow();
        }

        /// <summary>
        /// A check came back. Whatever the timer was doing to catch up, the chosen rhythm resumes.
        /// </summary>
        private static void SyncCheckSucceeded()
        {
            if (_syncFailures == 0) return;

            _syncFailures = 0;
            _syncCheckIntervalSeconds = _syncNormalInterval;
            _nextSyncCheckTime = _syncNormalInterval > 0f
                ? Time.realtimeSinceStartup + _syncNormalInterval
                : 0f;

            TranslatorCore.LogInfo("[Sync] The website answered again");
        }

        /// <summary>
        /// A check could not be made. Try again shortly, a few times, then let it go.
        ///
        /// ⚠ This replaced RetryIfStreamStillUndecided, which retried for one reason only — to find
        /// out whether to keep a stream open — and therefore did nothing at all for the player who
        /// had not turned the stream on. The question it answered is still answered, because the
        /// retry it wanted is now the retry everybody gets. See <see cref="SyncRetryDelays"/>.
        /// </summary>
        private static void SyncCheckFailed()
        {
            // ⚠ Only a watch is caught up with. See _syncWatchActive: a question asked by a panel
            // must not turn into a rhythm, least of all for somebody who chose "never".
            if (!_syncWatchActive) return;

            if (_syncFailures >= SyncRetryDelays.Length)
            {
                _syncFailures = 0;
                _syncCheckIntervalSeconds = _syncNormalInterval;
                _nextSyncCheckTime = _syncNormalInterval > 0f
                    ? Time.realtimeSinceStartup + _syncNormalInterval
                    : 0f;

                TranslatorCore.LogInfo(_syncNormalInterval > 0f
                    ? "[Sync] Still no answer — back to the usual rhythm"
                    : "[Sync] Still no answer — nothing more will be asked this session");
                return;
            }

            float delay = SyncRetryDelays[_syncFailures];
            _syncFailures++;

            _syncCheckIntervalSeconds = delay;
            _nextSyncCheckTime = Time.realtimeSinceStartup + delay;

            TranslatorCore.LogInfo($"[Sync] No answer from the website — trying again in {delay / 60f:0.#} min "
                                   + $"({_syncFailures} of {SyncRetryDelays.Length})");
        }

        /// <summary>
        /// Open the permanent stream. Reserved to the "realtime" frequency —
        /// go through StartSyncWatch, which honours the player's choice.
        /// </summary>
        private static void StartSyncStream()
        {
            if (!CanWatchSync()) return;

            string uuid = TranslatorCore.FileUuid;

            StopSyncStream();

            string localHash = TranslatorCore.ComputeContentHash();
            string url = ApiClient.GetSyncSseUrl(uuid, localHash);

            var headers = new Dictionary<string, string>
            {
                { "Authorization", $"Bearer {TranslatorCore.Config.api_token}" }
            };

            _syncSseClient = new SseClient(ApiClient.GetSseHttpClient());

            _syncSseClient.OnEvent += (evt) =>
            {
                // Capture values before RunOnMainThread (IL2CPP safety)
                var eventType = evt.EventType;
                var data = evt.Data;

                RunOnMainThread(() =>
                {
                    // 🔴 **An event about a translation the mod no longer holds is not news - it is
                    // the previous one still talking.** RewatchIfLineageChanged closes this stream
                    // when the lineage changes, but the closing and this callback are not the same
                    // moment: the event was handed to the main thread queue before the stream was
                    // disposed, and it runs afterwards regardless. Applied, it writes the old
                    // lineage's role and ownership over the card of the one now loaded.
                    if (!string.Equals(uuid, TranslatorCore.FileUuid, StringComparison.Ordinal))
                    {
                        TranslatorCore.LogInfo(
                            $"[SyncSSE] Ignoring '{eventType}': it is about the translation we left");
                        return;
                    }

                    switch (eventType)
                    {
                        case "state":
                            HandleSyncStateEvent(data);
                            break;
                        case "translation_updated":
                            HandleTranslationUpdatedEvent(data);
                            break;

                        // The access was cut from the website while this stream was open.
                        //
                        // 🔴 **Without this the mod stayed "signed in" until something else spoke
                        // to the site.** The stream simply stopped, which reads as a network blip,
                        // so the account row went on naming somebody whose every action would now
                        // fail — and the person had no idea why. The relay says which it is
                        // (`code: revoked`), and this hands it to the SAME path an HTTP 401 takes:
                        // sign out locally, say so, refresh. One place decides what a refusal does.
                        case "error":
                            if (ApiReaders.ReadStreamError(ParseOrNull(data)).Revoked)
                            {
                                HandleAuthenticationRejected(
                                    "this access was revoked from your account.");
                            }
                            break;
                    }
                });
            };

            _syncSseClient.OnStateChanged += (state) =>
            {
                RunOnMainThread(() =>
                {
                    SyncConnectionState = state;
                    StatusOverlay?.RefreshOverlay();
                });
            };

            _syncSseClient.OnError += (error) =>
            {
                var errorMsg = error;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogWarning($"[SyncSSE] Permanent error: {errorMsg}");
                    SyncConnectionState = SseConnectionState.Disconnected;
                    // Set server state as checked (even on error) so UI stops showing "checking..."
                    if (TranslatorCore.ServerState == null || !TranslatorCore.ServerState.Checked)
                    {
                        TranslatorCore.ServerState = new ServerTranslationState { Checked = true };
                    }
                    StatusOverlay?.RefreshOverlay();
                    MainPanel?.RefreshUI();
                });
            };

            _syncSseClient.Connect(url, headers);
            TranslatorCore.LogInfo($"[SyncSSE] Connecting for UUID: {uuid}, hash: {localHash?.Substring(0, 16)}...");
        }

        /// <summary>
        /// Stop watching entirely: the stream AND the polled check. Use this on
        /// logout, offline mode or shutdown — stopping only the stream would leave
        /// the timer firing calls nobody asked for any more.
        /// </summary>
        public static void StopSyncWatch()
        {
            StopSyncStream();
            _nextSyncCheckTime = 0f;
            _publicWatchActive = false;
            _syncWatchActive = false;
            _syncFailures = 0;
        }

        /// <summary>
        /// Stop the SSE sync stream only. Internal: callers outside this region
        /// want StopSyncWatch.
        /// </summary>
        private static void StopSyncStream()
        {
            if (_syncSseClient != null)
            {
                _syncSseClient.Disconnect();
                _syncSseClient.Dispose();
                _syncSseClient = null;
            }
            SyncConnectionState = SseConnectionState.Disconnected;
        }

        /// <summary>
        /// Handle the SSE 'state' event — combines check-uuid + check in one payload.
        /// Sent immediately on connect and on reconnect (with Last-Event-ID).
        /// </summary>
        private static void HandleSyncStateEvent(string jsonData)
        {
            try
            {
                var data = ApiClient.ParseJsonSafe(jsonData);

                // 🔴 **A partial answer must not erase what a full one established** — the rule is
                // ApiReaders.ReadSyncState's, held by spec/sse-events' cases: each lineage field is
                // taken from THIS payload only when it carries it, and kept otherwise.
                var serverState = ApiReaders.ReadSyncState(data, TranslatorCore.ServerState,
                    TranslatorCore.Config.api_user);
                bool exists = serverState.Exists;
                LineageRole role = serverState.Role;
                var translation = data["translation"];
                var main = data["main"];

                TranslatorCore.ServerState = serverState;

                // The site named the game this translation is filed under: nothing confirmed here
                // yet takes it as it stands; a confirmed game is never replaced (common GameChoices).
                TranslatorCore.AdoptLineageGame(serverState.Game);

                // The lineage has spoken about its own languages, so the machine stops guessing —
                // this is what repairs every translation whose source stayed "auto" because only
                // an upload used to write it back.
                TranslatorCore.AlignLanguagesFromServer();

                TranslatorCore.LogDebug($"[SyncSSE] State: exists={exists}, role={role}, siteId={serverState.SiteId}");

                // The role is only knowable here, so this is where the permission to stay
                // connected turns into a stream — or stays unused, for want of anything of ours.
                OpenStreamIfOurs();

                // Client-side update detection (URL hash may be stale after reconnection)
                string serverHash = serverState.Hash;
                string localHash = TranslatorCore.ComputeContentHash();
                bool hasUpdate = !string.IsNullOrEmpty(serverHash) && serverHash != localHash;

                // A state can arrive even under "Never": a panel asked for it so it
                // could show the role and the site id. Filling that in is fine;
                // raising an update notice is exactly what was declined.
                bool wantsUpdateNotices = UpdateCheckFrequency.Normalize(
                    TranslatorCore.Config.sync.update_check_frequency) != UpdateCheckFrequency.Never;

                if (hasUpdate && wantsUpdateNotices)
                {
                    // 🔴 **`?.` does not guard a JSON null**, and this is where that cost a state.
                    // `data["translation"]` on a lineage this account holds no row in comes back as
                    // a JValue of type Null — not a C# null — so `?.` passes it straight to the
                    // indexer, which throws "Cannot access child value on JValue". The catch below
                    // then replaced the state THIS event had just established correctly, and the
                    // card fell back to "Never published" over somebody else's published work.
                    // The two blocks above already ask the right question; this one did not.
                    int lineCount = Field(translation, "line_count")?.Value<int>()
                                    ?? Field(main, "line_count")?.Value<int>()
                                    ?? 0;
                    int voteCount = Field(translation, "vote_count")?.Value<int>() ?? 0;

                    TranslatorCore.LogInfo($"[SyncSSE] Update detected: serverHash={serverHash?.Substring(0, 16)}..., localHash={localHash?.Substring(0, 16)}...");
                    DetermineAndApplyUpdateDirection(serverHash, lineCount, voteCount);
                }
                else
                {
                    HasPendingUpdate = false;
                    PendingUpdateInfo = null;
                    PendingUpdateDirection = UpdateDirection.None;
                }

                // The same content as the site's: whatever the file's record still says, nothing
                // is waiting on either side, and every screen has to read it that way.
                TranslatorCore.SettleWhenContentIsPublished(serverHash, localHash);

                MainPanel?.RefreshUI();
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[SyncSSE] Error handling state event: {e.Message}");

                // 🔴 **Only when nothing was established.** This used to overwrite the state this
                // very event had already applied a few lines above, so a failure in the part that
                // merely decides whether to ANNOUNCE an update threw away who owns the lineage:
                // the card went from "Not yours · @Cheetah" to "Never published" three seconds
                // after saying the truth, and the offer to branch or fork went with it.
                //
                // ⚠ The empty "checked" state is still installed when there is none, so a parse
                // that failed outright stops the screen waiting for an answer that never comes.
                if (TranslatorCore.ServerState == null)
                    TranslatorCore.ServerState = new ServerTranslationState { Checked = true };

                MainPanel?.RefreshUI();
            }
        }

        /// <summary>
        /// A named field of a JSON object, or null when there is no object to read it from.
        ///
        /// 🔴 **Because `token?["name"]` is not that.** A key the server sends as null comes back
        /// as a JValue whose Type is Null — an object, in C# terms — so the null-conditional lets
        /// it through and the indexer throws. Every other reader in this handler asks
        /// `Type != JTokenType.Null` by hand; this is that question, written once.
        /// </summary>
        private static JToken Field(JToken token, string name)
        {
            if (token == null || token.Type != JTokenType.Object) return null;
            return token[name];
        }

        /// <summary>An event's data as JSON, or null when it is not — a reader takes null as "nothing said".</summary>
        private static JObject ParseOrNull(string jsonData)
        {
            if (string.IsNullOrWhiteSpace(jsonData)) return null;
            // An event whose data is not the JSON the relay sends: said, and read as nothing said.
            try { return ApiClient.ParseJsonSafe(jsonData); }
            catch (Exception ex) { Faults.Say("TranslatorUIManager.ParseOrNull", ex); return null; }
        }

        /// <summary>
        /// Handle the SSE 'translation_updated' event — real-time notification when
        /// the server translation is modified (upload from another device, merge, etc.).
        /// </summary>
        private static void HandleTranslationUpdatedEvent(string jsonData)
        {
            try
            {
                var updated = ApiReaders.ReadTranslationUpdated(ApiClient.ParseJsonSafe(jsonData));
                string serverHash = updated.FileHash;
                int lineCount = updated.LineCount;
                int voteCount = updated.VoteCount;

                // Update server state hash
                var serverState = TranslatorCore.ServerState;
                if (serverState != null)
                {
                    serverState.Hash = serverHash;
                }

                // Client-side update detection
                string localHash = TranslatorCore.ComputeContentHash();
                bool hasUpdate = !string.IsNullOrEmpty(serverHash) && serverHash != localHash;

                TranslatorCore.LogInfo($"[SyncSSE] Translation updated: serverHash={serverHash?.Substring(0, 16)}..., hasUpdate={hasUpdate}");

                if (hasUpdate)
                {
                    DetermineAndApplyUpdateDirection(serverHash, lineCount, voteCount);
                }
                else
                {
                    // Local content matches server — we're synced
                    HasPendingUpdate = false;
                    PendingUpdateInfo = null;
                    PendingUpdateDirection = UpdateDirection.None;
                    TranslatorCore.SettleWhenContentIsPublished(serverHash, localHash);
                }

                MainPanel?.RefreshUI();
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[SyncSSE] Error handling translation_updated event: {e.Message}");
            }
        }

        /// <summary>
        /// Determine the sync direction (Download/Upload/Merge) and set pending update state.
        /// Shared logic used by both 'state' and 'translation_updated' event handlers.
        /// </summary>
        private static void DetermineAndApplyUpdateDirection(string serverHash, int lineCount, int voteCount)
        {
            // ⚠ MetadataDirty counts as a local change and must stay in: the languages or the notes
            // of a translation can move without a single line of text changing, and a file in that
            // state has something to publish.
            bool hasLocalChanges = TranslatorCore.LocalChangesCount > 0 || TranslatorCore.MetadataDirty;

            // The rule is shared with the manager, which reaches the same verdict from the file on
            // disk — so a game and the window outside it cannot disagree about what is waiting.
            // Reached here only once the caller has established that the content differs, hence
            // passing the two hashes as unequal is exactly what it means.
            switch (Sync.Decide(TranslatorCore.ComputeContentHash(), serverHash,
                                TranslatorCore.LastSyncedHash, hasLocalChanges))
            {
                case SyncDirection.Merge:
                    PendingUpdateDirection = UpdateDirection.Merge;
                    TranslatorCore.LogInfo($"[SyncSSE] CONFLICT: Both local ({TranslatorCore.LocalChangesCount} changes) and server changed - merge needed");
                    break;

                case SyncDirection.Upload:
                    PendingUpdateDirection = UpdateDirection.Upload;
                    TranslatorCore.LogInfo($"[SyncSSE] Local has {TranslatorCore.LocalChangesCount} changes to upload");
                    break;

                case SyncDirection.Download:
                    PendingUpdateDirection = UpdateDirection.Download;
                    TranslatorCore.LogInfo($"[SyncSSE] Server has update: {lineCount} lines");
                    break;

                default:
                    // The content turned out to match after all — the caller compared hashes a
                    // moment ago, and a save can land in between. Nothing to offer.
                    HasPendingUpdate = false;
                    PendingUpdateInfo = null;
                    PendingUpdateDirection = UpdateDirection.None;
                    return;
            }

            HasPendingUpdate = true;
            PendingUpdateInfo = new TranslationCheckResult
            {
                Success = true,
                HasUpdate = true,
                FileHash = serverHash,
                LineCount = lineCount,
                VoteCount = voteCount,
            };

            // Auto-download only if no local changes and no conflict
            if (PendingUpdateDirection == UpdateDirection.Download &&
                TranslatorCore.Config.sync.auto_download)
            {
                TranslatorCore.LogInfo("[SyncSSE] Auto-downloading update...");
                _ = DownloadUpdate();
            }
        }

        #endregion

        #region SSE Merge Completion

        private static SseClient _mergeSseClient;

        /// <summary>
        /// Token of the comparison in flight. A comparison that ends on the server is read back
        /// through the ordinary download; one that ends here can only be read back through it.
        /// </summary>
        private static string _mergeToken;

        /// <summary>
        /// Start listening for merge preview completion via SSE.
        /// When the user completes a merge in the browser, auto-downloads the result.
        /// Called after opening the merge preview URL in the browser.
        /// </summary>
        /// <param name="token">Merge preview token from InitMergePreview API</param>
        /// <param name="translationId">Translation ID to download after merge completes</param>
        public static void StartMergeCompletionListener(string token, int translationId)
        {
            if (string.IsNullOrEmpty(token))
            {
                TranslatorCore.LogWarning("[MergeSSE] No token, skipping merge completion listener");
                return;
            }

            StopMergeCompletionListener();
            // Kept because a comparison that ends HERE has no published version to download:
            // its result is fetched back through the token that produced it.
            _mergeToken = token;

            string url = ApiClient.GetMergeStreamUrl(token);

            _mergeSseClient = new SseClient(ApiClient.GetSseHttpClient());

            _mergeSseClient.OnEvent += (evt) =>
            {
                var eventType = evt.EventType;
                var data = evt.Data;

                RunOnMainThread(() =>
                {
                    if (eventType == "merge_completed")
                    {
                        HandleMergeCompleted(data, translationId);
                    }
                    // The other direction: somebody closed the comparison from the browser. The
                    // screen here describes a token that no longer exists, so it goes with it.
                    else if (eventType == "merge_preview_ended")
                    {
                        TranslatorCore.LogInfo("[MergeSSE] The comparison was closed in the browser");
                        StopMergeCompletionListener();
                        _mergeToken = null;
                        Screens.Hide(ScreenId.Merge);
                        StatusOverlay?.RefreshOverlay();
                    }
                });
            };

            _mergeSseClient.OnError += (error) =>
            {
                var errorMsg = error;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogWarning($"[MergeSSE] Error: {errorMsg}");
                    StopMergeCompletionListener();
                });
            };

            _mergeSseClient.Connect(url);
            TranslatorCore.LogInfo($"[MergeSSE] Listening for merge completion (token: {token.Substring(0, 8)}...)");
        }

        /// <summary>
        /// The server refused our token — revoked from the website, or deleted along with a ban.
        /// Sign out locally rather than keep showing a connected account whose every sync silently
        /// fails, and say why: the reason comes from the server when it gave one. Fires from a
        /// background thread (HTTP), so the UI work is marshalled to the main thread.
        /// </summary>
        private static void HandleAuthenticationRejected(string reason)
        {
            RunOnMainThread(() =>
            {
                // Already signed out (several calls can fail back-to-back): nothing to announce.
                if (string.IsNullOrEmpty(TranslatorCore.Config.api_token)) return;

                TranslatorCore.LogWarning($"[Auth] Token refused by the server — signing out locally. {reason}");
                TranslatorCore.ClearApiSession();

                string message = string.IsNullOrEmpty(reason)
                    ? "Signed out: the server refused this account's token."
                    : "Signed out: " + reason;
                StatusOverlay?.ShowToast(message, ToastTone.Off);

                MainPanel?.RefreshUI();
                StatusOverlay?.RefreshOverlay();
                NotificationDismissed = false;
            });
        }

        /// <summary>
        /// Stop listening for merge preview completion.
        /// </summary>
        public static void StopMergeCompletionListener()
        {
            if (_mergeSseClient != null)
            {
                _mergeSseClient.Disconnect();
                _mergeSseClient.Dispose();
                _mergeSseClient = null;
            }
        }

        /// <summary>
        /// Handle the merge_completed SSE event — auto-download the merged translation.
        /// </summary>
        /// <summary>
        /// Open the comparison page in the browser for a translation.
        ///
        /// <paramref name="toLocal"/> decides what the page is FOR: publishing our version, or
        /// bringing the online one back into our own file without publishing anything. The second
        /// is the only mode that works against a translation we do not own — a branch measuring
        /// itself against its Main.
        ///
        /// 🔴 **This is where the screens learn a comparison has started, exactly as
        /// <see cref="EndComparison"/> is where they learn it is over.** They used to learn it from
        /// a callback each caller passed for its OWN button, so whichever screen was not clicked
        /// went on showing the verb it had just left — and there is no such thing as "the screen
        /// that opened it": the corner notification and the main panel carry the same button, about
        /// the same comparison.
        /// </summary>
        public static async Task OpenComparison(int translationId, bool toLocal)
        {
            // Both sides moved: the page is told, so it opens with the site's own additions shown —
            // hidden by default on a publishing comparison, where they are not a decision.
            bool both = !toLocal && BothMoved;

            var result = await ApiClient.InitMergePreview(translationId, TranslatorCore.BuildTranslationDocument(), toLocal);

            // After the await we may be off the main thread (IL2CPP)
            var success = result.Success;
            var url = result.Url;
            if (both && !string.IsNullOrEmpty(url)) url += (url.Contains("?") ? "&" : "?") + "both=1";
            var token = result.Token;
            var error = result.Error;

            RunOnMainThread(() =>
            {
                if (success && !string.IsNullOrEmpty(url))
                {
                    // Debug only: the URL carries a one-time login token
                    TranslatorCore.LogInfo($"[Compare] Opening {(toLocal ? "local" : "publish")} comparison — "
                                           + $"{TranslatorCore.LocalChangesCount} local change(s), metadata dirty: {TranslatorCore.MetadataDirty}, "
                                           + $"site changed {TranslatorCore.ServerState?.LinesChanged?.ToString() ?? "?"} line(s), {CompareCount?.ToString() ?? "0"} differing");
                    TranslatorCore.OpenUrlSafe(ApiClient.GetMergePreviewFullUrl(url));

                    if (!string.IsNullOrEmpty(token))
                    {
                        StartMergeCompletionListener(token, translationId);
                    }
                }
                else
                {
                    TranslatorCore.LogWarning($"[Compare] Could not open the comparison: {error}");
                    StatusOverlay?.ShowToast("Could not open the comparison page",
                        ToastTone.Off);
                }

                // Both screens, both outcomes — the same pair EndComparison uses. On success they
                // take the way out; on failure they come off "Loading..." and back to the offer.
                MainPanel?.RefreshUI();
                StatusOverlay?.RefreshOverlay();
            });
        }

        /// <summary>
        /// Take back the result of a comparison that was arbitrated in the browser but never
        /// published.
        ///
        /// This file IS ours — our lines, our settings, our lineage — with the decisions applied.
        /// So it replaces the local file wholesale rather than being merged into it: merging
        /// would re-introduce, as "local changes", precisely what the player just chose to drop.
        ///
        /// The content still goes through the same door as any downloaded file
        /// (ApplyDownloadedTranslationFile): valid JSON, non-empty, backed up first. It comes
        /// from our own server round-trip, but "we sent it" is not a reason to skip the checks.
        /// </summary>
        private static async Task ApplyLocalMergeResult(string token)
        {
            if (string.IsNullOrEmpty(token))
            {
                TranslatorCore.LogWarning("[MergeSSE] Comparison ended locally but its token is gone - nothing to apply");
                return;
            }

            var result = await ApiClient.GetMergePreviewResult(token);
            var success = result.Success;
            var content = result.Content;
            var error = result.Error;

            RunOnMainThread(() =>
            {
                if (!success || string.IsNullOrEmpty(content))
                {
                    TranslatorCore.LogWarning($"[MergeSSE] Could not collect the comparison result: {error}");
                    StatusOverlay?.ShowToast("Could not retrieve the comparison result", ToastTone.Off);
                    MainPanel?.RefreshUI();
                    return;
                }

                if (!ApplyDownloadedTranslationFile(content))
                {
                    StatusOverlay?.ShowToast("The comparison result could not be applied", ToastTone.Off);
                    return;
                }

                // Deliberately NOT touching ServerState.Hash or LastSyncedHash: nothing was
                // published, so the online version is exactly where it was. Claiming to be in
                // step with it would hide the update the player still has to send.
                TranslatorCore.ClearProcessingCaches();
                TranslatorCore.LogInfo("[MergeSSE] Comparison result applied locally (nothing published)");
                StatusOverlay?.ShowToast("Comparison applied to your translation", ToastTone.On);
                MainPanel?.RefreshUI();
            });
        }

        private static async void HandleMergeCompleted(string jsonData, int translationId)
        {
            try
            {
                var completed = ApiReaders.ReadMergeCompleted(ApiClient.ParseJsonSafe(jsonData));
                string fileHash = completed.FileHash;
                int lineCount = completed.LineCount;
                bool toLocal = completed.ToLocal;

                TranslatorCore.LogInfo($"[MergeSSE] Merge completed! destination={(toLocal ? "local" : "server")}, lines={lineCount}");

                string mergeToken = _mergeToken;

                // Stop listening — we only need one event
                StopMergeCompletionListener();

                if (toLocal)
                {
                    // Nothing was published: the result is the player's own file, arbitrated.
                    // Downloading the online version here would throw their decisions away and
                    // hand them back exactly what they just chose against.
                    await ApplyLocalMergeResult(mergeToken);
                    return;
                }

                // Auto-download the merged translation — our own lineage, refreshed.
                var result = await ApiClient.Download(translationId, update: true);

                // After await, we may be on a background thread (IL2CPP issue)
                var success = result.Success;
                var content = result.Content;
                var downloadHash = result.FileHash;
                var error = result.Error;

                RunOnMainThread(() =>
                {
                    if (success && !string.IsNullOrEmpty(content))
                    {
                        ApplyDownloadedTranslationFile(content);

                        // Update sync state
                        var serverState = TranslatorCore.ServerState;
                        if (serverState != null)
                        {
                            serverState.Hash = downloadHash ?? fileHash;
                        }
                        TranslatorCore.LastSyncedHash = downloadHash ?? fileHash;

                        // Ancestor first: the file's change count is measured against it.
                        TranslatorCore.SaveAncestorCache();
                        TranslatorCore.SaveCache();

                        // Clear pending update
                        HasPendingUpdate = false;
                        PendingUpdateInfo = null;
                        PendingUpdateDirection = UpdateDirection.None;

                        TranslatorCore.LogInfo("[MergeSSE] Merge result downloaded and applied!");

                        // Clear processing caches so scanner re-evaluates text
                        TranslatorCore.ClearProcessingCaches();

                        MainPanel?.RefreshUI();
                    }
                    else
                    {
                        TranslatorCore.LogWarning($"[MergeSSE] Auto-download after merge failed: {error}");
                        MainPanel?.RefreshUI();
                    }
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogError($"[MergeSSE] Error handling merge_completed: {errorMsg}");
                });
            }
        }

        /// <summary>
        /// Backup the local translations file, overwrite it with new content
        /// and hot-reload it. Shared by merge completion and edit session
        /// saves. Must run on the main thread (ReloadCache touches Unity APIs).
        /// Returns false (and leaves the local file untouched) if the content
        /// is not valid JSON — a corrupted write would make LoadCache reset
        /// the cache and regenerate the file UUID, breaking the lineage.
        /// </summary>
        #region Settings reconciliation

        /// <summary>
        /// Decide what happens to the settings sections when content arrives.
        ///
        /// Two very different starting points, hence the flag:
        /// - a full download has ALREADY overwritten our settings (the file was
        ///   written and reloaded), so keeping ours means putting them back;
        /// - a merge has ignored the incoming settings entirely, so taking
        ///   theirs means applying them.
        ///
        /// Either way the player is only asked about sections BOTH sides moved.
        /// Before this, full downloads silently replaced everything and merges
        /// silently dropped everything — see
        /// analyse/metadata-visibility-and-sync.md §3.
        /// </summary>
        /// <param name="ours">Our settings BEFORE the incoming content was applied</param>
        /// <param name="theirs">The settings carried by the incoming content</param>
        /// <param name="ancestor">The last common state, null when unknown</param>
        /// <param name="incomingAlreadyApplied">True on the full-download paths</param>
        /// <param name="sourceLabel">Where it comes from, in the player's words</param>
        /// <param name="explicitRequest">
        /// True when the player picked THIS translation and asked for it. The
        /// 3-way rule "only I moved, so keep mine" is right for a background
        /// sync and wrong here: they just clicked Download on someone's version,
        /// through a dialog announcing a replacement. Silently handing their own
        /// settings back is the invisible behaviour this whole change removes.
        /// So on an explicit request every difference is put to them, with the
        /// downloaded side ticked.
        /// </param>
        public static void ReconcileSettings(
            TranslationSettings ours,
            TranslationSettings theirs,
            TranslationSettings ancestor,
            bool incomingAlreadyApplied,
            string sourceLabel,
            bool explicitRequest = false)
        {
            if (ours == null || theirs == null) return;

            var plan = SettingsSyncPlan.Build(ours, theirs, ancestor);

            var arbitrated = explicitRequest
                ? plan.Sections.Where(s => s.State != SettingsSectionState.Same).ToList()
                : plan.Decisions;
            var arbitratedNames = arbitrated.Select(s => s.Section).ToList();

            // What nobody needs to arbitrate is settled here and now
            var automatic = (incomingAlreadyApplied
                    ? plan.Sections
                        .Where(s => s.State == SettingsSectionState.OursChanged)
                        .Select(s => s.Section)
                    : plan.AutoAccepted.AsEnumerable())
                .Where(s => !arbitratedNames.Contains(s))
                .ToList();

            if (automatic.Count > 0)
            {
                (incomingAlreadyApplied ? ours : theirs).ApplySections(automatic);
                TranslatorCore.SaveCache();
            }

            if (arbitrated.Count == 0)
            {
                if (automatic.Count > 0) MainPanel?.RefreshUI();
                return;
            }

            if (SettingsChoicePanel == null)
            {
                // No UI to ask with: keep what the player already had rather
                // than take a silent decision on their behalf
                TranslatorCore.LogWarning("[Settings] No panel available - keeping local settings");
                if (incomingAlreadyApplied)
                {
                    ours.ApplySections(arbitratedNames);
                    TranslatorCore.SaveCache();
                }
                return;
            }

            TranslatorCore.LogInfo($"[Settings] Asking about {arbitrated.Count} section(s): "
                + string.Join(", ", arbitratedNames.ToArray()));

            // "Compare" opens the browser side-by-side view — settings included since it can now
            // show them one by one. Offered only when we know WHICH online translation to compare
            // against; without that there is nowhere to go, and a button that leads nowhere is
            // worse than no button.
            int? compareTarget = TranslatorCore.ServerState?.SiteId;
            Action onCompare = compareTarget.HasValue
                ? () => { var _ = OpenComparison(compareTarget.Value, toLocal: true); }
                : (Action)null;

            SettingsChoicePanel.Show(
                arbitrated,
                sourceLabel,
                chosen => ApplySettingsChoice(arbitratedNames, ours, theirs, incomingAlreadyApplied, chosen),
                onCompare,
                () => ApplySettingsChoice(arbitratedNames, ours, theirs, incomingAlreadyApplied, new List<string>()),
                // The backup note belongs to the paths that replaced the file — the ones that
                // took one. Restoring settings touches no file until Apply.
                fileWasBackedUp: incomingAlreadyApplied);
        }

        /// <summary>
        /// Copy the translation file aside before something replaces it. Every path that
        /// overwrites the player's file wholesale calls this — one of them did not, and left no
        /// way back after a community version had taken the place of someone's own work.
        ///
        /// Failure is swallowed on purpose: a backup that cannot be written must not stop the
        /// operation the player asked for, and it is reported rather than silently skipped.
        ///
        /// 🔴 **It no longer writes `translations.json.backup`.** That was ONE file, overwritten
        /// every time, with no date, no reason and no screen able to put it back — so the second
        /// replacement in a session destroyed the copy protecting the first, silently. It is now
        /// one entry in the game's own history (see <see cref="TranslationBackups"/>), which keeps
        /// five, dates them, and says which act caused each.
        ///
        /// ⚠ The reason is not decoration: choosing between five dated copies is a lottery,
        /// choosing between "before installing @Seniorito's translation" and "before writing a
        /// merge" is a decision. Every caller therefore names its act.
        /// </summary>
        public static void BackupCacheFile(BackupReason reason = BackupReason.Unknown,
                                           string by = null)
        {
            TranslationBackups.TakeAutomatic(reason, by);
        }

        /// <summary>
        /// Put the settings back to the online version's, section by section.
        ///
        /// The way back the player had no way to take: after declining a replacement at download
        /// time — or after configuring things locally — nothing could undo it, and nothing even
        /// said the settings had drifted.
        ///
        /// Goes through the same panel and the same code as a download so the gesture reads the
        /// same and the rule holds: nothing is applied until Apply is pressed.
        /// </summary>
        public static void RestoreOnlineSettings()
        {
            var reference = TranslatorCore.GetOnlineSettingsReference();
            if (reference == null || !reference.HasDifferences)
            {
                // The button is hidden in this case; reaching it means the state changed
                // underneath, and doing nothing is the right answer
                TranslatorCore.LogInfo("[Settings] Nothing to restore - settings already match the online version");
                return;
            }

            // ancestor: null and explicitRequest: true — this is not a sync, it is a request.
            // Every section that differs is put to the player, ticked on the online side, and
            // nothing has been applied to the file yet (incomingAlreadyApplied: false).
            ReconcileSettings(
                TranslationSettings.FromCurrentState(),
                reference.Settings,
                null,
                false,
                reference.Label,
                explicitRequest: true);
        }

        private static void ApplySettingsChoice(
            List<string> arbitrated,
            TranslationSettings ours,
            TranslationSettings theirs,
            bool incomingAlreadyApplied,
            List<string> chosen)
        {
            if (incomingAlreadyApplied)
            {
                // Theirs is already in place: restore ours where declined
                var declined = arbitrated.Where(s => !chosen.Contains(s)).ToList();
                ours.ApplySections(declined);
            }
            else
            {
                // Ours is in place: apply theirs where accepted
                theirs.ApplySections(chosen.Where(s => arbitrated.Contains(s)).ToList());
            }

            TranslatorCore.SaveCache();
            MainPanel?.RefreshUI();
            TranslatorCore.LogInfo($"[Settings] Player replaced {chosen.Count} of {arbitrated.Count} section(s)");
        }

        #endregion

        private static bool ApplyDownloadedTranslationFile(string content)
        {
            try
            {
                Newtonsoft.Json.Linq.JObject.Parse(content);
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[UIManager] Refusing to apply downloaded content: not valid JSON ({e.Message})");
                return false;
            }

            BackupCacheFile(BackupReason.Edited);

            // Snapshot our settings BEFORE the file replaces them: the reload
            // below applies the incoming ones wholesale, and this is the only
            // moment ours still exist
            var ourSettings = TranslationSettings.FromCurrentState();
            var ancestorSettings = TranslatorCore.AncestorSettings;

            System.IO.File.WriteAllText(TranslatorCore.CachePath, content);

            // Reload cache to apply new content immediately
            TranslatorCore.ReloadCache(TranslationReload.Replaced);

            ReconcileSettings(ourSettings, TranslationSettings.FromJsonText(content),
                ancestorSettings, incomingAlreadyApplied: true, sourceLabel: "the version you just validated");
            return true;
        }

        #endregion

        #region SSE Edit Session (anonymous live edit in browser)

        private static SseClient _editSessionSseClient;
        private static string _editSessionModKey;
        // Hash of the content currently in the server session — set by our own pushes
        // AND by applying a browser save. Used only to suppress a redundant push (echo).
        private static string _sessionContentHash;
        // Hash of the last browser save we already applied. Set ONLY when a save is
        // applied, NEVER by a push. The SSE server replays the latest save on every
        // reconnection; without a hash that a push can't clobber, an intervening push
        // made the dedup "forget" the applied save and every reconnection re-applied it,
        // overwriting in-game captures made since. This key makes a save idempotent.
        private static string _lastAppliedSaveHash;
        // 3-way merge baseline for browser saves: snapshot when the session starts,
        // updated to the merged result after each apply (never on push). Lets the merge
        // preserve in-game captures the browser never saw while honoring the browser's
        // edits and deletions. See analyse/edit-session-sync-bugs.md.
        private static Dictionary<string, TranslationEntry> _editSessionAncestor;

        // Mod → browser live sync: local file changes are pushed to the session
        // (debounced) so new AI translations / in-game edits show up in the editor
        private const float PushDebounceSeconds = 10f;
        private static volatile bool _pendingLocalPush;   // set by SaveCache (any thread)
        private static bool _pushInFlight;                // main thread only
        private static float _nextPushAllowedTime;        // main thread only

        // Browser presence: the page signals departure (pagehide beacon) and
        // return; the mod ends the session after a grace period without the
        // browser (grace absorbs page refreshes and navigations).
        // ONLY the explicit beacon counts as "left": background tabs get
        // frozen/discarded by the browser (their heartbeat stops) and that
        // must never end a session — the player can stay in-game for hours
        // before coming back to save.
        // ⚠ From the socle, not written here. This file carried its own 90 and its own 600, and
        // the manager carried a 45 and a 300 — four numbers for two questions, none of them aware
        // of the others nor of the fifteen minutes the site actually grants a fresh session.
        private const float BrowserGraceSeconds = EditSessions.BrowserGraceSeconds;
        private static float _browserLeftSince = -1f;     // main thread only, -1 = present

        // Keepalive: extends the server-side TTL for the whole play session,
        // so the session only ever ends on browser close or game shutdown.
        //
        // 🔴 It was 600 here, against a session the site gives 900 to live: ONE lost keepalive sat
        // between a player mid-edit and their session vanishing. The socle derives this from the
        // server's own TTL so two can be lost, and its checks refuse anything else.
        private const float KeepaliveIntervalSeconds = EditSessions.KeepAliveSeconds;
        private static float _nextKeepaliveTime;           // main thread only
        private static bool _keepaliveInFlight;            // main thread only

        /// <summary>True while a live edit session is listening for browser saves.</summary>
        public static bool IsEditSessionActive => _editSessionSseClient != null;

        /// <summary>
        /// Called by TranslatorCore.SaveCache whenever the local file is written.
        /// Cheap and thread-safe: just flags the change, TickEditSession pushes.
        /// </summary>
        public static void NotifyLocalFileChanged()
        {
            if (_editSessionSseClient == null) return;
            _pendingLocalPush = true;
        }

        /// <summary>
        /// The translation on disk has been read again — a download, a merge, a backup put back —
        /// so what is on screen describes a file that is no longer there.
        ///
        /// 🔴 **Called from ReloadCache rather than from its callers.** Of the five ways to reload,
        /// one refreshed; the four that did not included putting a backup back, where the main
        /// panel went on showing the previous translation's languages while the options screen —
        /// which re-reads whenever it opens — showed the new ones. Whoever adds a sixth way will
        /// not have to remember.
        ///
        /// ⚠ Null-safe on purpose: the first load happens before any panel exists.
        /// </summary>
        public static void NotifyTranslationReloaded(TranslationReload what)
        {
            MainPanel?.RefreshUI();

            // ⚠ Not the main panel alone. Everything a translation carries besides its lines — its
            // fonts, its rules, its exclusions, its images, its variables — is shown by the
            // parameters panel, whose lists are otherwise built when their tab is opened and never
            // again. That panel went on listing an image the game had already taken back off.
            TranslationParamsPanel?.RefreshFromTranslation(what);

            // The options screen reads the configuration, which the load may have moved: the file
            // decides the languages, and the setting follows it.
            OptionsPanel?.RefreshFromConfig();

            // And the online half, which is bound to a lineage and had no way of hearing about it.
            RewatchIfLineageChanged();
            RebaseEditSession();
            DropStaleComparison();
        }

        /// <summary>
        /// Let go of a comparison that was about the translation just replaced.
        ///
        /// 🔴 **A comparison is an answer about two exact files, and one of them is gone.** Three
        /// things outlive the reload on their own: the merge screen, still showing conflicts worked
        /// out from the previous file; the stream waiting for the browser to finish that same
        /// comparison; and the token that reads its result back. Applied afterwards, any of them
        /// writes the previous translation's lines into the one now loaded.
        ///
        /// ⚠ **Closed rather than re-based**, unlike the browser edit session next door, and the
        /// difference is what each one IS. A session edits *this game's local translation* — still
        /// true after a restore, so it is handed the new content. A comparison is *this file
        /// against that one*; replace either side and there is nothing left to re-base, only a
        /// question that has to be asked again.
        ///
        /// ⚠ And it is said, because a screen closing on its own is otherwise indistinguishable
        /// from the mod losing its place.
        /// </summary>
        private static void DropStaleComparison()
        {
            EndComparison("the translation was replaced",
                          say: "Comparison closed: the translation was replaced");
        }

        /// <summary>Whether a comparison is in flight — waiting on the browser, or on screen.</summary>
        public static bool IsComparisonOpen =>
            _mergeSseClient != null || !string.IsNullOrEmpty(_mergeToken)
            || (MergePanel != null && MergePanel.Enabled);

        /// <summary>
        /// Let go of the comparison in flight — the one door, whoever asks.
        ///
        /// ⚠ **The site FIRST, because it is what reaches the browser.** Stopping our own listener
        /// is invisible from the page: it holds a token, not a connection to us. The site ends the
        /// token and announces it on the stream, which is how the tab finds out — the same path a
        /// live edit session takes when it is stopped from the game.
        /// </summary>
        /// <param name="why">For the log — what ended it.</param>
        /// <param name="say">Shown in the corner, when the screen it closes was on display.</param>
        public static void EndComparison(string why, string say = null)
        {
            bool wasShowing = MergePanel != null && MergePanel.Enabled;
            bool wasWaiting = _mergeSseClient != null || !string.IsNullOrEmpty(_mergeToken);

            if (!wasShowing && !wasWaiting) return;

            string ending = _mergeToken;
            if (!string.IsNullOrEmpty(ending)) _ = ApiClient.EndMergePreview(ending);

            StopMergeCompletionListener();
            _mergeToken = null;
            Screens.Hide(ScreenId.Merge);

            TranslatorCore.LogInfo($"[Merge] The comparison was let go - {why}");

            if (wasShowing && !string.IsNullOrEmpty(say)) ShowHotkeyFeedback(say);

            MainPanel?.RefreshUI();
            StatusOverlay?.RefreshOverlay();
        }

        /// <summary>
        /// Tell an open browser edit session that the file underneath it has been replaced.
        ///
        /// 🔴 **The session compares against a snapshot, and the snapshot was of the file that is
        /// gone.** A browser save is merged three ways: what the browser sends, what the mod holds
        /// now, and <c>_editSessionAncestor</c> — taken when the session opened. Replace the
        /// translation underneath it and that third one describes neither side: every line of the
        /// old translation the new one does not have reads as "captured in the game since", so the
        /// merge puts them back, and the file ends up a mixture of two translations.
        ///
        /// ⚠ **The session is kept rather than ended**, because nothing is wrong with it: it edits
        /// this game's local translation, and that is still what it edits. What was wrong was the
        /// baseline. So it is taken again from the file just read, the two dedup hashes are
        /// dropped — they are about content nobody holds any more — and the new content is pushed,
        /// so what the browser shows is what the game shows.
        /// </summary>
        private static void RebaseEditSession()
        {
            if (_editSessionSseClient == null) return;

            _editSessionAncestor = SnapshotTranslationCache();
            _sessionContentHash = null;
            _lastAppliedSaveHash = null;
            _pendingLocalPush = true;

            TranslatorCore.LogInfo("[EditSSE] The translation was replaced - the editor is being sent the new one");
        }

        /// <summary>
        /// Point the watch at the translation that is actually loaded.
        ///
        /// 🔴 **A watch is bound to a LINEAGE, and nothing was re-pointing it.** Three latches are
        /// set once per watch and never revisited - <c>_streamDecided</c>, <c>_publicWatchActive</c>
        /// and the stream's own URL, which carries the uuid it was opened with. So loading a
        /// different translation left every one of them describing the previous one, for the rest
        /// of the session.
        ///
        /// 🔴 **Both directions were observed on a real install (2026-09-09), and they look like
        /// two unrelated defects:**
        ///
        /// - starting on somebody else's translation settles "nothing of our own, no stream", so
        ///   switching to one's own published Main afterwards opened nothing and the overlay never
        ///   said Connected again;
        /// - starting on one's own opens a stream on THAT uuid, and it stays open across the
        ///   switch - so a state event for the translation that was left arrived minutes later and
        ///   rewrote the card back to it, while the game went on showing the other one's lines.
        ///
        /// ⚠ **Only a different lineage restarts anything**, which is the same test LoadCache
        /// already applies to the server state it keeps aside: reloading the SAME translation - the
        /// ordinary case, an update pulled and applied - has learned nothing new about the server,
        /// and tearing the stream down would show Connecting... to somebody who never left.
        ///
        /// ⚠ The site row is compared too, not only the uuid: a branch and the Main it contributes
        /// to share a lineage and are two different rows, and the channel for somebody with no
        /// account is keyed by the row alone.
        /// </summary>
        private static void RewatchIfLineageChanged()
        {
            bool sameLineage =
                string.Equals(_watchedUuid, TranslatorCore.FileUuid, StringComparison.Ordinal)
                && _watchedSiteId == TranslatorCore.SourceSiteId;

            if (sameLineage) return;

            TranslatorCore.LogInfo("[Sync] A different translation is loaded - watching that one instead");
            StartSyncWatch();
        }

        /// <summary>
        /// Per-frame housekeeping for the live edit session (called from
        /// DrainMainThreadQueue): debounced local-file pushes and the
        /// browser-absence grace timer.
        /// </summary>
        private static void TickEditSession()
        {
            if (_editSessionSseClient == null) return;

            float now = Time.realtimeSinceStartup;

            if (_browserLeftSince >= 0f && now - _browserLeftSince > BrowserGraceSeconds)
            {
                TranslatorCore.LogInfo("[EditSSE] Browser page gone past grace period, ending session");
                EndEditSessionFromMod("Browser page closed — session ended.");
                return;
            }

            if (_pendingLocalPush && !_pushInFlight && now >= _nextPushAllowedTime)
            {
                _pendingLocalPush = false;
                _pushInFlight = true;
                _nextPushAllowedTime = now + PushDebounceSeconds;
                PushLocalFileToEditSession();
            }

            if (now >= _nextKeepaliveTime && !_keepaliveInFlight)
            {
                _keepaliveInFlight = true;
                _nextKeepaliveTime = now + KeepaliveIntervalSeconds;
                SendEditSessionKeepalive();
            }
        }

        /// <summary>
        /// Periodic server-side TTL extension: the session must survive for
        /// as long as the game runs, whatever the player's editing rhythm.
        /// </summary>
        private static async void SendEditSessionKeepalive()
        {
            try
            {
                string modKey = _editSessionModKey;
                if (string.IsNullOrEmpty(modKey))
                {
                    _keepaliveInFlight = false;
                    return;
                }

                bool alive = await ApiClient.KeepAliveEditSession(modKey);

                RunOnMainThread(() =>
                {
                    _keepaliveInFlight = false;
                    if (!alive)
                    {
                        TranslatorCore.LogInfo("[EditSSE] Session no longer exists server-side, stopping");
                        StopEditSessionListener();
                        ClearPersistedEditSession();
                        TranslationParamsPanel?.OnEditSessionEnded("Session expired — stopped.");
                    }
                });
            }
            catch (Exception ex)
            {
                Faults.Say("TranslatorUIManager.EditSessionKeepalive", ex);
                RunOnMainThread(() => { _keepaliveInFlight = false; });
            }
        }

        /// <summary>
        /// Push the local file to the session so the browser editor sees
        /// in-game changes. Skipped when the file still matches the session
        /// content (e.g. the save we just applied) — natural echo suppression.
        /// </summary>
        private static async void PushLocalFileToEditSession()
        {
            try
            {
                string modKey = _editSessionModKey;
                if (string.IsNullOrEmpty(modKey))
                {
                    _pushInFlight = false;
                    return;
                }

                string localHash = ComputeLocalFileHash();
                if (localHash != null && localHash == _sessionContentHash)
                {
                    _pushInFlight = false;
                    return;
                }

                var result = await ApiClient.UpdateEditSession(modKey);

                // Capture before RunOnMainThread (IL2CPP safety)
                var success = result.Success;
                var sessionGone = result.SessionGone;
                var contentHash = result.ContentHash;
                var browserLeft = result.BrowserLeft;
                var seenSecondsAgo = result.BrowserSeenSecondsAgo;
                var error = result.Error;

                RunOnMainThread(() =>
                {
                    _pushInFlight = false;

                    if (sessionGone)
                    {
                        TranslatorCore.LogInfo("[EditSSE] Session no longer exists server-side, stopping");
                        StopEditSessionListener();
                        ClearPersistedEditSession();
                        TranslationParamsPanel?.OnEditSessionEnded("Session expired — stopped.");
                        return;
                    }

                    if (!success)
                    {
                        // Transient failure: re-arm, the next tick retries after the debounce
                        TranslatorCore.LogWarning($"[EditSSE] Push failed: {error}");
                        _pendingLocalPush = true;
                        return;
                    }

                    // Push only advances the "session content" hash (echo suppression) —
                    // NOT the applied-save hash, so a replayed browser save stays deduped.
                    _sessionContentHash = contentHash;
                    // A successful push also extended the server TTL
                    _nextKeepaliveTime = Time.realtimeSinceStartup + KeepaliveIntervalSeconds;
                    TranslatorCore.LogDebug("[EditSSE] Local changes pushed to the browser editor");

                    // Presence: ONLY the explicit pagehide beacon counts as
                    // "left" — a stale heartbeat just means the tab is frozen
                    // in the background, which must never end the session
                    if (browserLeft)
                    {
                        if (_browserLeftSince < 0f)
                            _browserLeftSince = Time.realtimeSinceStartup;
                    }
                    else
                    {
                        _browserLeftSince = -1f;
                    }
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    _pushInFlight = false;
                    TranslatorCore.LogWarning($"[EditSSE] Push error: {errorMsg}");
                });
            }
        }

        /// <summary>
        /// sha256 of the local translations file, matching the server-side
        /// hash of the session content (same bytes after an applied save).
        /// </summary>
        private static string ComputeLocalFileHash()
        {
            try
            {
                if (!System.IO.File.Exists(TranslatorCore.CachePath)) return null;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    var bytes = System.IO.File.ReadAllBytes(TranslatorCore.CachePath);
                    return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                }
            }
            // The file held by another program for a moment: no hash this time, and it is said.
            catch (Exception ex)
            {
                Faults.Say("TranslatorUIManager.ComputeLocalFileHash", ex);
                return null;
            }
        }

        /// <summary>
        /// End the session from the mod side: server cleanup (idempotent
        /// DELETE), stop listening, notify the panel.
        /// </summary>
        public static async void EndEditSessionFromMod(string reason)
        {
            string modKey = _editSessionModKey;
            StopEditSessionListener();
            ClearPersistedEditSession();

            if (!string.IsNullOrEmpty(modKey))
            {
                await ApiClient.EndEditSession(modKey);
            }

            RunOnMainThread(() =>
            {
                TranslatorCore.LogInfo($"[EditSSE] Session ended: {reason}");
                TranslationParamsPanel?.OnEditSessionEnded(reason);
            });
        }

        /// <summary>
        /// Start listening for edit session saves via SSE.
        /// Unlike the merge listener, the stream stays open across many saves:
        /// each one is downloaded and hot-reloaded so the user sees it in-game.
        /// </summary>
        /// <param name="modKey">Session credential returned by init (or restored from disk).</param>
        /// <param name="resuming">
        /// True when picking a session back up after the game restarted. The merge
        /// baseline is then UNKNOWN — the state the two sides last shared died with
        /// the process — so it must stay empty rather than be guessed. An empty
        /// baseline makes the merge purely additive: keys captured in-game are kept,
        /// the browser wins genuine conflicts, and nothing can be read as a deletion.
        /// Snapshotting the cache instead would be actively wrong: every line
        /// captured in-game and never pushed would look like a browser deletion and
        /// be dropped. The price is that a deletion the browser made while the game
        /// was away comes back — visible and undoable, unlike lost work.
        /// </param>
        public static void StartEditSessionListener(string modKey, bool resuming = false)
        {
            if (string.IsNullOrEmpty(modKey))
            {
                TranslatorCore.LogWarning("[EditSSE] No mod key, skipping edit session listener");
                return;
            }

            // A session running under another key is being abandoned here. Stopping
            // the listener only drops OUR end: the session stays alive server-side,
            // holding one of the slots shared by every user, and the browser tab
            // still attached to it keeps it that way for as long as it is open.
            // Nothing else would ever close it, so close it now.
            string abandonedKey = _editSessionModKey;
            if (!string.IsNullOrEmpty(abandonedKey) && abandonedKey != modKey)
            {
                CloseAbandonedEditSession(abandonedKey);
            }

            StopEditSessionListener();
            _editSessionModKey = modKey;
            _sessionContentHash = null;
            _lastAppliedSaveHash = null;
            // Baseline for the browser-save merge: the file we just handed to the
            // browser. Any key captured in-game after this is "local only" (kept);
            // any key the browser removes relative to this is an honored deletion.
            _editSessionAncestor = resuming ? null : SnapshotTranslationCache();
            _nextKeepaliveTime = Time.realtimeSinceStartup + KeepaliveIntervalSeconds;
            PersistEditSession(modKey);

            string url = ApiClient.GetEditSessionStreamUrl(modKey);

            _editSessionSseClient = new SseClient(ApiClient.GetSseHttpClient());

            _editSessionSseClient.OnEvent += (evt) =>
            {
                var eventType = evt.EventType;
                var data = evt.Data;

                RunOnMainThread(() =>
                {
                    if (eventType == "edit_saved")
                    {
                        HandleEditSessionSaved(data);
                    }
                    else if (eventType == "edit_session_ended")
                    {
                        TranslatorCore.LogInfo("[EditSSE] Edit session ended from the browser");
                        StopEditSessionListener();
                        ClearPersistedEditSession();
                        TranslationParamsPanel?.OnEditSessionEnded(
                            EditSessions.Describe(EditSessionStage.Finished, 0));
                    }
                    else if (eventType == "browser_left")
                    {
                        // pagehide fired (close, refresh or navigation) — start
                        // the grace timer; a rejoin cancels it
                        if (_browserLeftSince < 0f)
                        {
                            _browserLeftSince = Time.realtimeSinceStartup;
                            TranslatorCore.LogDebug("[EditSSE] Browser page left, grace period started");
                        }
                    }
                    else if (eventType == "browser_joined")
                    {
                        _browserLeftSince = -1f;
                        TranslatorCore.LogDebug("[EditSSE] Browser page (re)joined");
                    }
                    else if (eventType == "edit_retranslate")
                    {
                        HandleEditSessionRetranslate(data);
                    }
                });
            };

            _editSessionSseClient.OnError += (error) =>
            {
                var errorMsg = error;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogWarning($"[EditSSE] Error: {errorMsg}");
                    StopEditSessionListener();
                });
            };

            _editSessionSseClient.Connect(url);
            TranslatorCore.LogInfo($"[EditSSE] Listening for edit session saves (key: {modKey.Substring(0, 8)}...)");
        }

        /// <summary>
        /// Release a session the mod no longer follows. Fire-and-forget by
        /// design — the new session must not wait on the old one — but never
        /// unobserved: a failure here only means the server TTL does the job.
        /// </summary>
        private static async void CloseAbandonedEditSession(string modKey)
        {
            try
            {
                TranslatorCore.LogInfo($"[EditSSE] Releasing the replaced session (key: {modKey.Substring(0, 8)}...)");
                await ApiClient.EndEditSession(modKey);
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[EditSSE] Could not release the replaced session: {e.Message}");
            }
        }

        /// <summary>
        /// Stop listening for edit session saves.
        /// </summary>
        public static void StopEditSessionListener()
        {
            if (_editSessionSseClient != null)
            {
                _editSessionSseClient.Disconnect();
                _editSessionSseClient.Dispose();
                _editSessionSseClient = null;
            }
            _editSessionModKey = null;
            _sessionContentHash = null;
            _lastAppliedSaveHash = null;
            _editSessionAncestor = null;
            _pendingLocalPush = false;
            _pushInFlight = false;
            _keepaliveInFlight = false;
            _browserLeftSince = -1f;
            // Nobody left to hand an answer to. The proposals themselves are held by
            // TranslatorCore and simply go nowhere — none of them wrote anything.
            _pageRetranslations.Clear();
        }

        /// <summary>
        /// Best-effort synchronous session end during game shutdown (bounded
        /// wait — the process is exiting). Closing the game is one of the two
        /// legitimate ways a session ends; the server TTL covers hard crashes.
        /// </summary>
        public static void EndEditSessionOnShutdown()
        {
            string modKey = _editSessionModKey;
            StopEditSessionListener();
            ClearPersistedEditSession();
            if (string.IsNullOrEmpty(modKey)) return;

            try
            {
                // 🔴 **Drained before it is deleted.** Ending the session used to discard whatever
                // had been saved in the browser since the last event: somebody clicks Save on the
                // site, quits the game a second later, and their work is gone with nothing said.
                //
                // ⚠ The inversion this removes is what gives it away: a session that survived a
                // CRASH was picked up at the next start and merged, while one ended properly was
                // deleted with its last save inside. Quitting cleanly was worse than being killed.
                //
                // ⚠ Bounded like the delete below — this runs while the game is tearing down, and
                // nothing here may hold that up for more than a moment.
                var pending = ApiClient.GetEditSessionContent(modKey);
                if (pending.Wait(2000) && pending.Result is { Success: true, Content: { } content })
                {
                    // On the main thread by construction: shutdown runs there, which is what makes
                    // it safe to touch the cache from here at all.
                    if (ApplyEditSessionMerge(content))
                        TranslatorCore.LogInfo("[EditSSE] Last browser save applied before closing");
                }

                ApiClient.EndEditSession(modKey).Wait(2000);
                TranslatorCore.LogInfo("[EditSSE] Session ended (game shutdown)");
            }
            catch (Exception e)
            {
                // A frontier with somebody else's server, on a path that must not stop a shutdown.
                // Logged, never swallowed: a save lost here is a save lost for good.
                TranslatorCore.LogWarning($"[EditSSE] Closing the session: {e.GetType().Name}: {e.Message}");
            }
        }

        // ── Surviving a game restart, and staying out of the manager's way ───
        // A crash, a kill or a power cut never sends the DELETE: the session
        // outlives the process, and the browser page is very likely still open
        // with work in it. The mod key is all that is needed to pick it back up,
        // so it is written next to the cache (same convention as ".ancestor" and
        // ".backup") and read once at startup.
        //
        // The file is removed only when the session is really over — never on a
        // mere SSE drop, which would throw away a session the server still holds.
        //
        // ⚠ **The same file is the rendezvous with the manager**, which opens
        // sessions on this very translation while the game is closed. Two of
        // them holding one file means the last to save erases the other, and
        // the site cannot arbitrate: sessions are anonymous, so it cannot tell
        // that two of them are about the same game on the same machine. Hence a
        // holder and a time beside the key — see EditSessions in the socle.

        private static string EditSessionStatePath =>
            TranslatorCore.CachePath + EditSessions.MarkerSuffix;

        /// <summary>
        /// Remember the session credential for the next launch. Encrypted at
        /// rest like the mod's other secrets: `mod_key` is the sole credential
        /// for the session content, and this file sits in a game folder users
        /// routinely hand around (support archives, cloud saves).
        /// </summary>
        private static void PersistEditSession(string modKey)
        {
            try
            {
                var state = new JObject
                {
                    [EditSessions.MarkerKeyField] = TokenProtection.EncryptToken(modKey),
                    // Who and when: the manager reads this file too, and "a session is already
                    // open" is not a question anybody can answer without those two facts.
                    [EditSessions.MarkerHolderField] =
                        EditSessions.Serialize(EditSessions.EditSessionHolder.Game),
                    [EditSessions.MarkerOpenedField] = DateTime.UtcNow.ToString("o")
                };
                System.IO.File.WriteAllText(EditSessionStatePath, state.ToString());
            }
            catch (Exception e)
            {
                // Never fatal: losing this costs the resume, not the session
                TranslatorCore.LogWarning($"[EditSSE] Could not save the session for resuming: {e.Message}");
            }
        }

        /// <summary>
        /// Forget the persisted session. Called only where the session is known
        /// to be finished: ended from either side, or reported gone (404).
        /// </summary>
        private static void ClearPersistedEditSession()
        {
            try
            {
                if (System.IO.File.Exists(EditSessionStatePath))
                    System.IO.File.Delete(EditSessionStatePath);
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[EditSSE] Could not clear the persisted session: {e.Message}");
            }
        }

        /// <summary>
        /// What the marker says: who opened a session on this translation, when, and — when we are
        /// able to read it — the key that can end it.
        /// </summary>
        public class EditSessionMarker
        {
            /// <summary>Null when the key could not be decrypted. Everything else still stands.</summary>
            public string ModKey;

            public EditSessions.EditSessionHolder Holder;

            /// <summary>Null on a marker written before this field existed.</summary>
            public DateTime? OpenedUtc;

            /// <summary>This game's own session, as opposed to one the manager opened.</summary>
            public bool IsOurs { get { return Holder == EditSessions.EditSessionHolder.Game; } }
        }

        /// <summary>
        /// Read the marker, or null when there is none.
        ///
        /// ⚠ **A key we cannot decrypt no longer means "throw it away".** It used to: the only
        /// reading was "this came from another machine, it is worthless". But the same file is now
        /// how the manager and the game keep out of each other's way, and `Secrets` binds to the
        /// USER as well as the machine — so an unreadable key also describes a session opened by
        /// another account of this computer, which is very much alive and none of our business.
        /// The two cases are indistinguishable from here, so the marker is kept and the holder and
        /// the time — which are plain text, deliberately — are handed to the caller to ask with.
        ///
        /// ⚠ **That is a fact about ownership, not a wall.** `Secrets` derives from values any
        /// local account can look up, and says so in its own header; what keeps this safe is that
        /// the key reaches no further than the translation beside it. See the socle, above
        /// `MarkerSuffix`, for what may and may not be written in this file.
        /// </summary>
        private static EditSessionMarker ReadEditSessionMarker()
        {
            try
            {
                if (!System.IO.File.Exists(EditSessionStatePath)) return null;

                var state = JObject.Parse(System.IO.File.ReadAllText(EditSessionStatePath));

                // ⚠ Checked before it is believed, let alone put in a URL. This file is writable by
                // anybody with an account on this computer, so what comes out of it is data.
                string key = TokenProtection.DecryptToken(
                    state[EditSessions.MarkerKeyField]?.Value<string>());
                if (!string.IsNullOrEmpty(key) && !EditSessions.IsPlausibleKey(key)) key = null;

                var marker = new EditSessionMarker
                {
                    ModKey = key,
                    // ⚠ Read through the socle, not compared here. The manager had the same three
                    // lines, and the request that opens a session would have made a third copy —
                    // see ParseHolder for why absent, misspelt or planted all read as the game.
                    Holder = EditSessions.ParseHolder(
                        state[EditSessions.MarkerHolderField]?.Value<string>())
                };

                DateTime opened;
                if (DateTime.TryParse(state[EditSessions.MarkerOpenedField]?.Value<string>(),
                                      System.Globalization.CultureInfo.InvariantCulture,
                                      System.Globalization.DateTimeStyles.AdjustToUniversal
                                      | System.Globalization.DateTimeStyles.AssumeUniversal,
                                      out opened))
                {
                    marker.OpenedUtc = opened;
                }

                if (string.IsNullOrEmpty(marker.ModKey))
                    TranslatorCore.LogWarning("[EditSSE] The session marker's key cannot be read here "
                                            + "(another user of this computer, or a machine change)");

                return marker;
            }
            catch (Exception e)
            {
                // A marker we cannot parse at all says nothing about anybody's session, and
                // keeping it would block every future one on a file nobody can read.
                TranslatorCore.LogWarning($"[EditSSE] Session marker unusable: {e.Message}");
                ClearPersistedEditSession();
                return null;
            }
        }

        /// <summary>
        /// Mod key of a session THIS GAME left open, or null. A session the manager opened is not
        /// ours to resume, discard or keep alive — only to ask about before opening another.
        /// </summary>
        private static string ReadPersistedEditSession()
        {
            var marker = ReadEditSessionMarker();
            return marker != null && marker.IsOurs ? marker.ModKey : null;
        }

        /// <summary>
        /// Offer to pick up a session the previous run left open. Called at startup.
        ///
        /// ASKS rather than acts: resuming merges the browser's saves into the
        /// player's translations file, and doing that unannounced at every launch
        /// turns a helpful feature into an unexplained edit of their data. Only a
        /// cheap keepalive runs before the question — nothing is downloaded and
        /// nothing is written until the player says yes.
        /// </summary>
        public static async void ResumePersistedEditSession()
        {
            if (IsEditSessionActive || _resumeOfferDeclined) return;

            string modKey = ReadPersistedEditSession();
            if (string.IsNullOrEmpty(modKey)) return;

            // Existence check only. Downloading here would pull megabytes for a
            // session the player may well decline.
            bool alive = await ApiClient.KeepAliveEditSession(modKey);

            RunOnMainThread(() =>
            {
                if (!alive)
                {
                    TranslatorCore.LogInfo("[EditSSE] The saved session no longer exists, forgetting it");
                    ClearPersistedEditSession();
                    return;
                }

                if (ConfirmationPanel == null) return;

                ConfirmationPanel.Show(
                    "Live edit session",
                    "A browser edit session was still open when this game last closed.\n\n"
                        + "Resuming brings back what you saved in the browser since, and merges it into your "
                        + "local translations file. Nothing is downloaded or written until you choose.\n\n"
                        + "Declining changes nothing: the session stays as it is, and you will be asked again "
                        + "next time the game starts.",
                    "Resume session",
                    () => CompleteEditSessionResume(modKey),
                    () => _resumeOfferDeclined = true,
                    isDanger: false);
            });
        }

        /// <summary>Declined this run: do not ask twice in the same session.</summary>
        private static bool _resumeOfferDeclined;

        /// <summary>
        /// Second half of the resume, once the player has agreed: fetch the
        /// session content, start listening, and merge. The download does double
        /// duty — it brings back everything saved from the browser while the game
        /// was away, which had nowhere to land at the time.
        /// </summary>
        private static async void CompleteEditSessionResume(string modKey)
        {
            var result = await ApiClient.GetEditSessionContent(modKey);

            // Capture before RunOnMainThread (IL2CPP safety)
            var success = result.Success;
            var content = result.Content;
            var sessionGone = result.SessionGone;
            var error = result.Error;

            RunOnMainThread(() =>
            {
                if (sessionGone)
                {
                    TranslatorCore.LogInfo("[EditSSE] The saved session no longer exists, forgetting it");
                    ClearPersistedEditSession();
                    return;
                }

                if (!success || string.IsNullOrEmpty(content))
                {
                    // Network trouble, not a dead session: keep the file so the
                    // next launch can offer it again rather than stranding the browser
                    TranslatorCore.LogWarning($"[EditSSE] Could not resume the session: {error}");
                    StatusOverlay?.ShowToast("Could not resume the edit session", ToastTone.Off);
                    return;
                }

                // Listener first: the merge below writes the cache, and the
                // resulting push must reach the browser
                StartEditSessionListener(modKey, resuming: true);

                // Applying the server content also sets the merge baseline for
                // everything that follows (see ApplyEditSessionMerge)
                ApplyEditSessionMerge(content);

                TranslatorCore.LogInfo("[EditSSE] Edit session resumed after game restart");
                TranslationParamsPanel?.OnEditSessionResumed();
                MainPanel?.RefreshUI();
                StatusOverlay?.ShowToast("Live edit session resumed", ToastTone.On);
            });
        }

        /// <summary>A session on this translation that somebody else's window is holding.</summary>
        public class BlockingEditSession
        {
            /// <summary>The question to put to the player, already worded by the socle.</summary>
            public string Question;

            /// <summary>
            /// The key, when we can read it. Null means the session belongs to another account of
            /// this computer: we can see it, we cannot end it, and it is not ours to end.
            /// </summary>
            public string ModKey;
        }

        /// <summary>
        /// Is somebody else's window already editing this translation in a browser?
        ///
        /// 🔴 **Two sessions on one file destroy work silently.** Each holds the whole translation
        /// as it stood when it opened and saves it back entire, so the second to save erases
        /// everything the first did. The site cannot notice — sessions are anonymous, it cannot
        /// tell that two of them are the same game on the same machine — so this is decided here,
        /// from the marker the two programs share.
        ///
        /// Returns null when the way is clear, INCLUDING when the session found is this game's own:
        /// that one is closed by <see cref="DiscardPersistedEditSession"/>, which needs no question.
        /// </summary>
        public static async Task<BlockingEditSession> FindBlockingEditSession()
        {
            var marker = ReadEditSessionMarker();
            if (marker == null) return null;

            bool endable = !string.IsNullOrEmpty(marker.ModKey);

            // Ours and readable: not a conflict, just a leftover to close.
            if (endable && marker.IsOurs) return null;

            string when = marker.OpenedUtc.HasValue
                ? "on " + marker.OpenedUtc.Value.ToLocalTime().ToString("d MMM, HH:mm")
                : "at an unknown time";

            if (!endable)
            {
                // Seen, not touchable. Ending it would need the key, and the key is unreadable
                // precisely because it belongs to another account of this computer — the same
                // reason we never write into a game somebody else set up.
                return new BlockingEditSession
                {
                    Question = "A browser editing session for this game was opened from "
                             + EditSessions.HolderName(marker.Holder) + " " + when
                             + " by another user of this computer, or before this game was moved "
                             + "here. It cannot be ended from your account, and two sessions on one "
                             + "translation erase each other's saves. Open yours anyway?"
                };
            }

            var probe = await ApiClient.GetEditSessionState(marker.ModKey);

            if (!EditSessions.MarkerIsLive(probe.Exists))
            {
                // The site has forgotten it. Nothing to ask about, and the marker would otherwise
                // block every future session over a session that ended days ago.
                ClearPersistedEditSession();
                return null;
            }

            return new BlockingEditSession
            {
                Question = EditSessions.ConflictQuestion(marker.Holder, when, probe.PendingChanges),
                ModKey = marker.ModKey
            };
        }

        /// <summary>
        /// End a session another window opened, keeping what the browser saved into it.
        ///
        /// ⚠ **Drained before it is ended**, exactly as our own is on shutdown. Saves the browser
        /// made and nobody fetched exist in the session and NOWHERE else; deleting it first would
        /// destroy work the site told somebody was saved. The merge is purely additive here (no
        /// baseline is known for a session we did not open), so nothing can read as a deletion.
        /// </summary>
        public static async Task TakeOverEditSession(string modKey)
        {
            if (string.IsNullOrEmpty(modKey)) return;

            var result = await ApiClient.GetEditSessionContent(modKey);
            var content = result.Success ? result.Content : null;

            if (!string.IsNullOrEmpty(content))
            {
                var captured = content;
                RunOnMainThread(() =>
                {
                    if (ApplyEditSessionMerge(captured))
                        TranslatorCore.LogInfo("[EditSSE] Took in what the other window's browser had saved");
                });
            }

            await ApiClient.EndEditSession(modKey);
            RunOnMainThread(ClearPersistedEditSession);
        }

        /// <summary>
        /// Close a session left over from a previous run, before opening a new one.
        ///
        /// Without this, every declined or failed resume would strand its session
        /// server-side until it expires, holding one of the few concurrent slots
        /// the site can offer — multiplied by every player who restarts a game.
        /// The mod is the only one able to do this: sessions are anonymous, so the
        /// site cannot tell that two of them belong to the same person.
        /// </summary>
        public static async Task DiscardPersistedEditSession()
        {
            string modKey = ReadPersistedEditSession();
            ClearPersistedEditSession();

            if (string.IsNullOrEmpty(modKey)) return;

            TranslatorCore.LogInfo("[EditSSE] Closing the session left by a previous run");
            await ApiClient.EndEditSession(modKey);
        }

        // The page's per-line requests: the ids already honoured (the browser RE-EMITS every 30s
        // while pending — SSE delivery is not guaranteed — always with the same id) and, for each
        // line in flight, the request it answers. The answer arrives through TranslatorCore's
        // notification with no idea who asked, so this is what tells a browser request apart from
        // an in-game one. The socle's PageRetranslations, which also carries the guards — the
        // Manager answers the same page with the same class.
        private static readonly PageRetranslations _pageRetranslations = new PageRetranslations();

        /// <summary>
        /// Send a finished retranslation back to the browser that asked for it. Subscribed once at
        /// init; raised on the worker thread, and everything it touches is HTTP, so it stays there.
        /// </summary>
        private static void OnRetranslateFinishedForBrowser(string key, string value,
            RetranslateOutcome outcome)
        {
            // Null: the in-game editor asked, and answers itself. Empty: a page too old to send
            // ids, which the site would refuse an answer for.
            string requestId = _pageRetranslations.Settle(key);
            if (string.IsNullOrEmpty(requestId)) return;

            string modKey = _editSessionModKey;
            if (string.IsNullOrEmpty(modKey)) return;

            // Fire and forget: the page frees its waiting row on its own timer if this never
            // arrives, and nothing in the file depends on it.
            _ = ApiClient.SendRetranslationResult(modKey, requestId, key,
                outcome == RetranslateOutcome.Replaced ? value : null, Retranslation.Word(outcome));
        }

        /// <summary>
        /// Handle an edit_retranslate SSE event — the browser asked to
        /// re-translate ONE entry with the player's own AI backend. Runs on
        /// the main thread (dispatched by the SSE handler). Guards:
        /// the request id must be new (browser retries reuse the id),
        /// AI must be enabled, and the key must already exist in OUR cache —
        /// the request key comes from the browser verbatim, and arbitrary
        /// text must never be fed to the player's AI (cost, prompt abuse).
        /// The result comes back through the normal AI worker → SaveCache →
        /// session push pipeline; the debounce is lifted so the browser sees
        /// it as soon as the translation lands.
        /// </summary>
        private static void HandleEditSessionRetranslate(string jsonData)
        {
            try
            {
                var asked = ApiReaders.ReadEditRetranslate(ApiClient.ParseJsonSafe(jsonData));
                string key = asked.Key;

                // The guards, in the socle so the Manager applies the very same ones: a new id,
                // translation on (IsTranslationEnabled, not enable_ai: with the backend set to
                // "none" nothing can answer), and above all a line that IS in our file — the key
                // comes from the browser verbatim, and arbitrary text must never be fed to the
                // player's backend (cost, prompt abuse). Remembered BEFORE the request: the worker
                // can finish before the next line would otherwise run.
                switch (_pageRetranslations.Admit(asked.RequestId, key, TranslatorCore.Config.IsTranslationEnabled,
                                                  TranslatorCore.HasTranslationKey))
                {
                    case PageRequestVerdict.Answer:
                        break;
                    case PageRequestVerdict.Duplicate:
                    case PageRequestVerdict.AlreadyPending:
                        TranslatorCore.LogDebug("[EditSSE] Retranslate request already being answered (browser retry), ignored");
                        return;
                    case PageRequestVerdict.TranslationOff:
                        TranslatorCore.LogWarning("[EditSSE] Retranslate requested but translation is disabled, ignored");
                        return;
                    case PageRequestVerdict.NotInFile:
                        TranslatorCore.LogWarning("[EditSSE] Retranslate requested for a key not in the local file, ignored");
                        return;
                    default:
                        return;
                }

                TranslatorCore.LogInfo("[EditSSE] Browser requested AI retranslation of one entry");

                // A PROPOSAL, like the in-game editor: nothing is written, the page stages it as a
                // pending edit and its own Save decides. The result travels by its own endpoint
                // (SendRetranslationResult) — the content push carries the whole file and skips
                // itself when nothing changed, which is exactly the case here.
                if (!TranslatorCore.RemoveTranslationForRetranslate(key, storeResult: false))
                    _pageRetranslations.Forget(key);
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[EditSSE] Error handling edit_retranslate: {e.Message}");
            }
        }

        /// <summary>
        /// Handle an edit_saved SSE event — download the session content and
        /// hot-reload it so the edit shows up in-game immediately.
        /// </summary>
        private static async void HandleEditSessionSaved(string jsonData)
        {
            try
            {
                var saved = ApiReaders.ReadEditSaved(ApiClient.ParseJsonSafe(jsonData));
                string contentHash = saved.ContentHash;
                int lineCount = saved.LineCount;

                // Reconnections replay the latest save — skip if already applied.
                // Dedup on the applied-save hash (never clobbered by our pushes), so a
                // replay stays idempotent no matter how many pushes happened in between.
                if (!string.IsNullOrEmpty(contentHash) && contentHash == _lastAppliedSaveHash)
                {
                    TranslatorCore.LogDebug("[EditSSE] Save already applied (replay), skipping");
                    return;
                }

                string modKey = _editSessionModKey;
                if (string.IsNullOrEmpty(modKey)) return;

                TranslatorCore.LogInfo($"[EditSSE] Browser saved ({lineCount} lines), downloading...");

                var result = await ApiClient.GetEditSessionContent(modKey);

                // After await, we may be on a background thread (IL2CPP issue)
                var success = result.Success;
                var content = result.Content;
                var error = result.Error;

                RunOnMainThread(() =>
                {
                    if (success && !string.IsNullOrEmpty(content))
                    {
                        // MERGE the browser save with the live cache (not a full replace):
                        // in-game captures made during the session must survive a save that
                        // predates them, while the browser's edits/deletions are honored.
                        if (ApplyEditSessionMerge(content))
                        {
                            // Both hashes advance: the save is now applied (dedup) and it is
                            // the current session content (echo). A push of the merged result
                            // follows via SaveCache→NotifyLocalFileChanged.
                            _lastAppliedSaveHash = contentHash;
                            _sessionContentHash = contentHash;
                            // A save proves the browser is alive
                            _browserLeftSince = -1f;
                            MainPanel?.RefreshUI();
                        }
                    }
                    else
                    {
                        TranslatorCore.LogWarning($"[EditSSE] Download after save failed: {error}");
                    }
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogError($"[EditSSE] Error handling edit_saved: {errorMsg}");
                });
            }
        }

        /// <summary>
        /// Deep copy (fresh Value/Tag/Index entries) of a translation entry set, decoupled
        /// from the source so later in-place edits (SetTranslationFromEditor mutates entries)
        /// can't corrupt it. Metadata keys excluded. Used to snapshot the edit-session merge
        /// baseline.
        /// </summary>
        private static Dictionary<string, TranslationEntry> CopyEntries(IEnumerable<KeyValuePair<string, TranslationEntry>> src)
        {
            // The one copy of a line (TranslationEntry.Clone), fields of the format 2 included.
            var lines = new Dictionary<string, TranslationEntry>();
            if (src != null)
                foreach (var kvp in src) lines[kvp.Key] = kvp.Value;
            return LineSet.Copy(lines, keepIndex: true, format: LineSet.FormatOf(lines));
        }

        private static Dictionary<string, TranslationEntry> SnapshotTranslationCache()
            => CopyEntries(TranslatorCore.TranslationCache);

        /// <summary>
        /// Apply a browser save by MERGING it with the live cache (3-way, tag-aware),
        /// instead of overwriting the file. local = current cache (in-game captures),
        /// remote = the browser's saved content, ancestor = the session baseline.
        /// Keeps captures the browser never saw (Case 1) and honors the browser's edits
        /// and deletions (Case 5); conflicts default to the browser (editor of record).
        /// Returns false without touching anything if the content is unusable.
        /// See analyse/edit-session-sync-bugs.md.
        /// </summary>
        private static bool ApplyEditSessionMerge(string content)
        {
            // Validate JSON up front: ParseTranslationsFromJson swallows parse errors and
            // returns an EMPTY dict — merging that would read as "browser deleted every
            // key" and wipe the file. Refuse anything that isn't valid, non-empty JSON.
            try
            {
                Newtonsoft.Json.Linq.JObject.Parse(content);
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[EditSSE] Refusing to apply: not valid JSON ({e.Message})");
                return false;
            }

            var remote = TranslatorCore.ParseTranslationsFromJson(content);
            if (remote == null || (remote.Count == 0 && TranslatorCore.TranslationCache.Count > 0))
            {
                // Empty remote against a non-empty cache is almost certainly a transport
                // glitch, not a deliberate "delete everything" — refuse to avoid a wipe.
                TranslatorCore.LogWarning("[EditSSE] Refusing to apply: downloaded content has no entries");
                return false;
            }

            // Kept before we rewrite it, named by the act that is about to happen.
            BackupCacheFile(BackupReason.Edited);

            var mergeResult = TranslationMerger.MergeWithTags(
                TranslatorCore.TranslationCache, remote, _editSessionAncestor);

            // Conflicts are already defaulted to the remote (browser) value inside the
            // merge — the browser is the editor of record, so take the merged set as-is.
            // Under the cache's lock, which the worker writes under too.
            TranslatorCore.ReplaceTranslations(mergeResult.Merged);
            // The browser side can carry capture-order indices above our counter.
            TranslatorCore.SyncOrderIndexCounter();

            // Persist the merged result, then reload so in-game text picks up the edits
            // (RestoreAllOriginals + LoadCache + ClearProcessingCaches). SaveCache also
            // schedules a push of the merged file back to the browser.
            TranslatorCore.SaveCache();
            TranslatorCore.ReloadCache(TranslationReload.LinesOnly);

            // New baseline = the SERVER content we just merged against, NOT the merged cache.
            // The merged cache holds captures not yet pushed to the server (push is debounced);
            // if the ancestor included them, the next browser save — whose complete server file
            // still lacks them until our push lands — would read them as deletions (Case 5) and
            // drop them. Anchoring on the remote keeps un-pushed captures "local only" (Case 1 →
            // preserved), while a genuine browser deletion still shows up as ancestor-had /
            // remote-lacks. Deep-copied so later in-place edits can't corrupt it.
            _editSessionAncestor = CopyEntries(remote);

            TranslatorCore.LogInfo($"[EditSSE] Edit merged in-game: {mergeResult.Statistics.GetSummary()}");
            return true;
        }

        #endregion

        #region Server State and Updates

        /// <summary>
        /// Check for mod updates on GitHub.
        /// </summary>
        public static async void CheckForModUpdates()
        {
            if (!TranslatorCore.Config.online_mode)
            {
                TranslatorCore.LogInfo("[ModUpdate] Skipped - online mode disabled");
                return;
            }

            if (!TranslatorCore.Config.sync.check_mod_updates)
            {
                TranslatorCore.LogInfo("[ModUpdate] Skipped - check_mod_updates disabled");
                return;
            }

            try
            {
                string currentVersion = PluginInfo.Version;
                string modLoaderType = TranslatorCore.Adapter?.ModLoaderType ?? "Unknown";

                var result = await GitHubUpdateChecker.CheckForUpdatesAsync(currentVersion, modLoaderType,
                    TranslatorCore.Config.sync.notify_prereleases);

                if (result.Success && result.HasUpdate)
                {
                    // 🔴 **A pending update is a STATE, not an event.** This used to compare the
                    // release against three fields kept in config.json and return early when they
                    // matched — so the notice appeared on the launch that discovered the release
                    // and NEVER again, on any later launch, for as long as it stayed uninstalled.
                    // Nothing was told to skip that version: the mod decided it on its own, and
                    // HasModUpdate stayed false, which also took away the main panel's banner. It
                    // is the recurring root cause of this project — coding the transition instead
                    // of reconciling from what is true right now.
                    //
                    // ⚠ **ModUpdateDismissed is deliberately NOT reset here.** That is the closing
                    // cross, and it must hold for the rest of the session even though this method
                    // runs again on the chosen rhythm. Options → "Check now" does reset it, and
                    // rightly: asking is asking to be shown.
                    HasModUpdate = true;
                    ModUpdateInfo = result;
                    TranslatorCore.LogInfo($"[ModUpdate] Update available: v{result.LatestVersion} (current: v{currentVersion})");
                }
                else if (result.Success)
                {
                    TranslatorCore.LogInfo($"[ModUpdate] Mod is up to date (v{currentVersion})");
                }
                else
                {
                    TranslatorCore.LogWarning($"[ModUpdate] Check failed: {result.Error}");
                }
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[ModUpdate] Error: {e.Message}");
            }
        }

        /// <summary>
        /// Download and apply a translation update directly (no conflicts).
        /// </summary>
        public static async Task DownloadUpdate()
        {
            var serverState = TranslatorCore.ServerState;
            if (serverState?.SiteId == null) return;

            // Capture values for closure
            var siteId = serverState.SiteId.Value;

            try
            {
                var result = await FetchPublishedCopy(siteId, serverState.Hash);

                // After await, we may be on a background thread (IL2CPP issue)
                var success = result.Success;
                var content = result.Content;
                var fileHash = result.FileHash;
                var error = result.Error;

                RunOnMainThread(() =>
                {
                    if (success && !string.IsNullOrEmpty(content))
                    {
                        // Kept first, named by the act: an update coming down from the site.
                        BackupCacheFile(BackupReason.Downloaded,
                                        TranslatorCore.ServerState?.Uploader);

                        // Our settings, captured before the incoming file replaces them
                        var ourSettings = TranslationSettings.FromCurrentState();
                        var ancestorSettings = TranslatorCore.AncestorSettings;

                        // Write new content
                        System.IO.File.WriteAllText(TranslatorCore.CachePath, content);

                        // Reload cache to apply new content immediately
                        TranslatorCore.ReloadCache(TranslationReload.Replaced);

                        // Update server state hash in memory
                        var currentServerState = TranslatorCore.ServerState;
                        if (currentServerState != null)
                        {
                            currentServerState.Hash = fileHash;
                        }

                        // Update LastSyncedHash for multi-device sync detection
                        TranslatorCore.LastSyncedHash = fileHash;
                        // Remember where this file came from: without an account,
                        // this id is the only way to ever hear about a new version
                        TranslatorCore.SourceSiteId = siteId;

                        // Ancestor first: the file's change count is measured against it.
                        TranslatorCore.SaveAncestorCache();
                        TranslatorCore.SaveCache();

                        // Clear all pending update state
                        HasPendingUpdate = false;
                        PendingUpdateInfo = null;
                        PendingUpdateDirection = UpdateDirection.None;

                        TranslatorCore.LogInfo($"[UpdateCheck] Translation updated successfully");

                        ReconcileSettings(ourSettings, TranslationSettings.FromJsonText(content),
                            ancestorSettings, incomingAlreadyApplied: true,
                            sourceLabel: "the newer version online");

                        // Refresh MainPanel to show new translation count
                        MainPanel?.RefreshUI();
                    }
                    else
                    {
                        TranslatorCore.LogWarning($"[UpdateCheck] Download failed: {error}");
                        // Refresh MainPanel in all cases to update status
                        MainPanel?.RefreshUI();
                    }
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogWarning($"[UpdateCheck] Download error: {errorMsg}");
                    // Refresh MainPanel in all cases to update status
                    MainPanel?.RefreshUI();
                });
            }
        }

        /// <summary>
        /// Download remote translations and start merge process.
        /// Uses tag-aware merge to preserve scoring (A/H/V tags).
        /// </summary>
        public static async Task DownloadForMerge()
        {
            var serverState = TranslatorCore.ServerState;
            if (serverState?.SiteId == null) return;

            // Capture values for closure
            var siteId = serverState.SiteId.Value;

            try
            {
                var result = await FetchPublishedCopy(siteId, serverState.Hash);

                // After await, we may be on a background thread (IL2CPP issue)
                var success = result.Success;
                var content = result.Content;
                var fileHash = result.FileHash;
                var error = result.Error;

                RunOnMainThread(() =>
                {
                    if (success && !string.IsNullOrEmpty(content))
                    {
                        // Parse remote translations with tags support
                        var remoteTranslations = TranslatorCore.ParseTranslationsFromJson(content);

                        // Perform 3-way merge with tag preservation
                        var local = TranslatorCore.TranslationCache;
                        var ancestor = TranslatorCore.AncestorCache;

                        var mergeResult = TranslationMerger.MergeWithTags(local, remoteTranslations, ancestor);

                        TranslatorCore.LogInfo($"[Merge] Result: {mergeResult.Statistics.GetSummary()}");

                        if (mergeResult.ConflictCount > 0)
                        {
                            // Real conflicts - show merge panel for user to resolve
                            // SetActive first to ensure UI is constructed before setting data
                            Screens.Show(ScreenId.Merge);
                            MergePanel?.SetMergeDataWithTags(mergeResult, remoteTranslations, fileHash);
                            MergePanel?.SetSettingsContext(
                                TranslationSettings.FromCurrentState(),
                                TranslationSettings.FromJsonText(content),
                                TranslatorCore.AncestorSettings,
                                "your version online");
                        }
                        else
                        {
                            // No real conflicts - auto-apply and notify
                            var ourSettings = TranslationSettings.FromCurrentState();
                            var ancestorSettings = TranslatorCore.AncestorSettings;
                            var remoteSettings = TranslationSettings.FromJsonText(content);

                            ApplyMergeWithTags(mergeResult, fileHash, remoteTranslations, remoteSettings);
                            TranslatorCore.LogInfo($"[Merge] Auto-merged: {mergeResult.Statistics.GetSummary()}");

                            // A merge keeps OUR settings and drops theirs, silently.
                            // Now that the server's are known, they get a say.
                            ReconcileSettings(ourSettings, remoteSettings, ancestorSettings,
                                incomingAlreadyApplied: false, sourceLabel: "your version online");
                        }
                    }
                    else
                    {
                        TranslatorCore.LogWarning($"[Merge] Download failed: {error}");
                    }
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogWarning($"[Merge] Error: {errorMsg}");
                });
            }
        }

        /// <summary>
        /// Apply a merge result and update sync state.
        /// </summary>
        /// <param name="mergeResult">The merge result containing resolved translations</param>
        /// <param name="serverHash">The server hash for sync tracking</param>
        /// <param name="remoteTranslations">The remote translations to save as ancestor (null = use merged)</param>
        /// <summary>
        /// Apply a merge that came from the UPSTREAM Main, not from this
        /// translation's own line on the site.
        ///
        /// Deliberately does NOT touch LastSyncedHash nor AncestorCache: those
        /// track this branch against its own published version, and overwriting
        /// them with the Main's would both lie about what was last uploaded and
        /// destroy the baseline that protects the branch's own keys.
        /// What it does record is the upstream ancestor, so the next merge knows
        /// what the Main changed instead of asking about everything again.
        ///
        /// After this, the branch legitimately differs from its published version:
        /// the imported lines become work to upload.
        /// </summary>
        public static void ApplyUpstreamMergeWithTags(
            MergeResultWithTags mergeResult,
            Dictionary<string, TranslationEntry> mainContent,
            string mainHash,
            TranslationSettings mainSettings = null)
        {
            // 🔴 Kept first. This replaces the player's whole set in memory, and the timer writes
            // it out a moment later — so it is a wholesale replacement like any download, and it
            // was the one family of them that took no copy at all.
            BackupCacheFile(BackupReason.Merged);

            // Under the cache's lock, which the worker writes under too.
            TranslatorCore.ReplaceTranslations(mergeResult.Merged);
            // The Main can carry capture-order indices above our counter
            TranslatorCore.SyncOrderIndexCounter();

            TranslatorCore.SaveCache();

            if (mainContent != null)
            {
                // The Main's settings go into ITS ancestor, never into ours: the
                // two baselines answer different questions and must not mix
                TranslatorCore.SaveMainAncestor(mainContent, mainHash, mainSettings);
            }

            // Against OUR ancestor, untouched above: what we just imported counts
            // as changes waiting to be published on our own translation
            TranslatorCore.RecalculateLocalChanges();

            HasPendingUpdate = TranslatorCore.LocalChangesCount > 0;
            PendingUpdateInfo = null;
            PendingUpdateDirection = HasPendingUpdate ? UpdateDirection.Upload : UpdateDirection.None;
            NotificationDismissed = false;

            TranslatorCore.ReloadCache(TranslationReload.LinesOnly);
            MainPanel?.RefreshUI();

            TranslatorCore.LogInfo($"[MainMerge] Applied: {TranslatorCore.LocalChangesCount} line(s) now waiting to be uploaded");
        }

        public static void ApplyMergeWithTags(MergeResultWithTags mergeResult, string serverHash,
            Dictionary<string, TranslationEntry> remoteTranslations = null,
            TranslationSettings remoteSettings = null)
        {
            // Apply the merged translations with their tags preserved
            // 🔴 Kept first. This replaces the player's whole set in memory, and the timer writes
            // it out a moment later — so it is a wholesale replacement like any download, and it
            // was the one family of them that took no copy at all.
            BackupCacheFile(BackupReason.Merged);

            // Under the cache's lock, which the worker writes under too.
            TranslatorCore.ReplaceTranslations(mergeResult.Merged);
            // The other branch can bring in capture-order indices above our
            // counter — future captures must not reuse them
            TranslatorCore.SyncOrderIndexCounter();

            // Update server state
            var serverState = TranslatorCore.ServerState;
            if (serverState != null)
            {
                serverState.Hash = serverHash;
            }
            TranslatorCore.LastSyncedHash = serverHash;

            // ⚠ The ancestor is settled BEFORE the file is written, here as everywhere else. The
            // count the file carries is the difference against the ancestor, so writing first
            // recorded the difference against the one this merge was about to replace — a number
            // that was already false as it was written, and that nothing came back to correct.
            //
            // Save REMOTE content as ancestor (not merged!)
            // This way LocalChangesCount = our additions that need uploading.
            // The remote SETTINGS go with it when we know them: that baseline is
            // what lets the next sync tell who changed a section.
            if (remoteTranslations != null)
            {
                TranslatorCore.SaveAncestorFromRemote(remoteTranslations, remoteSettings);
            }
            else
            {
                TranslatorCore.SaveAncestorCache();
            }

            // Recalculate local changes (merged vs remote ancestor)
            TranslatorCore.RecalculateLocalChanges();

            // Now the file, which counts again as it writes and so records what is true after the
            // merge: our own additions, waiting to be uploaded.
            TranslatorCore.SaveCache();

            // Set pending update state based on local changes
            // After merge, if we have local additions/changes, we need to upload
            HasPendingUpdate = TranslatorCore.LocalChangesCount > 0;
            PendingUpdateInfo = null;
            PendingUpdateDirection = HasPendingUpdate ? UpdateDirection.Upload : UpdateDirection.None;

            TranslatorCore.LogInfo($"[Merge] Applied with tags. LocalChangesCount={TranslatorCore.LocalChangesCount}, direction={PendingUpdateDirection}");

            // Clear processing caches so scanner re-evaluates all text with merged translations
            TranslatorCore.ClearProcessingCaches();

            // Refresh MainPanel to show updated translation count and sync status
            MainPanel?.RefreshUI();
        }

        /// <summary>
        /// The one door for taking a community translation over the local file: it asks what must
        /// be asked, then hands over to the caller's own download. Two questions, in this order —
        /// another lineage (a separate translation, not an update: the file and its history go),
        /// then unpublished local changes (they go) — and none when there is nothing to lose.
        ///
        /// ⚠ One door, two screens (the Main's community list and the wizard's), since 2026-09-11:
        /// the wizard used to download without asking, and the Main asked with these two dialogs
        /// written inline. A user act has one entry point, and that point carries its conditions.
        /// </summary>
        public static void OfferDownload(TranslationInfo translation, Action proceed)
        {
            if (translation == null || proceed == null) return;

            int localChanges = TranslatorCore.LocalChangesCount;
            int localCount = TranslatorCore.TranslationCache.Count;
            string uploader = People.MentionOf(translation.Uploader, TranslatorCore.Config.api_user);

            bool isDifferentLineage = !string.IsNullOrEmpty(TranslatorCore.FileUuid)
                                      && !string.IsNullOrEmpty(translation.FileUuid)
                                      && translation.FileUuid != TranslatorCore.FileUuid;

            if (isDifferentLineage && localCount > 0)
            {
                ConfirmationPanel?.Show(
                    "Switch to Different Translation?",
                    "This translation is not related to yours — it is a separate translation, not an update.\n\n"
                    + $"Your current translation ({localCount} entries) will be replaced with the translation from {uploader}.\n\n"
                    + "You will lose your current translation and its history.\n\n"
                    + "This cannot be undone.",
                    "Switch Translation",
                    proceed,
                    isDanger: true);
            }
            else if (localChanges > 0)
            {
                ConfirmationPanel?.Show(
                    "Replace Local Translation?",
                    $"You have {localChanges} local change(s) that will be replaced.\n\n"
                    + $"Download '{translation.TargetLanguage}' by {uploader}?",
                    "Replace",
                    proceed,
                    isDanger: true);
            }
            else
            {
                proceed();
            }
        }

        /// <summary>
        /// Download and apply a translation from a TranslationInfo (selected from list).
        /// Used by Wizard and MainPanel community translations.
        /// </summary>
        /// <param name="translation">The translation to download</param>
        /// <param name="onComplete">Callback with (success, message)</param>
        /// <summary>
        /// Why this translation cannot be downloaded by this mod, or null when it can: its file is
        /// written in a format past what this mod reads (common/TranslationFormat). The one answer
        /// every Download button and the door below read, so the button says before the click what
        /// the door would refuse.
        /// </summary>
        internal static string WhyNotDownload(TranslationInfo translation)
            => translation != null && !TranslationFormat.Reads(TranslationFormat.Current, translation.FormatVersion)
                ? TranslationFormat.UpdateTheMod
                : null;

        /// <summary>
        /// What is said when a translation was taken: the act, and — once, at the moment — what a file of a format beyond the format 1 means for
        /// an older UGT Mod (<see cref="TranslationFormat.OlderModsCannotRead"/>, the socle's sentence, whatever the format is).
        /// </summary>
        private static string WithTheFormat(string done, TranslationInfo translation)
            => translation != null && translation.FormatVersion > 1 ? done + " " + TranslationFormat.OlderModsCannotRead(translation.FormatVersion) : done;

        public static async Task DownloadTranslation(TranslationInfo translation, Action<bool, string> onComplete = null)
        {
            if (translation == null)
            {
                onComplete?.Invoke(false, "No translation selected");
                return;
            }

            // A file this mod would read wrong and write back damaged (common/TranslationFormat).
            string tooNew = WhyNotDownload(translation);
            if (tooNew != null)
            {
                onComplete?.Invoke(false, tooNew);
                return;
            }

            // Capture values for closure
            var translationId = translation.Id;
            var translationUploader = translation.Uploader;
            var translationFileHash = translation.FileHash;
            var translationType = translation.Type;
            var translationNotes = translation.Notes;
            var translationResourcesUrl = translation.ResourcesUrl;
            var translationGame = translation.Game;
            var translationSourceLang = translation.SourceLanguage;
            var translationTargetLang = translation.TargetLanguage;

            try
            {
                var result = await ApiClient.Download(translationId, update: TranslatorCore.IsUuidMatch(translation.FileUuid));

                // After await, we may be on a background thread (IL2CPP issue)
                var success = result.Success;
                var content = result.Content;
                var fileHash = result.FileHash;
                var error = result.Error;

                RunOnMainThread(() =>
                {
                    if (success && !string.IsNullOrEmpty(content))
                    {
                        // Our settings, captured before the incoming file replaces them
                        var ourSettings = TranslationSettings.FromCurrentState();
                        var ancestorSettings = TranslatorCore.AncestorSettings;

                        // Same safety net as the other paths that replace the file wholesale.
                        // 🔴 This one overwrote a player's own work with a community version and
                        // left nothing behind — while the settings dialog promised a backup. It is
                        // the reason the copy is now named by its act and kept five deep: one
                        // overwritten file could not survive a second replacement in one session.
                        BackupCacheFile(BackupReason.Installed, translationUploader);

                        // Write content to file
                        System.IO.File.WriteAllText(TranslatorCore.CachePath, content);
                        TranslatorCore.ReloadCache(TranslationReload.Replaced);

                        // Update server state
                        TranslatorCore.SourceSiteId = translationId;

                        // What a download knows, and nothing beyond it.
                        //
                        // ⚠ Checked, Role, IsOwner and MainUsername are DELIBERATELY absent.
                        // Download is a PUBLIC endpoint: it says who published this file, never
                        // who we are to it. A role deduced here from a username comparison is
                        // what made a plain download announce "[BRANCH]" to someone who had never
                        // uploaded anything — and, logged out, api_user is empty so EVERY download
                        // deduced "branch", including of one's own translation.
                        //
                        // Being a branch means having uploaded into a lineage whose main belongs
                        // to someone else. That is the server's answer to give (check-uuid, or the
                        // sync stream), and until one of them answers it is UNKNOWN — which is
                        // exactly what leaving Checked false says. Same convention as the public
                        // watch in CheckPublicUpdateNow. See
                        // analyse/false-branch-role-after-download.md.
                        TranslatorCore.ServerState = new ServerTranslationState
                        {
                            Exists = true,
                            SiteId = translationId,
                            Uploader = translationUploader,
                            Hash = fileHash ?? translationFileHash,
                            Type = translationType,
                            Notes = translationNotes,
                            ResourcesUrl = translationResourcesUrl,
                            SourceLanguage = translationSourceLang,
                            TargetLanguage = translationTargetLang,
                            // The game it is filed under, from the listing it was taken from.
                            Game = translationGame
                        };

                        // 🔴 **Taking a translation from the site fixes the game when nothing did
                        // yet** (user, 2026-10-05: "si un jeu est téléchargé, il a été publié"). A
                        // game already confirmed here is never replaced: a difference is asked about
                        // under the game's name (common GameChoices.Adopt).
                        if (TranslatorCore.ConfirmedGame == null && GameChoices.Adopt(null, translationGame) is GameChoice taken)
                            TranslatorCore.ConfirmGame(taken);

                        // Taking somebody's translation settles what languages this game is now
                        // being played in. Before this, a download left the configuration on the
                        // previous pair — the manager wrote the target on install, the mod wrote
                        // nothing at all — so the mod went on translating towards one language
                        // over a file written in another.
                        TranslatorCore.AlignLanguagesFromServer();

                        // Update sync state before saving (so SaveCache persists the hash)
                        TranslatorCore.LastSyncedHash = fileHash ?? translationFileHash;

                        // Ancestor first, then the file: the change count written into the file
                        // is measured against the ancestor, so the order decides whether it is true.
                        TranslatorCore.SaveAncestorCache();
                        TranslatorCore.SaveCache();
                        HasPendingUpdate = false;
                        PendingUpdateDirection = UpdateDirection.None;

                        TranslatorCore.LogInfo($"[Download] Downloaded translation #{translationId} from @{translationUploader}");

                        // The player picked this translation and confirmed a
                        // replacement: every difference goes to them, ticked on
                        // the downloaded side. Deciding for them here would undo
                        // the very gesture they just made.
                        ReconcileSettings(ourSettings, TranslationSettings.FromJsonText(content),
                            ancestorSettings, incomingAlreadyApplied: true,
                            sourceLabel: $"the translation by @{translationUploader}",
                            explicitRequest: true);

                        MainPanel?.RefreshUI();
                        onComplete?.Invoke(true, WithTheFormat("Downloaded successfully!", translation));
                    }
                    else
                    {
                        onComplete?.Invoke(false, error ?? "Download failed");
                    }
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogWarning($"[Download] Error: {errorMsg}");
                    onComplete?.Invoke(false, errorMsg);
                });
            }
        }

        /// <summary>
        /// Download a translation and merge with local changes.
        /// Shows MergePanel if conflicts exist.
        /// </summary>
        /// <param name="translation">The translation to merge with</param>
        /// <param name="onComplete">Callback with (success, message) - only called if no conflicts</param>
        public static async Task DownloadAndMerge(TranslationInfo translation, Action<bool, string> onComplete = null)
        {
            if (translation == null)
            {
                onComplete?.Invoke(false, "No translation selected");
                return;
            }

            // Capture values for closure
            var translationId = translation.Id;
            var translationUploader = translation.Uploader;
            var translationFileHash = translation.FileHash;
            var translationType = translation.Type;
            var translationNotes = translation.Notes;
            var translationResourcesUrl = translation.ResourcesUrl;
            var translationGame = translation.Game;

            try
            {
                var result = await ApiClient.Download(translationId, update: TranslatorCore.IsUuidMatch(translation.FileUuid));

                // After await, we may be on a background thread (IL2CPP issue)
                var success = result.Success;
                var content = result.Content;
                var fileHash = result.FileHash;
                var error = result.Error;

                RunOnMainThread(() =>
                {
                    if (success && !string.IsNullOrEmpty(content))
                    {
                        // Same parser and same merger as every other path.
                        //
                        // What stood here before read the file as Dictionary<string,object>
                        // and kept only the entries whose value `is string`, i.e. the LEGACY
                        // format alone: against a file written as {"v":...,"t":...} — every
                        // file today — it collected nothing. And the merge that followed ran
                        // on flattened strings, so the applied result rewrote every tag to
                        // "A", quietly demoting human and validated lines to "AI".
                        // This is the wizard, the very first contact with a community
                        // translation. See analyse/sync-paths-audit.md §2.
                        var remoteTranslations = TranslatorCore.ParseTranslationsFromJson(content);

                        var mergeResult = TranslationMerger.MergeWithTags(
                            TranslatorCore.TranslationCache,
                            remoteTranslations,
                            TranslatorCore.AncestorCache);

                        TranslatorCore.LogInfo($"[Merge] Result: {mergeResult.Statistics.GetSummary()}");

                        // Update server state to track this translation.
                        //
                        // ⚠ No Checked, Role, IsOwner or MainUsername here either — same reason as
                        // in DownloadTranslation above: merging someone's file in tells us nothing
                        // about who we are to it. The role is the server's to give.
                        TranslatorCore.ServerState = new ServerTranslationState
                        {
                            Exists = true,
                            SiteId = translationId,
                            Uploader = translationUploader,
                            Hash = fileHash ?? translationFileHash,
                            Type = translationType,
                            Notes = translationNotes,
                            ResourcesUrl = translationResourcesUrl,
                            Game = translationGame
                        };

                        if (mergeResult.ConflictCount > 0)
                        {
                            // Show merge panel for user to resolve conflicts
                            // SetActive first to ensure UI is constructed before setting data
                            Screens.Show(ScreenId.Merge);
                            MergePanel?.SetMergeDataWithTags(mergeResult, remoteTranslations, fileHash);
                            MergePanel?.SetSettingsContext(
                                TranslationSettings.FromCurrentState(),
                                TranslationSettings.FromJsonText(content),
                                TranslatorCore.AncestorSettings,
                                $"the translation by @{translationUploader}",
                                explicitRequest: true);
                            // Don't call onComplete - MergePanel handles the rest
                        }
                        else
                        {
                            // No conflicts - apply merge directly
                            var ourSettings = TranslationSettings.FromCurrentState();
                            var ancestorSettings = TranslatorCore.AncestorSettings;
                            var remoteSettings = TranslationSettings.FromJsonText(content);

                            ApplyMergeWithTags(mergeResult, fileHash, remoteTranslations, remoteSettings);
                            onComplete?.Invoke(true, WithTheFormat("Merged successfully!", translation));

                            // First contact with a community translation: its
                            // fonts and exclusions are usually the reason it
                            // reads correctly, so they must not be dropped —
                            // and the player asked for THIS one, so they arbitrate
                            ReconcileSettings(ourSettings, remoteSettings, ancestorSettings,
                                incomingAlreadyApplied: false,
                                sourceLabel: $"the translation by @{translationUploader}",
                                explicitRequest: true);
                        }
                    }
                    else
                    {
                        onComplete?.Invoke(false, error ?? "Download failed");
                    }
                });
            }
            catch (Exception e)
            {
                var errorMsg = e.Message;
                RunOnMainThread(() =>
                {
                    TranslatorCore.LogWarning($"[Merge] Error: {errorMsg}");
                    onComplete?.Invoke(false, errorMsg);
                });
            }
        }

        #endregion

        /// <summary>
        /// Show the wizard panel (first run or manual trigger).
        /// </summary>
        public static void ShowWizard()
        {
            Screens?.ShowWizard();
        }

        /// <summary>
        /// Show the main settings panel.
        /// </summary>
        public static void ShowMain()
        {
            if (Screens == null) return;
            Screens.ShowMain();
            BootstrapInterfaceFontOnce();
        }

        /// <summary>
        /// First-show bootstrap for the mod UI font + translation. Runs once, when the UI is first
        /// opened: custom fonts are loaded, panels are active and the translation worker is running —
        /// unlike init time, where an early pass finds no custom font and no worker.
        /// </summary>
        private static void BootstrapInterfaceFontOnce()
        {
            if (_uiFontBootstrapped) return;
            _uiFontBootstrapped = true;
            // The start applied the window font already; asked again now that custom fonts are
            // loaded — a verdict of "missing" cached before them must not stand.
            TranslatorCore.InvalidateInterfaceFontAvailability();
            ApplyInterfaceFont(keepIfSame: true);
            RefreshOwnUITranslation();
        }

        /// <summary>
        /// Toggle the main settings panel visibility.
        /// </summary>
        public static void ToggleMain()
        {
            if (Screens == null) return;
            // The router's act: in one window it opens on the section shown last (ScreenRouter.ToggleMain).
            // Closing the one window by its hotkey drops what its sections hold: asked first.
            var up = VisibleSectionPanel();
            if (up != null)
            {
                LeaveWindow(up, () => Screens.ToggleMain(), ownDiscarded: false);
                return;
            }
            Screens.ToggleMain();
            if (Screens.AnyVisible) BootstrapInterfaceFontOnce();
        }

        /// <summary>The screen a section panel is, for the router.</summary>
        private static ScreenId? SectionOf(Panels.TranslatorPanelBase panel) =>
            ReferenceEquals(panel, MainPanel) ? ScreenId.Main
            : ReferenceEquals(panel, TranslationParamsPanel) ? ScreenId.TranslationParameters
            : ReferenceEquals(panel, OptionsPanel) ? ScreenId.Options
            : (ScreenId?)null;

        /// <summary>
        /// Leaving a window (Intents.LeaveWindow). 🔴 **Asked, never dropped without a word** (user,
        /// 2026-10-15, the convention a window with an Apply follows): the choices waiting in the
        /// window — every section of the one window, since closing one closes it — are named with
        /// their count, Discard leaves, Cancel goes back to them. Not Apply from here: an Apply may
        /// ask a question of its own (the source language), and two questions stacked on one
        /// dialog is how an answer lands on the wrong one.
        /// </summary>
        public static void LeaveWindow(Panels.TranslatorPanelBase from, Action leave, bool ownDiscarded)
        {
            var held = new List<(Panels.TranslatorPanelBase Panel, ScreenId Screen, int Count)>();
            void Consider(Panels.TranslatorPanelBase panel)
            {
                if (panel == null || (ownDiscarded && ReferenceEquals(panel, from))) return;
                var screen = SectionOf(panel);
                int count = panel.PendingChanges;
                if (screen != null && count > 0) held.Add((panel, screen.Value, count));
            }
            if (Screens != null && Screens.OneWindow && SectionOf(from) != null)
            {
                Consider(MainPanel);
                Consider(TranslationParamsPanel);
                Consider(OptionsPanel);
            }
            else Consider(from);

            if (held.Count == 0 || !Intents.CanConfirm()) { leave(); return; }

            var lines = new List<string>();
            foreach (var h in held)
                lines.Add($"{h.Panel.Name}: {h.Count} {(h.Count == 1 ? "change" : "changes")} not applied.");
            var back = held[0];
            Intents.Confirm("Unapplied changes", string.Join("\n", lines.ToArray()), "Discard",
                onConfirm: leave,
                onCancel: () => Screens?.Show(back.Screen),
                isDanger: true);
        }

        /// <summary>
        /// Open the Inspector Panel in the specified mode.
        /// Exclusion mode: select elements to exclude from translation.
        /// BitmapReplace mode: select images to replace with translated versions.
        /// </summary>
        public static void OpenInspectorPanel(Panels.InspectorMode mode = Panels.InspectorMode.Exclusion)
        {
            if (InspectorPanel == null) return;
            InspectorPanel.SetMode(mode);
            Screens.Show(ScreenId.Inspector);
        }

        /// <summary>
        /// Hide all panels including status overlay.
        /// </summary>
        /// <summary>
        /// The section bar, every frame the interface runs: up beside the section up in one window,
        /// as tall as it and against its left edge — down otherwise. Its pressed button and the
        /// counts of unapplied choices follow (SectionBarPanel.Show).
        ///
        /// ⚠ Placed here and not by either panel: a panel names no other panel (UiBoundaryChecks),
        /// and the manager is what holds both.
        /// </summary>
        /// <summary>
        /// The bar was placed beside its section on the last frame — what the Main reads to put its
        /// own buttons to the other sections away. 🔴 Read from what happened, never from the
        /// setting alone: a bar that fails to show must not leave the window with no way to the
        /// other sections (2026-10-14, a placing call missing on IL2CPP left exactly that).
        /// </summary>
        public static bool SectionBarShown { get; private set; }

        /// <summary>The section's title bar the head row copies, held so a frame allocates nothing.</summary>
        private static float _sectionBarHeldAt;
        private static Panels.TranslatorPanelBase _sectionHeldBesideBar;
        private static GameObject _sectionTitleOf;
        private static Components.Host _sectionTitle, _sectionWindow;

        private static void TickSectionBar()
        {
            SectionBarShown = false;
            if (SectionBar == null || Screens == null) return;
            var up = Screens.OneWindow ? Screens.VisibleSection : null;
            var section = VisibleSectionPanel();
            if (section == null || section.WindowRect == null)
            {
                _sectionHeldBesideBar = null;
                if (SectionBar.Enabled) SectionBar.SetActive(false);
                return;
            }
            if (!SectionBar.Enabled) SectionBar.SetActive(true);

            var window = section.WindowRect;
            var bar = SectionBar.WindowRect;
            if (bar == null) return;
            float width = SectionBar.CurrentWidth;
            // The bar came up or changed width (folded, opened, a count appeared): the window is
            // held again so the bar stays on the screen (EnsureValidPosition).
            if (Math.Abs(width - _sectionBarHeldAt) > 0.5f || !ReferenceEquals(section, _sectionHeldBesideBar))
            {
                _sectionBarHeldAt = width;
                _sectionHeldBesideBar = section;
                SectionBarShown = true;
                section.EnsureValidPosition();
                SectionBarShown = false;
            }
            var size = new Vector2(width, window.rect.height);
            if (bar.sizeDelta != size) bar.sizeDelta = size;
            // 🔴 **The section's movement and fade are the bar's** (2026-10-14: « le menu arrive pas
            // en même temps que le reste de la fenêtre »). A window opening is held out of sight while
            // it settles, then grows into place (Appearances, the focus pass): the bar takes the same
            // scale, and sits against the edge at that scale. Its alpha is written by the focus pass
            // itself, beside its section's (ApplyFocusAppearance) — one writer, never a frame behind.
            var scale = window.localScale;
            if (bar.localScale != scale) bar.localScale = scale;
            // 🔴 **By the window's corners, never its anchored position** (2026-10-14: the window
            // grown from its top edge, the bar grew downward). A resize by an edge moves that edge,
            // and how the window's anchors and pivot carry it is the dragger's business; its corners
            // are where it IS. The bar's centre: the middle of the window's left edge, half the
            // bar's width further left, one pixel over the edge so no seam shows.
            // ⚠ TransformPoint, never GetWorldCorners: an array parameter is missing from the
            // interop on IL2CPP (MissingMethodException every frame, 2026-10-14; UIHelpers says why).
            var local = window.rect;
            var leftMiddle = window.TransformPoint(new Vector3(local.xMin, local.center.y, 0f));
            float unit = window.lossyScale.x;
            var at = leftMiddle - window.right * ((width / 2f - 1f) * unit);
            if ((bar.position - at).sqrMagnitude > 0.0001f) bar.position = at;

            // The head row continues the section's title bar: same height, same colour — which the
            // focus pass sets lighter while the window has the keyboard.
            if (section.TitleBar != null)
            {
                if (!ReferenceEquals(_sectionTitleOf, section.TitleBar))
                {
                    _sectionTitleOf = section.TitleBar;
                    _sectionTitle = new Components.Host(section.TitleBar);
                    _sectionWindow = new Components.Host(section.UIRoot);
                }
                SectionBar.MatchHead(_sectionTitle, _sectionWindow);
            }

            SectionBar.Show(up.Value, TranslationParamsPanel?.PendingChanges ?? 0, OptionsPanel?.PendingChanges ?? 0);
            SectionBarShown = true;
        }

        /// <summary>
        /// One window or separate ones was changed in Mod Options. Into one window: the section
        /// asked from (Mod Options, where Apply was pressed) stays where it is and at its size,
        /// and becomes the window the other sections share; the other two go. Into separate
        /// windows: the section up stays where it is and keeps the keyboard; the other two become
        /// windows of their own again, and the Main comes up behind it — the window the others
        /// open from (user, 2026-10-14).
        /// </summary>
        public static void ApplyWindowLayout()
        {
            if (Screens == null) return;
            bool one = TranslatorCore.Config.OneWindow;
            if (Screens.OneWindow == one) return;
            if (one)
            {
                OptionsPanel?.GiveSectionRect();
                Screens.Hide(ScreenId.Main);
                Screens.Hide(ScreenId.TranslationParameters);
                Screens.OneWindow = true;
            }
            else
            {
                var up = VisibleSectionPanel();
                Screens.OneWindow = false;
                foreach (var section in new Panels.TranslatorPanelBase[] { MainPanel, TranslationParamsPanel, OptionsPanel })
                    if (section != null && !ReferenceEquals(section, up)) section.BecomeOwnWindow();
                // A section hidden with choices waiting comes up as its window, the choices kept:
                // put away it would drop them at its next opening, without a word.
                foreach (var section in new Panels.TranslatorPanelBase[] { TranslationParamsPanel, OptionsPanel })
                {
                    if (section == null || ReferenceEquals(section, up) || section.PendingChanges == 0) continue;
                    KeepingChoices = true;
                    try { Screens.Show(SectionOf(section).Value); }
                    finally { KeepingChoices = false; }
                }
                if (up != null && !ReferenceEquals(up, MainPanel))
                {
                    Screens.Show(ScreenId.Main);
                    // Back in front, and the keyboard stays where the person was working.
                    up.SetActive(true);
                    _focusAfterOpening = up;
                }
            }
            MainPanel?.RefreshOpenerStates();
        }

        /// <summary>
        /// A window that keeps the keyboard although another just opened beside it — what
        /// TickNewlyOpenedPanels gives it once, instead of the newcomer.
        /// </summary>
        private static Panels.TranslatorPanelBase _focusAfterOpening;

        /// <summary>
        /// A section put up as a window of its own, keeping the choices it held hidden in the one
        /// window (ApplyWindowLayout): read as a switch (Intents.SwitchingSections).
        /// </summary>
        public static bool KeepingChoices { get; private set; }

        public static void HideAll()
        {
            CloseAllPanels();
            StatusOverlay?.SetActive(false);
        }

        /// <summary>
        /// Close all interactive panels (the overlay stays).
        /// </summary>
        public static void CloseAllPanels()
        {
            Screens?.CloseAll();
        }

        /// <summary>Is any screen up (the overlay is not one).</summary>
        private static bool AnyPanelVisible() => Screens != null && Screens.AnyVisible;

        private static float _overlayRefreshTimer = 0f;
        private const float OVERLAY_REFRESH_INTERVAL = 0.5f; // Refresh every 0.5 seconds

        private static void UpdateUI()
        {
            // Don't do anything until fully initialized
            if (!_initialized) return;

            // Called every frame when UI is active
            // Can be used for hotkey detection, etc.
            CheckHotkey();

            // Manage EventSystem and Cursor for InputField support
            // Enable when panels open, release when all panels close
            // Uses UniverseLib's Force_Unlock_Mouse to properly handle cursor locking
            // Input ownership is NOT handled here any more — see TickInputOwnership, driven by
            // the main tick loop. UniversalUI.Update returns early on !AnyUIShowing, so this
            // method stops being called the moment the last panel closes: the code that hands the
            // game its input back lived in the one place that goes quiet exactly when it is
            // needed. Reported as a game whose menus never recovered, not even on reopening.
            // The window's font follows what it depends on — the interface font, whichever place
            // changed it (TranslatorCore.WindowFont) — read from the state, as nothing has to remember
            // to say it. And a game font it was drawing with, unloaded with its scene, is no font at
            // all: the window takes its own again (a destroyed object reads as null — no lookup).
            if (_appliedWindowFont != null && ((TranslatorCore.WindowFont ?? "") != _appliedWindowFont || UniversalUI.DefaultFont == null))
                ApplyInterfaceFont();

            // ⚠ Before the overlay, and not inside it: UpdateStatusOverlay returns early when there
            // is no overlay, and a panel opening must move whether or not notifications exist.
            Components.Appearances.Tick();

            // Manage status overlay visibility
            UpdateStatusOverlay();

            // The one window's bar, beside whichever section is up.
            TickSectionBar();
        }

        private static void UpdateStatusOverlay()
        {
            if (StatusOverlay == null) return;

            // Tick the hotkey-feedback toast (auto-hides after its duration)
            StatusOverlay.TickToast();

            // User can disable the entire notification overlay
            if (!TranslatorCore.Config.sync.notifications_enabled)
            {
                if (StatusOverlay.Enabled)
                {
                    StatusOverlay.SetActive(false);
                }
                return;
            }

            // Determine what should be shown — the overlay's own answer, the one its boxes are
            // shown by (StatusOverlay.HasSomethingToSay): live work always, the rest with no
            // window of the mod open.
            bool panelsOpen = AnyPanelVisible();
            bool firstRunDone = TranslatorCore.Config.first_run_completed;

            bool shouldShow = firstRunDone && StatusOverlay.HasSomethingToSay(panelsOpen);

            // Each distinct state once (Debug logging): an overlay seen frozen on the bench, its
            // content never refreshed, could not be explained from the code alone (2026-10-10).
            if (TranslatorCore.DebugMode)
            {
                string state = $"show={shouldShow} panelsOpen={panelsOpen} enabled={StatusOverlay.Enabled} toast={StatusOverlay.IsToastActive}";
                if (DiagnosticOnce.First("overlay-state", state)) TranslatorCore.LogDebug($"[StatusOverlay] {state}");
            }

            if (shouldShow)
            {
                // Tell overlay which mode to use
                StatusOverlay.SetPanelsOpenMode(panelsOpen);

                // Show and refresh periodically
                if (!StatusOverlay.Enabled)
                {
                    StatusOverlay.SetActive(true);
                    // 🔴 Filled and sized on the frame it appears, never half a second later: until
                    // its first refresh the window has its document's height (overlay.json, 180) under
                    // a one-line box — the stretched blue seen at every game start (user, 2026-10-10).
                    _overlayRefreshTimer = OVERLAY_REFRESH_INTERVAL;
                }

                // Refresh status overlay content periodically
                _overlayRefreshTimer += UnityEngine.Time.unscaledDeltaTime;
                if (_overlayRefreshTimer >= OVERLAY_REFRESH_INTERVAL)
                {
                    _overlayRefreshTimer = 0f;
                    StatusOverlay.RefreshOverlay();
                }
            }
            else if (StatusOverlay.Enabled)
            {
                StatusOverlay.SetActive(false);
            }
        }

        /// <summary>
        /// Checks if the given hotkey string (e.g., "Ctrl+F10") was just pressed this frame.
        /// Returns false for null/empty strings (disabled hotkeys).
        /// </summary>
        private static bool IsHotkeyPressed(string hotkey)
        {
            // Spelling is settled in UnityGameTranslator.Common.Hotkeys, shared with the capture
            // widget that writes this string and with the manager that can write it too. It used
            // to be taken apart here with a case-sensitive Contains/Replace while the manager
            // stripped case-insensitively, so "ctrl+F10" passed as valid over there and never
            // fired here — and nothing says so, the panel simply never opens.
            if (!Hotkeys.TryParse(hotkey, out string baseKey, out bool requireCtrl, out bool requireAlt, out bool requireShift))
                return false;

            // KeyCode stays the authority on which keys exist: it is Unity's enum, wider than any
            // list we could keep, and second-guessing it would refuse keys that work today.
            if (!Enum.TryParse<KeyCode>(baseKey, true, out KeyCode keyCode))
                return false;

            if (!UniverseLib.Input.InputManager.GetKeyDown(keyCode))
                return false;

            bool ctrlHeld = UniverseLib.Input.InputManager.GetKey(KeyCode.LeftControl) ||
                           UniverseLib.Input.InputManager.GetKey(KeyCode.RightControl);
            bool altHeld = UniverseLib.Input.InputManager.GetKey(KeyCode.LeftAlt) ||
                          UniverseLib.Input.InputManager.GetKey(KeyCode.RightAlt);
            bool shiftHeld = UniverseLib.Input.InputManager.GetKey(KeyCode.LeftShift) ||
                            UniverseLib.Input.InputManager.GetKey(KeyCode.RightShift);

            return ctrlHeld == requireCtrl && altHeld == requireAlt && shiftHeld == requireShift;
        }

        private static void CheckHotkey()
        {
            // Skip hotkey check during wizard
            if (WizardPanel != null && WizardPanel.Enabled)
                return;

            var config = TranslatorCore.Config;

            // Main settings panel hotkey (always configured, default Hotkeys.Default)
            if (IsHotkeyPressed(config.settings_hotkey))
            {
                ToggleMain();
                return;
            }

            // Additional toggles (all empty by default, configured in OptionsPanel)
            if (IsHotkeyPressed(config.toggle_translations_hotkey))
            {
                ToggleTranslationsHotkey();
                return;
            }

            if (IsHotkeyPressed(config.toggle_ai_hotkey))
            {
                ToggleAIHotkey();
                return;
            }

            if (IsHotkeyPressed(config.toggle_images_hotkey))
            {
                ToggleImagesHotkey();
                return;
            }

            if (IsHotkeyPressed(config.toggle_fonts_hotkey))
            {
                ToggleFontsHotkey();
                return;
            }

            if (IsHotkeyPressed(config.toggle_overlay_hotkey))
            {
                ToggleOverlayHotkey();
                return;
            }

            if (IsHotkeyPressed(config.toggle_cursor_hotkey))
            {
                ToggleCursorHotkey();
                return;
            }

            if (IsHotkeyPressed(config.open_inspector_hotkey))
            {
                OpenInspectorHotkey();
                return;
            }

            if (IsHotkeyPressed(config.open_upload_hotkey))
            {
                OpenUploadHotkey();
                return;
            }

            if (IsHotkeyPressed(config.open_exclusion_mode_hotkey))
            {
                OpenExclusionModeHotkey();
                return;
            }

            if (IsHotkeyPressed(config.open_text_editor_hotkey))
            {
                OpenTextEditorHotkey();
                return;
            }

            if (IsHotkeyPressed(config.force_scan_hotkey))
            {
                ForceScanHotkey();
                return;
            }

        }

        /// <summary>
        /// Toggles the global enable_translations flag.
        /// When disabled, the scanner restores original text for all previously translated elements.
        /// Mirrors the full pipeline used by OptionsPanel.ApplySettings.
        /// </summary>
        private static void ToggleTranslationsHotkey()
        {
            var config = TranslatorCore.Config;
            config.enable_translations = !config.enable_translations;
            TranslatorCore.SaveConfig();
            TranslatorCore.ClearProcessingCaches();
            // reapplyAllScales: re-derive every tracked component's size from its gated scale, so
            // components the game doesn't re-trigger don't stay at the old scaled fontSize (issue #21).
            // ⚠ Spread over frames: a key pressed mid-play must not stop the game for half a
            // second — see TranslatorScanner.SpreadRefreshAllText.
            // translationsSwitched: off gives the game back its fonts and images too, on puts the
            // images back — see TranslatorScanner.SpreadRefreshAllText.
            TranslatorScanner.SpreadRefreshAllText(reapplyAllScales: true, translationsSwitched: true);
            OptionsPanel?.FollowSwitches();
            ShowHotkeyFeedback(config.enable_translations ? "Translations: ON" : "Translations: OFF", config.enable_translations);
        }

        /// <summary>
        /// Pauses and resumes live translation. Already-translated entries stay on screen — this
        /// stops new calls being made, it does not undo anything.
        ///
        /// ⚠ The backend is NOT touched, and that is the fix rather than a detail. This used to
        /// pause by writing translation_backend = "none" and remembering the real value in a
        /// static field: the config on disk no longer said which service had been chosen, so
        /// quitting while paused lost it, and anything reading the file from outside the game —
        /// the manager, for one — saw a setup that had never been configured.
        ///
        /// A pause you cannot resume from where you left off is not a pause.
        /// </summary>
        private static void ToggleAIHotkey()
        {
            var config = TranslatorCore.Config;

            // Nothing to pause, and nothing to resume onto: there is no backend to run. Said out
            // loud rather than silently flipping a flag that would change nothing — a hotkey that
            // appears to do nothing is read as a broken hotkey.
            if (config.translation_backend == "none")
            {
                ShowHotkeyFeedback("No translation backend selected", false);
                return;
            }

            SetLiveTranslation(!config.enable_ai);
        }

        /// <summary>
        /// Pause or resume live translation — the ONE act behind the hotkey and the corner's
        /// "Ignore" on an unreachable translation server (2026-09-23: "Ignore, and then nothing
        /// more until the AI engine is turned back on"). Turned back on the usual ways: this hotkey,
        /// the options.
        /// </summary>
        internal static void SetLiveTranslation(bool on)
        {
            var config = TranslatorCore.Config;
            config.enable_ai = on;

            if (on)
            {
                TranslatorCore.EnsureWorkerRunning();
                ShowHotkeyFeedback($"Translation: ON ({config.translation_backend})", true);
            }
            else
            {
                TranslatorCore.ClearQueue();
                // The line being asked too: paused means the model stops working now, not after it.
                TranslatorCore.AbandonRequestInFlight();
                ShowHotkeyFeedback("Translation: OFF", false);
            }

            TranslatorCore.SaveConfig();
            OptionsPanel?.FollowSwitches();
            StatusOverlay?.RefreshOverlay();
        }

        /// <summary>
        /// Toggles image replacement (persisted to config.json).
        /// Primarily a debug toggle for translators — end users should leave this on.
        /// </summary>
        private static void ToggleImagesHotkey()
        {
            var config = TranslatorCore.Config;
            config.enable_image_replacement = !config.enable_image_replacement;
            TranslatorCore.SaveConfig();

            if (config.enable_image_replacement)
            {
                // Re-apply replacements to the current scene.
                ImageReplacer.ApplyToScene();
            }
            else
            {
                // Restore original sprites for every component we tracked on apply.
                ImageReplacer.RestoreAllOriginalImages();
            }

            TranslationParamsPanel?.RefreshFromConfig();
            ShowHotkeyFeedback(config.enable_image_replacement ? "Image Replacement: ON" : "Image Replacement: OFF", config.enable_image_replacement);
        }

        /// <summary>
        /// Toggles font replacement (persisted to config.json).
        /// Primarily a debug toggle for translators — end users should leave this on.
        /// </summary>
        private static void ToggleFontsHotkey()
        {
            var config = TranslatorCore.Config;
            config.enable_font_replacement = !config.enable_font_replacement;
            TranslatorCore.SaveConfig();

            if (!config.enable_font_replacement)
            {
                FontManager.RestoreAllOriginalFonts();
            }

            TranslatorCore.ClearProcessingCaches();
            // reapplyAllScales: the design-scale gate makes GetFontScale correct on toggle, but only
            // re-triggered components get ApplyFontScale — force a re-derive on ALL so static /
            // game-managed text doesn't keep the old scaled size (issue #21: toggle grew/shrank text).
            // ⚠ Spread over frames, like the translations toggle beside it.
            TranslatorScanner.SpreadRefreshAllText(reapplyAllScales: true);
            TranslationParamsPanel?.RefreshFromConfig();
            ShowHotkeyFeedback(config.enable_font_replacement ? "Font Replacement: ON" : "Font Replacement: OFF", config.enable_font_replacement);
        }

        /// <summary>
        /// Toggles the visibility of the notification overlay (for clean screenshots).
        /// </summary>
        private static void ToggleOverlayHotkey()
        {
            if (StatusOverlay == null) return;
            bool newState = !StatusOverlay.Enabled;
            StatusOverlay.SetActive(newState);
            ShowHotkeyFeedback(newState ? "Notifications: ON" : "Notifications: OFF", newState);
        }

        /// <summary>
        /// The cursor taken from the game by its shortcut, with no window open — see
        /// <see cref="ToggleCursorHotkey"/>. Read by <see cref="TickInputOwnership"/> beside the
        /// panels: the interface holds the input while either is true.
        /// </summary>
        private static bool _cursorFreed;

        /// <summary>
        /// Takes the cursor from the game, or gives it back (decided 2026-10-09).
        ///
        /// 🔴 **It never hides anything.** Taking it is what an open window does — the state the
        /// game had is read from the engine at that moment (UniverseLib's CursorUnlocker) — and
        /// giving it back restores exactly that: a game with a cursor of its own keeps it, and
        /// pressing twice changes nothing on its screen. It exists for the games that show no
        /// cursor outside their pause menu, where the notifications' buttons could not be clicked
        /// (they leave the screen when a window opens, so opening one was no way round).
        ///
        /// ⚠ The same holding as a window, so the same Adaptation options: without the mouse axes
        /// captured, moving to a notification still turns the camera — as it would under a panel.
        /// </summary>
        /// <remarks>
        /// ⚠ **Refused while a window is open**, and said. The window already holds the cursor, so
        /// flipping the shortcut's state there would change nothing visible — and decide, unseen,
        /// whether the cursor stays free once the window closes. A cursor freed BEFORE a window
        /// opened stays free after it closes: that is the state somebody asked for.
        /// </remarks>
        private static void ToggleCursorHotkey()
        {
            if (AnyPanelVisible())
            {
                ShowHotkeyFeedback("Free cursor: a window is open", _cursorFreed);
                return;
            }
            _cursorFreed = !_cursorFreed;
            ShowHotkeyFeedback(_cursorFreed ? "Free cursor: ON" : "Free cursor: OFF", _cursorFreed);
        }

        /// <summary>
        /// Toggles the Inspector panel (opens if closed, closes if open).
        /// </summary>
        private static void OpenInspectorHotkey()
        {
            if (Screens == null) return;
            if (Screens.IsVisible(ScreenId.Inspector))
            {
                Screens.Hide(ScreenId.Inspector);
                ShowHotkeyFeedback("Inspector: CLOSED", false);
            }
            else
            {
                Screens.Show(ScreenId.Inspector);
                ShowHotkeyFeedback("Inspector: OPEN", true);
            }
        }

        /// <summary>
        /// Toggles the Upload panel (opens if closed, closes if open).
        /// </summary>
        private static void OpenUploadHotkey()
        {
            if (UploadPanel == null) return;
            if (Screens.IsVisible(ScreenId.Upload))
            {
                Screens.Hide(ScreenId.Upload);
                ShowHotkeyFeedback("Upload: CLOSED", false);
            }
            else
            {
                UploadPanel.OpenForUpload();
                ShowHotkeyFeedback("Upload: OPEN", true);
            }
        }

        /// <summary>
        /// Toggles the Inspector panel in Exclusion mode.
        /// If already open in another mode, switches to Exclusion.
        /// </summary>
        private static void OpenExclusionModeHotkey()
        {
            if (Screens == null) return;
            if (Screens.IsVisible(ScreenId.Inspector))
            {
                Screens.Hide(ScreenId.Inspector);
                ShowHotkeyFeedback("Exclusion mode: CLOSED", false);
            }
            else
            {
                OpenInspectorPanel(Panels.InspectorMode.Exclusion);
                ShowHotkeyFeedback("Exclusion mode: ON", true);
            }
        }

        /// <summary>
        /// Toggles the Inspector panel in TextEdit mode (click UI text to edit translation in place).
        /// </summary>
        private static void OpenTextEditorHotkey()
        {
            if (Screens == null) return;
            if (Screens.IsVisible(ScreenId.Inspector))
            {
                Screens.Hide(ScreenId.Inspector);
                ShowHotkeyFeedback("Text editor: CLOSED", false);
            }
            else
            {
                OpenInspectorPanel(Panels.InspectorMode.TextEdit);
                ShowHotkeyFeedback("Text editor: ON", true);
            }
        }

        /// <summary>
        /// Forces a full scene scan (useful after problematic scene changes).
        /// </summary>
        private static void ForceScanHotkey()
        {
            TranslatorCore.ClearProcessingCaches();
            TranslatorScanner.Scan();
            ShowHotkeyFeedback("Scene rescanned");
        }

        /// <summary>
        /// Shows a brief visual feedback for a hotkey action via the StatusOverlay toast.
        /// Also logs to the mod loader console for accessibility.
        /// </summary>
        private static void ShowHotkeyFeedback(string message, bool? enabled = null)
        {
            TranslatorCore.LogInfo($"[Hotkey] {message}");
            if (StatusOverlay == null) return;

            var tone = ToastTone.Info;
            if (enabled.HasValue)
                tone = enabled.Value ? ToastTone.On : ToastTone.Off;

            StatusOverlay.ShowToast(message, tone);
        }

        private static void LogHandler(string message, LogType type)
        {
            switch (type)
            {
                case LogType.Error:
                case LogType.Exception:
                    TranslatorCore.LogError($"[UniverseLib] {message}");
                    break;
                case LogType.Warning:
                    TranslatorCore.LogWarning($"[UniverseLib] {message}");
                    break;
                default:
                    TranslatorCore.LogInfo($"[UniverseLib] {message}");
                    break;
            }
        }
    }
}
