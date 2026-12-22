using System;
using System.Collections.Generic;
using System.Linq;
using UniverseLib.UI;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.UI.Components;

namespace UnityGameTranslator.Core.UI.Panels
{
    /// <summary>
    /// Translation parameters panel with Exclusions, Fonts, Images, and Variables tabs.
    /// Extracted from OptionsPanel to keep options focused on general settings.
    ///
    /// ⚠ Migrated to the UI vocabulary 2026-09-08 (see
    /// analyse/inventaire-couches/brief-migration-panneau.md): the panel now holds handles
    /// (Host, LabelHandle, ButtonHandle, FieldHandle, ToggleHandle, SliderHandle) and talks to
    /// the Stacks/Labels/Buttons/Fields/CheckBoxes/Sliders/ScrollList/Callout factories — it
    /// names nothing of Unity or UniverseLib. See the migration report for what moved and why.
    /// </summary>
    public partial class TranslationParametersPanel : TranslatorPanelBase
    {
        /// <summary>The screen as a document — common/spec/screens/tools.json — read once; the base's constructor reads the sizes below through it.</summary>
        private static readonly ScreenDocument Doc = ScreenDocument.FromEmbedded("tools");

        /// <summary>What the builder made of the document: every piece by name.</summary>
        private BuiltScreen _screen;

        public override string Name => Doc.Name;
        public override int MinWidth => Doc.MinWidth;
        public override int MinHeight => Doc.MinHeight;
        public override int PanelWidth => Doc.Width;
        public override int PanelHeight => Doc.Height;

        // Every tab here holds a scrollable list (exclusions, fonts, overrides, images, vars)
        // that should grow when the user enlarges the panel.
        protected override bool HasFlexibleContent => true;

        // Tab system
        private TabBar _tabBar;

        /// <inheritdoc/>
        protected override string ShownTab => _tabBar?.SelectedName == "Fonts" && _fontsSubTabBar != null
            ? "Fonts / " + _fontsSubTabBar.SelectedName
            : _tabBar?.SelectedName;
        private Components.HelpZone _helpZone;

        // Behavior section
        private ToggleHandle _typewritingDetectionToggle;
        private ToggleHandle _originalTextToggle;
        private ToggleHandle _concatDetectionToggle;

        // Exclusions section
        private ScrollList _exclusionsList;
        private FieldHandle _manualPatternInput;
        private LabelHandle _exclusionsStatus;

        // Find by value
        private FieldHandle _findByValueInput;
        private ScrollList _findResultsList;

        // Pending exclusion changes
        private HashSet<string> _pendingExclusionAdds = new HashSet<string>();
        private HashSet<string> _pendingExclusionRemoves = new HashSet<string>();
        private HashSet<string> _initialExclusions = new HashSet<string>();

        // Fonts section
        private ScrollList _fontsList;

        /// <summary>
        /// Each listed font's « Mirror alignment » box, for All / None above the list: on a
        /// game where the mirror goes wrong, unticking forty-seven boxes one by one was the
        /// complaint (2026-10-09). The bulk verbs go through the boxes, so what they change is
        /// pending like a click on each, and Apply (N) counts it.
        /// </summary>
        private readonly List<KeyValuePair<string, ToggleHandle>> _rtlToggles = new List<KeyValuePair<string, ToggleHandle>>();
        private LabelHandle _fontsStatus;
        private ToggleHandle _enableFontReplacementToggle;
        private string[] _systemFonts;
        private List<SearchableDropdown> _fallbackDropdowns = new List<SearchableDropdown>();
        // Same lifecycle rule as the fallback dropdowns: a SearchableDropdown owns a popup
        // outside the row, so destroying the row is not enough.
        private List<SearchableDropdown> _overrideRtlDropdowns = new List<SearchableDropdown>();
        private SearchableDropdown _fontAtlasSizeDropdown;
        private int _pendingAtlasSize;  // font sharpness selection, applied on Apply

        // Pending font changes (fontName -> (enabled, fallback, sizePercent, scaleAuto, mirrorRtl)).
        // sizePercent = the deliberate size slider (orthogonal to the auto design-scale baseline);
        // scaleAuto = whether the design-scale is folded in. The two combine multiplicatively.
        // keepLines = whether this font's texts stay on the game's lines (FontSettings.keep_lines).
        private Dictionary<string, (bool enabled, string fallback, float sizePercent, bool scaleAuto, bool mirrorRtl, bool keepLines)> _pendingFontSettings = new Dictionary<string, (bool, string, float, bool, bool, bool)>();
        private Dictionary<string, (bool enabled, string fallback, float sizePercent, bool scaleAuto, bool mirrorRtl, bool keepLines)> _initialFontSettings = new Dictionary<string, (bool, string, float, bool, bool, bool)>();

        // Whether the per-RULE alignment control is shown: when any font is (RtlControlsFor), noise
        // for everyone else (user-arbitrated). Recomputed at each list refresh.
        private bool _rtlControlsVisible;

        /// <summary>
        /// Whether a font's mirroring control is shown. Two facts, either enough (user, 2026-10-02):
        /// - the translation's language is written right to left (catalogue): every text of a
        ///   mirroring font is then mirrored, Latin and figures included (VSync), so the choice must
        ///   be offered on every font, even one that draws only those;
        /// - this font drew a translation written the other way than its source line, measured on
        ///   the texts (FontManager.DrawsCrossedDirection) — a game in Hebrew or Arabic translated
        ///   out of it, with a source left on "auto".
        /// Never the letters a file holds: a French→Thai translation of a game whose language menu
        /// lists "العربية" showed it.
        /// </summary>
        private static bool RtlControlsFor(string settingsFontName) =>
            TranslatorCore.TargetIsRightToLeft || FontManager.DrawsCrossedDirection(settingsFontName);

        /// <summary>
        /// True while a row is being filled from what is stored. Writing a value into a piece fires
        /// its act exactly as a person would, and the acts say what they did on the status line —
        /// which, at build, would announce every font as just changed.
        /// </summary>
        private bool _fillingRows;

        // Failures — the lines the AI gave up on this session, settled one by one
        private ScrollList _failuresList, _attemptList;
        private Host _failureEditor, _failExcludeRow, _failTermHost;
        private Components.TermZone _failTermZone;
        // Held texts (TextRouter.Heads): the elements that show the start of a longer line.
        private Host _heldSection;
        private ScrollList _heldList;
        private int _heldCount;
        // Findings the person removed, written on Apply — as "place \u0001 key".
        private readonly HashSet<string> _pendingHeadForgets = new HashSet<string>();
        private LabelHandle _failElementLabel, _attemptIndexLabel, _failErrorsLabel, _failInputCheck, _failStatus;
        private ButtonHandle _prevAttemptBtn, _nextAttemptBtn, _useAttemptBtn, _failSaveBtn, _failRetranslateBtn;
        private Collapsible _gameText;                 // the line as the game shows it, foldable for room
        private Collapsible _proposals;                // the AI's answers, folded once the field is being written
        private bool _foldedForEditing;                // folded once for this line; reopened by hand, it stays open
        private int _sharesForBlocks;                  // which blocks were open when the scroll areas were last registered
        private FieldHandle _failInput;
        /// <summary>
        /// The game's own line — a read-only field rather than a list of labels, so that a
        /// placeholder can be selected and copied out of it (2026-09-19). One field for the whole
        /// text, not one per piece: a selection has to run across the line, and TextChunks would
        /// have cut it at every boundary. It is a shared area like the input below, weighed by
        /// what it holds.
        /// </summary>
        private FieldHandle _sourceText;
        // The rows of the proposals area — one per piece of text a label can draw (TextChunks) —
        // written in place when their number holds, rebuilt when it does not.
        private readonly List<BuiltScreen> _attemptRows = new List<BuiltScreen>();
        private readonly List<KeyValuePair<string, BuiltScreen>> _failureRows = new List<KeyValuePair<string, BuiltScreen>>();
        private FailedLine _failure;                   // the one open in the editor, or null
        private PreparedText? _failurePrepared;        // the open line as the model was given it: what an answer is restored against
        private string _retranslateAsked;              // the key an AI answer is awaited for, or null — greys its button and routes the answer
        private int _attemptAt;                        // which proposal the pager shows

        /// <summary>The three scroll areas of the Failures tab — the lines, the game text, the proposal — sharing the body.</summary>
        private readonly ListShares _failShares = new ListShares();

        // Images section
        private ScrollList _imagesList;
        private LabelHandle _imagesStatus;
        private ToggleHandle _enableImageReplacementToggle;

        // Variables section
        private ScrollList _variablesList;
        private LabelHandle _variablesStatus;
        private FieldHandle _scanValueInput;
        private ScrollList _scanResultsList;
        private bool _isScanning;
        private ButtonHandle _scanBtn;
        private ProgressHandle _scanBar;

        // Apply button tracking
        private ButtonHandle _applyBtn;

        /// <summary>Shown only while Apply has something to apply — see UpdateApplyButtonText.</summary>
        private ButtonHandle _cancelBtn;

        // Tools tab — browser editor (live edit session)
        private ButtonHandle _browserEditorBtn;
        private LabelHandle _browserEditorStatus;
        // True while a start or stop round trip is in flight (see OnBrowserEditorClicked)
        private bool _browserEditorBusy;

        // Font highlight tracking
        private string _highlightedFontName = null;
        private ButtonHandle _highlightedButton = null;

        // Each font row's "?" button, by font — polled for the pointer (FollowFacts), and the font
        // whose "?" the pointer is over now, shown in the preview colour until it leaves.
        private readonly Dictionary<string, ButtonHandle> _identifyByFont = new Dictionary<string, ButtonHandle>();
        private string _hoveredFontName;

        public TranslationParametersPanel(UIBase owner) : base(owner)
        {
        }

        /// <summary>
        /// The screen is tools.json; this builds it and keeps hold of what the code writes, fills
        /// or reads. What the document carries, and why — a document has no comments:
        /// - five tabs in the fixed header, their contents in the scrolling body; the Fonts tab
        ///   holds nothing of its own — a second row of tabs (Global, Overrides) sits in a host in
        ///   the header, shown only while Fonts is open, and its contents go INTO the Fonts tab
        ///   (`contentsIn`), so the scrollbar covers the settings and not the switcher above them;
        /// - every list states a preferred height as well as a floor (the base's
        ///   ScrollingListHeightRule): the panel sizes itself to the content's preferred height
        ///   exactly, so a list asking for its minimum leaves it no slack — one pixel over and it
        ///   grows its own scrollbar next to the list's; the "find" lists start hidden and do not
        ///   take spare height;
        /// - the two editor buttons carry the Local scope: both write this machine's file and
        ///   publish nothing;
        /// - the sharpness choices are the code's (`options: code`), bounded by the GPU.
        /// The rows of every list are built by the code from what it lists.
        /// </summary>
        protected override void ConstructPanelContent()
        {
            Layout(out var body, out var footer, Doc.Width - 40);
            _helpZone = CreateHelpZone(footer, Doc.Help);
            // A collapsible opening or folding changes what the body holds: the Failures tab
            // divides its height between scroll areas again (ShareFailures).
            _screen = ScreenBuilder.Build(Doc, body, footer, ActOf, header: FixedHeader(), help: _helpZone,
                                          layoutChanged: ShareFailures);

            _tabBar = _screen.Tabs("Tabs");
            _fontsSubTabHost = _screen.Host("FontsSubTabHost");
            _fontsSubTabBar = _screen.Tabs("FontsSubTabs");

            // The sub-tab buttons belong to the chrome, shown only while the Fonts tab is open.
            _tabBar.OnTabChanged += (_, tabName) => _fontsSubTabHost.Visible = tabName == "Fonts";
            _fontsSubTabHost.Visible = _tabBar.SelectedName == "Fonts";

            // Tools
            _browserEditorBtn = _screen.Button("BrowserEditorBtn");
            _browserEditorStatus = _screen.Label("BrowserEditorStatus");
            _typewritingDetectionToggle = _screen.Toggle("TypewritingToggle");
            _concatDetectionToggle = _screen.Toggle("ConcatToggle");
            _originalTextToggle = _screen.Toggle("OriginalTextToggle");
            if (GameReads.Refusal != null)
            {
                _originalTextToggle.Enabled = false;
                _screen.Label("OriginalTextHint").Show(GameReads.Refusal);
                _helpZone.Describe(_originalTextToggle, GameReads.Refusal);
            }
            FetchPackPieces();   // the Asset Packs card, under Detection — TranslationParametersPanel.Packs.cs
            FetchExportPieces(); // the Export card below it — TranslationParametersPanel.Export.cs

            // Exclusions
            _manualPatternInput = _screen.Field("PatternInput");
            _findByValueInput = _screen.Field("FindValueInput");
            _findResultsList = _screen.List("FindResultsScroll");
            _exclusionsList = _screen.List("ExclusionsScroll");
            _exclusionsStatus = _screen.Label("ExclusionsStatus");

            // Failures
            _failuresList = _screen.List("FailuresScroll");
            _sourceText = _screen.Field("SourceText");
            _attemptList = _screen.List("AttemptScroll");
            // The editor and the zone for a term stand side by side in FailureSplit; the split is what is shown and hidden. The zone is
            // built (hidden) so that the screen holds the same piece as the Inspector's; a term is opened into it from a sentence's passage,
            // which this tab does not draw yet.
            _failureEditor = _screen.Host("FailureSplit");
            _failTermHost = _screen.Host("TermHost");
            _failTermZone = new Components.TermZone();
            _failTermZone.CreateUI(_failTermHost, () => _failTermZone.Hide(), null, _helpZone);
            _failExcludeRow = _screen.Host("FailExcludeRow");
            _failElementLabel = _screen.Label("FailElement");
            _attemptIndexLabel = _screen.Label("AttemptIndex");
            _failErrorsLabel = _screen.Label("FailErrors");
            _failInputCheck = _screen.Label("FailInputCheck");
            _failSaveBtn = _screen.Button("FailSaveBtn");
            _failRetranslateBtn = _screen.Button("FailRetranslateBtn");
            _proposals = _screen.Collapsible("Proposals");
            _gameText = _screen.Collapsible("GameText");
            _prevAttemptBtn = _screen.Button("PrevAttemptBtn");
            _nextAttemptBtn = _screen.Button("NextAttemptBtn");
            _useAttemptBtn = _screen.Button("UseAttemptBtn");
            _failInput = _screen.Field("FailInput");
            _failStatus = _screen.Label("FailStatus");
            _heldSection = _screen.Host("HeldSection");
            _heldList = _screen.List("HeldScroll");

            // 🔴 Everything below USES a handle fetched above — nothing may be moved over the
            // fetches. Twice a line was inserted a few lines too high: a null reference in this
            // constructor, every panel built after this one never built, and this window open
            // over the whole screen at launch.

            // FieldHandle.Changed, never a raw InputField event — see UIHelpers.
            _failInput.Changed += _ => OnFailInputChanged();
            // The bars between the areas: the rule divides, the person may move the seams; the
            // seams go back when the window closes (SetActive).
            _failShares.Attach(_screen.Splitter("ListSplit"), _failuresList, _sourceText.Area);
            _failShares.Attach(_screen.Splitter("TextSplit"), _sourceText.Area, _attemptList);
            _failShares.Attach(_screen.Splitter("FieldSplit"), _attemptList, _failInput.Area);
            // The tab's heights are posed when it is the one shown — a hidden hierarchy measures nothing.
            _tabBar.OnTabChanged += (_, name) => { if (name == "Failures") { ShareFailures(); ShareFailuresSoon(); } };
            // Noted from the worker thread, settled from this one: the event marshals.
            TranslatorCore.Failures.Changed += () => TranslatorUIManager.RunOnMainThread(OnFailuresChanged);
            // Panels are built once for the life of the process, so this needs no matching
            // removal — the same reasoning, and the same static event, as the inspector's.
            TranslatorCore.OnRetranslateFinished += OnRetranslateFinished;
            // Made or dropped by the router, which routes on the main thread.
            TranslatorCore.Router.HeadsChanged += RefreshHeldList;
            RefreshHeldList();
            RefreshFailuresList();

            // Fonts — global
            _enableFontReplacementToggle = _screen.Toggle("EnableFontReplacementToggle");
            _fontAtlasSizeDropdown = _screen.Dropdown("FontSharpness");
            _fontsStatus = _screen.Label("FontsStatus");
            _fontsList = _screen.List("FontsScroll");

            // Fonts — overrides
            _fontOverrideFindInput = _screen.Field("FindOverrideInput");
            _fontOverrideFindResultsList = _screen.List("OverrideFindResults");
            _fontOverrideManualInput = _screen.Field("ManualOverrideInput");
            _overridesCountLabel = _screen.Label("OverridesCount");
            _fontOverridesList = _screen.List("OverridesScroll");
            _fontOverrideStatus = _screen.Label("OverrideStatus");

            // Images
            _enableImageReplacementToggle = _screen.Toggle("EnableImageReplacementToggle");
            _imagesList = _screen.List("ImagesScroll");
            _imagesStatus = _screen.Label("ImagesStatus");

            // Variables
            _scanValueInput = _screen.Field("ScanValueInput");
            _scanBtn = _screen.Button("ScanBtn");
            _scanBar = _screen.Progress("ScanBar");
            _scanResultsList = _screen.List("ScanResultsScroll");
            _variablesList = _screen.List("VarsScroll");
            _variablesStatus = _screen.Label("VarsStatus");

            _applyBtn = _screen.Button("ApplyBtn");

            // Shown only while there is something to abandon — see UpdateApplyButtonText.
            _cancelBtn = _screen.Button("CancelBtn");

            // 🔴 Enter in a search box does what the button beside it does (2026-09-19).
            // Reported: typing a value and pressing Enter did nothing, the button had to be
            // clicked. ⚠ Wired to the SAME method, never to a copy of it — a second
            // implementation is how one of the two ends up without the other's guards, which is
            // what FieldHandle.Submitted warns about in so many words.
            //
            // 🔴 **And it sits AFTER the last fetch, which is the whole point.** Put one screen
            // higher it ran before _scanValueInput and _fontOverrideFindInput existed: a null
            // reference here aborts ConstructPanelContent, so every panel after this one is never
            // built and this window opens over the whole screen at launch. The warning three
            // hundred lines above says this happened twice before; this was the third
            // (2026-09-19), and it was introduced while MOVING the block to a tidier place.
            _scanValueInput.Submitted(_ => OnScanClicked());
            _findByValueInput.Submitted(_ => OnFindByValueClicked());
            _fontOverrideFindInput.Submitted(_ => OnFindForFontOverride());
            _packPathInput.Submitted(_ => OnAddPackPathClicked());

            // Font sharpness = max SDF atlas dimension. Higher = crisper when the translation
            // scales text up, at a VRAM cost. LAYOUT-NEUTRAL (text size unchanged). Options are
            // bounded dynamically by the GPU texture limit; pending until Apply, takes effect on
            // the next font rebuild (auto-detected — no manual .gen deletion).
            int maxTex = FontManager.GetMaxTextureSize();
            var sharpOptions = new List<string> { "Auto" };
            foreach (int s in new[] { 4096, 8192, 16384 })
                if (s <= maxTex) sharpOptions.Add(s.ToString());
            int curBudget = TranslatorCore.Config?.max_font_atlas_size ?? 0;
            string sharpInitial = (curBudget > 0 && sharpOptions.Contains(curBudget.ToString()))
                ? curBudget.ToString() : "Auto";
            _pendingAtlasSize = curBudget;
            _fontAtlasSizeDropdown.SetOptions(sharpOptions.ToArray());
            _fontAtlasSizeDropdown.SelectedValue = sharpInitial;

            // What the config says, written into the boxes.
            _typewritingDetectionToggle.IsOn = TranslatorCore.TypewritingDetection;
            _concatDetectionToggle.IsOn = TranslatorCore.ConcatDetection;
            _originalTextToggle.IsOn = TranslatorCore.ReturnOriginalText;
            _enableFontReplacementToggle.IsOn = TranslatorCore.Config.enable_font_replacement;
            _enableImageReplacementToggle.IsOn = TranslatorCore.Config.enable_image_replacement;

            RefreshBrowserEditorUI();
            RefreshPacksFolder();
            RefreshFontOverridesList();
            RefreshImageReplacementsList();
            RefreshVariablesList();

            // Clear font highlight when leaving the Fonts tab
            _tabBar.OnTabChanged += (index, name) =>
            {
                if (name != "Fonts")
                {
                    TranslatorScanner.ClearHighlight();
                    ResetHighlightButton();
                }
            };

            RegisterPendingFields();
        }

        /// <summary>What each verb the document asks for does. A verb with no answer here fails at construction, not at the click.</summary>
        private Action ActOf(string act)
        {
            switch (act)
            {
                case "textEditor": return OnStartTextEditorClicked;
                case "browserEditor": return OnBrowserEditorClicked;
                case "typewritingChanged":
                case "concatChanged":
                case "originalTextChanged": return UpdateApplyButtonText;
                case "addPackPath": return OnAddPackPathClicked;
                case "clearPacks": return ForgetPacks;
                case "openPacksFolder": return OnOpenPacksFolderClicked;
                case "refreshPacks": return RefreshPacksFolder;
                case "exportSystemFontsChanged": return OnExportSystemFontsChanged;
                case "exportPack": return OnExportClicked;
                case "showExport": return OnShowExportClicked;
                case "startInspector": return OnStartInspectorClicked;
                case "addPattern": return OnAddManualPatternClicked;
                case "findByValue": return OnFindByValueClicked;
                case "failSave": return OnFailSaveClicked;
                case "failRetranslate": return OnFailRetranslateClicked;
                case "failSkip": return OnFailSkipClicked;
                case "failExcludeElement": return OnFailExcludeElementClicked;
                case "failExcludePattern": return OnFailExcludePatternClicked;
                case "prevAttempt": return OnPrevAttemptClicked;
                case "nextAttempt": return OnNextAttemptClicked;
                case "useAttempt": return OnUseAttemptClicked;
                case "fontReplacementChanged": return OnEnableFontReplacementChanged;
                case "sharpnessChanged": return OnFontSharpnessChanged;
                // Explicit user request: this is the one place the ranking is allowed to re-rank —
                // and the fonts folder is read again, so a file dropped in it while the game runs is offered.
                case "openFontsFolder": return OnOpenFontsFolderClicked;
                case "refreshFonts": return () => { CustomFontLoader.Rescan(); InvalidateFontOrder(); RefreshFontsList(); };
                case "openFontazol": return () => TranslatorCore.OpenUrlSafe(UnityGameTranslator.Common.Studio.Fontazol);
                case "rtlAll": return () => SetEveryRtlMirror(true);
                case "rtlNone": return () => SetEveryRtlMirror(false);
                case "overrideInspector": return OnStartFontOverrideInspector;
                case "findOverride": return OnFindForFontOverride;
                case "addOverride": return OnAddManualFontOverride;
                case "imageReplacementChanged": return OnEnableImageReplacementChanged;
                case "imageInspector": return OnStartImageInspectorClicked;
                case "loadAll": return OnLoadAllReplacementsClicked;
                case "scan": return OnScanClicked;
                case "cancel": return () => Intents.LeaveWindow(this, DiscardAndClose, ownDiscarded: true);
                case "apply": return OnApplyClicked;
                default: return null;
            }
        }

        /// <summary>
        /// Drops every pending answer — fonts, exclusions, override rules, sharpness — and closes.
        ///
        /// Same rule as the Options screen: Cancel undoes when it is pressed, through the routine
        /// an opening already runs, rather than leaving the undoing to the next opening.
        /// </summary>
        private void DiscardAndClose()
        {
            LoadCurrentState();
            SetActive(false);
        }

        /// <summary>
        /// The cross in the title bar: Cancel, once asked — choices waiting are not dropped by a
        /// cross without a word (Intents.LeaveWindow, 2026-10-15).
        /// </summary>
        protected override void OnClosePanelClicked() => Intents.LeaveWindow(this, DiscardAndClose, ownDiscarded: false);

        /// <summary>Pending only — applied (and fonts rebuilt) on Apply, like every other setting.</summary>
        private void OnFontSharpnessChanged()
        {
            string val = _fontAtlasSizeDropdown.SelectedValue;
            _pendingAtlasSize = (val == "Auto" || !int.TryParse(val, out int b)) ? 0 : b;
            UpdateApplyButtonText();
        }

        /// <summary>
        /// The fields built once with the panel, registered once (see PendingMarks and the
        /// panel base). The lists — fonts, exclusions, rules — register their rows each time
        /// they are rebuilt, under a group of their own.
        /// </summary>
        private void RegisterPendingFields()
        {
            Pending.Track(_typewritingDetectionToggle, () => _typewritingDetectionToggle.IsOn != TranslatorCore.TypewritingDetection);
            Pending.Track(_concatDetectionToggle, () => _concatDetectionToggle.IsOn != TranslatorCore.ConcatDetection);
            Pending.Track(_originalTextToggle, () => _originalTextToggle.IsOn != TranslatorCore.ReturnOriginalText);
            Pending.Track(_enableFontReplacementToggle, () => _enableFontReplacementToggle.IsOn != TranslatorCore.Config.enable_font_replacement);
            Pending.Track(_enableImageReplacementToggle, () => _enableImageReplacementToggle.IsOn != TranslatorCore.Config.enable_image_replacement);
            Pending.Track(_fontAtlasSizeDropdown?.Handle, () => _pendingAtlasSize != TranslatorCore.Config.max_font_atlas_size);
        }

        #region Tools Tab (formerly Behavior)

        private void OnStartTextEditorClicked() => PickInGame(InspectorMode.TextEdit);

        /// <summary>
        /// The inspector, to pick something in the game. One window: the router puts this section
        /// away and back, its choices kept (ScreenRouter, the Inspector rule). Separate windows:
        /// this window goes, as it always did.
        /// </summary>
        private void PickInGame(InspectorMode mode)
        {
            if (!Intents.OneWindow) SetActive(false);
            Intents.OpenInspector(mode);
        }

        private void OnBrowserEditorClicked()
        {
            // Repeat clicks are the normal reaction here, not user error: the init
            // uploads the whole translation file (megabytes on a large game) and the
            // browser usually opens BEHIND a fullscreen window, so nothing seems to
            // happen for several seconds. Every extra click used to create one more
            // server-side session, one more tab, and burn one of the six init calls
            // allowed per minute — the last ones failing with a raw 429.
            if (_browserEditorBusy) return;

            if (TranslatorUIManager.IsEditSessionActive)
            {
                // Ends server-side too (deletes the session file) and
                // calls back OnEditSessionEnded to refresh this UI
                SetBrowserEditorBusy(true, "Stopping...");
                TranslatorUIManager.EndEditSessionFromMod("Session stopped.");
                return;
            }

            BeginBrowserEditorSession();
        }

        /// <summary>
        /// Called by TranslatorUIManager when the session ends outside a
        /// direct click (browser closed past grace, ended from the page,
        /// expired server-side, or the Stop button round trip).
        /// </summary>
        public void OnEditSessionEnded(string reason)
        {
            SetBrowserEditorStatus(reason, Tone.Muted);
            // Also the end of the "Stopping..." round trip when the user clicked Stop
            SetBrowserEditorBusy(false);
        }

        /// <summary>
        /// Called by TranslatorUIManager when a session left open by a previous
        /// run is picked back up at startup. The button must say "Stop", not
        /// "Edit in browser": the session is live and the page is likely still
        /// open — offering to start a second one would strand the first.
        /// </summary>
        public void OnEditSessionResumed()
        {
            SetBrowserEditorStatus(
                "Session resumed — your browser tab is connected again.",
                Tone.Success);
            SetBrowserEditorBusy(false);
        }

        /// <summary>
        /// Clicked "Edit in browser": make sure nobody else is already editing this translation,
        /// then open the session.
        ///
        /// ⚠ The question comes BEFORE anything is uploaded. Asking after would mean the file has
        /// already travelled and a second session already exists on the site — which is the state
        /// this exists to prevent.
        /// </summary>
        private async void BeginBrowserEditorSession()
        {
            SetBrowserEditorBusy(true, "Checking...");

            var blocking = await TranslatorUIManager.FindBlockingEditSession();

            TranslatorUIManager.RunOnMainThread(() =>
            {
                if (blocking == null)
                {
                    StartBrowserEditorSession();
                    return;
                }

                if (!Intents.CanConfirm())
                {
                    // No way to ask is not a licence to decide: the safe answer is to do nothing
                    // and say why, rather than erase a session somebody may be typing in.
                    SetBrowserEditorStatus(blocking.Question, Tone.Warning);
                    SetBrowserEditorBusy(false);
                    return;
                }

                Intents.Confirm(
                    "Already being edited",
                    blocking.Question,
                    blocking.ModKey != null ? "End it and open mine" : "Open mine anyway",
                    () => TakeOverAndStart(blocking.ModKey),
                    () => SetBrowserEditorBusy(false),
                    isDanger: true);
            });
        }

        private async void TakeOverAndStart(string modKey)
        {
            // Null when the other session belongs to another account of this computer: we cannot
            // end it, and the player has chosen to open theirs regardless.
            if (modKey != null)
                await TranslatorUIManager.TakeOverEditSession(modKey);

            TranslatorUIManager.RunOnMainThread(StartBrowserEditorSession);
        }

        private async void StartBrowserEditorSession()
        {
            // Says what is actually slow (the upload) and where the tab will show
            // up, so the wait is understood instead of read as a dead button
            SetBrowserEditorBusy(true, "Opening...");
            SetBrowserEditorStatus(
                "Sending your translation file... your browser opens when it is ready (the tab may appear behind the game).",
                Tone.Secondary);

            try
            {
                // Close whatever a previous run left behind first. Starting a second
                // session while the first is still alive server-side would strand it
                // until it expires — and those slots are shared by every user.
                await TranslatorUIManager.DiscardPersistedEditSession();

                // Flush in-memory changes so the browser edits the current state
                TranslatorCore.SaveCache();

                var result = await ApiClient.InitEditSession();

                // Capture values before RunOnMainThread (IL2CPP safety)
                var success = result.Success;
                var error = result.Error;
                var modKey = result.ModKey;
                var url = result.Url;

                TranslatorUIManager.RunOnMainThread(() =>
                {
                    if (!success || string.IsNullOrEmpty(modKey) || string.IsNullOrEmpty(url))
                    {
                        SetBrowserEditorStatus($"Failed to start: {error ?? "unknown error"}", Tone.Error);
                        SetBrowserEditorBusy(false);
                        return;
                    }

                    string fullUrl = ApiClient.GetMergePreviewFullUrl(url);
                    TranslatorCore.OpenUrlSafe(fullUrl);

                    TranslatorUIManager.StartEditSessionListener(modKey);
                    SetBrowserEditorStatus("Session active — edit in your browser, each save is applied in-game.", Tone.Success);
                    SetBrowserEditorBusy(false);
                });
            }
            catch (Exception e)
            {
                // Never leave the button stuck: an exception here (network, disk)
                // would otherwise lock the only way to open the editor
                var errorMsg = e.Message;
                TranslatorUIManager.RunOnMainThread(() =>
                {
                    SetBrowserEditorStatus($"Failed to start: {errorMsg}", Tone.Error);
                    SetBrowserEditorBusy(false);
                });
            }
        }

        private void SetBrowserEditorStatus(string message, Tone tone)
        {
            if (_browserEditorStatus == null) return;
            _browserEditorStatus.Show(message);
            _browserEditorStatus.Tone = tone;
        }

        /// <summary>
        /// Locks the button for the whole duration of a start or stop round trip.
        /// Releasing it always goes through here, so the button can never stay
        /// dead after a failure.
        /// </summary>
        /// <param name="busyLabel">Label shown while locked; ignored when releasing.</param>
        private void SetBrowserEditorBusy(bool busy, string busyLabel = null)
        {
            _browserEditorBusy = busy;

            if (busy)
            {
                if (busyLabel != null) _browserEditorBtn?.Busy(busyLabel);
                else if (_browserEditorBtn != null) _browserEditorBtn.Enabled = false;
                return;
            }

            if (_browserEditorBtn != null) _browserEditorBtn.Enabled = true;
            RefreshBrowserEditorUI();
        }

        private void RefreshBrowserEditorUI()
        {
            if (_browserEditorBtn != null)
            {
                _browserEditorBtn.Label = TranslatorUIManager.IsEditSessionActive
                    ? "Stop browser session"
                    : "Edit in browser";
            }
        }

        #endregion

        #region Exclusions Tab

        /// <summary>
        /// Open panel and switch directly to the Exclusions tab.
        /// Called when returning from InspectorPanel.
        /// </summary>
        public void OpenOnExclusionsTab()
        {
            SetActive(true);
            _tabBar?.SelectTab("Exclusions");
        }

        public void OpenOnFailuresTab()
        {
            SetActive(true);
            _tabBar?.SelectTab("Failures");
            RefreshFailuresList();
        }

        // ── Failures ──────────────────────────────────────────────────────

        private void OnFailuresChanged()
        {
            RefreshFailuresList();
            if (_failure != null && !TranslatorCore.Failures.Holds(_failure.Key))
            {
                // Settled elsewhere — translated after all, or written from the inspector.
                CloseFailureEditor();
                _failStatus.Say("Line settled");
                _failStatus.Tone = Tone.Success;
            }
        }

        private void RefreshFailuresList()
        {
            if (_failuresList == null) return;
            _failuresList.Clear();
            _failureRows.Clear();
            foreach (var line in TranslatorCore.Failures.All)
            {
                var captured = line;
                var row = _screen.Instantiate("FailureRow", _failuresList.Rows,
                    act => act == "pick" ? (Action)(() => OpenFailure(captured)) : null);
                row.Say("source", OneLine(captured.Source ?? captured.Key, 80));
                row.Say("attempts", Tr($"{captured.Attempts.Count} attempts"));
                _failureRows.Add(new KeyValuePair<string, BuiltScreen>(captured.Key, row));
            }
            _failuresList.Filled();
            HighlightOpenFailure();

            RegisterFailureShares();
            ShareFailures();
            ShareFailuresSoon();
        }

        /// <summary>
        /// The texts held where the game shows the start of a longer line (TextRouter.Heads), each
        /// with the element it is held on. Shown only when there is one: a section with nothing to
        /// act on is not drawn. A removal waits for Apply, like an exclusion's.
        /// </summary>
        private void RefreshHeldList()
        {
            if (_heldList == null) return;
            _heldList.Clear();
            Pending.ClearGroup("heads");
            var heads = TranslatorCore.Router.HeadsSnapshot();
            _heldCount = heads.Count;
            _heldSection.Visible = heads.Count > 0;

            foreach (var head in heads)
            {
                string place = head.Key, key = head.Value;
                string id = place + "\u0001" + key;
                bool removed = _pendingHeadForgets.Contains(id);
                var row = _screen.Instantiate("HeldRow", _heldList.Rows, act =>
                {
                    switch (act)
                    {
                        case "undo": return () => { _pendingHeadForgets.Remove(id); RefreshHeldList(); UpdateApplyButtonText(); };
                        case "delete": return () => { _pendingHeadForgets.Add(id); RefreshHeldList(); UpdateApplyButtonText(); };
                        default: return null;
                    }
                });
                row.Say("text", OneLine(key, 80));
                row.Say("element", TranslatorCore.DescribeComponentPlace(place));
                row.Label("Text").Tone = removed ? Tone.Muted : Tone.Plain;
                Pending.TrackState(row.Root, () => removed ? PendingState.Removed : PendingState.None, "heads");
                row.Label("RemovedLabel").Visible = removed;
                row.Button("UndoBtn").Visible = removed;
                row.Button("DeleteBtn").Visible = !removed;
            }
            _heldList.Filled();

            RegisterFailureShares();
            ShareFailures();
            ShareFailuresSoon();
        }

        /// <summary>
        /// The scroll areas of this tab, registered afresh: the list of lines always, the game
        /// text and the proposal while a line is open. A rebuilt list is not the same list.
        /// </summary>
        private void RegisterFailureShares()
        {
            _failShares.Forget();
            _sharesForBlocks = OpenBlocks();
            // Nothing open: the list is the tab, and takes the body like any list alone — a
            // hundred lines scroll in it. A line open: the field is what the room is for, and
            // every area stops at its content so the rest of the body is the field's.
            _failShares.CapAtContent = _failure != null;
            int lines = TranslatorCore.Failures.Count;
            _failShares.Add(_failuresList, () => Math.Max(1, lines), UIStyles.RowHeightNormal + 4, 8);
            int held = _heldCount;
            if (held > 0)
                _failShares.Add(_heldList, () => held, UIStyles.RowHeightNormal + 4, 8);
            if (_failure == null) return;
            // A folded block holds nothing to divide: its list is left out until it opens again.
            if (_gameText.Expanded)
                _failShares.Add(_sourceText.Area, () => LinesIn(_sourceText.Area), UIStyles.RowHeightSmall, 8);
            if (_proposals.Expanded)
                _failShares.Add(_attemptList, () => LinesIn(_attemptList), UIStyles.RowHeightSmall, 8);
            // 🔴 The field is an area like the others, weighed by what it holds: the person
            // writing in it is the one the room is for, and a fixed strip under three lists left
            // them the lists' leftovers. Its floor is the height it was made with.
            _failShares.Add(_failInput.Area, () => LinesIn(_failInput.Area), UIStyles.RowHeightSmall, 8, least: FieldFloor);
        }

        /// <summary>The field's height as the document states it — what it never shrinks under.</summary>
        private static int FieldFloor => Doc.Nodes["FailInput"].Int("minHeight") ?? UIStyles.MultiLineMedium;

        /// <summary>A text area's rows are its lines at the current width: the floor of two rows is two lines of text.</summary>
        private static int LinesIn(ISharedArea list)
            => Math.Max(1, (int)Math.Ceiling(list.ContentHeight / UIStyles.RowHeightSmall));

        /// <summary>
        /// Poses the heights of the tab's scroll areas from the measured body, when this tab is
        /// the one shown — asked on every resize (BodySized), after every redraw, and when the
        /// pager turns a page, since the proposal's height is part of what is divided.
        /// </summary>
        private void ShareFailures()
        {
            if (UIRoot == null || !UIRoot.activeInHierarchy) return;
            if (_tabBar == null || _tabBar.SelectedName != "Failures") return;
            // The person opened or folded the proposals since the areas were registered: the
            // set that shares the body is not the same set.
            if (_failure != null && OpenBlocks() != _sharesForBlocks)
                RegisterFailureShares();
            _failShares.Share(BodyHeight, BodyContentHeight, 0f);
        }

        protected override void BodySized() => ShareFailures();

        /// <summary>
        /// The same division, on the next tick — after the layout has run over what was just
        /// built or unfolded. A measure taken in the same frame as a rebuild sees rows at a width
        /// that is not yet theirs, and a list capped at that content is a list too short for its
        /// own rows ("toute ratatinée").
        /// </summary>
        private void ShareFailuresSoon() => TranslatorUIManager.RunOnMainThread(ShareFailures);

        /// <summary>Which of the two foldable blocks are open — the set of areas that share the body.</summary>
        private int OpenBlocks()
            => (_gameText != null && _gameText.Expanded ? 1 : 0) + (_proposals != null && _proposals.Expanded ? 2 : 0);

        /// <summary>Game text on one line, for a list row: line breaks would make the row as tall as the text.</summary>
        private static string OneLine(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string flat = text.Replace("\r", " ").Replace("\n", " ");
            return flat.Length > max ? flat.Substring(0, max) + "…" : flat;
        }

        /// <summary>The open line's row stands out in the list — the same mark as a chosen community row.</summary>
        private void HighlightOpenFailure()
        {
            foreach (var pair in _failureRows)
                Stacks.Highlight(pair.Value.Root, _failure != null && pair.Key == _failure.Key);
        }

        /// <summary>
        /// A proposal as the model gave it is in wire form — [!nl] for a line break, [!t*N] for a
        /// tag — and read that way it is a wall. Restored the way a valid answer would have been
        /// (Backends.Restore), it reads as text: the breaks are breaks, the tags are tags, and
        /// what the model dropped is simply missing. The same text goes into the field on Use, so
        /// what is saved is compared to the game text in the same form.
        /// </summary>
        private string Readable(string proposal)
        {
            if (string.IsNullOrEmpty(proposal) || _failurePrepared == null) return proposal ?? "";
            // Cleaned first, as the model loop cleans an answer before judging it. A proposal
            // recorded since 2026-09-23 is already clean and this changes nothing; one kept from an
            // earlier session was recorded as the model said it.
            return Backends.Restore(_failurePrepared.Value, Answers.Clean(proposal, _failurePrepared.Value.ToSend)) ?? proposal;
        }

        private void OpenFailure(FailedLine line)
        {
            _failure = line;
            _aiProposal = null;
            _failurePrepared = Backends.Prepare(line.Key);
            HighlightOpenFailure();

            // The game text, in a scroll area of its own: raw, tags and placeholders as the model
            // has to keep them — rendered as rich text, a tag the model broke would swallow the rest.
            _sourceText.Text = line.Source ?? line.Key;
            // Another line is another subject: its text starts at the top. The lines around it
            // stay where they are (ListShares keeps a list somebody is reading).
            _sourceText.Area?.ToTop();

            // The exclusion buttons need an element; the worker only knows one once the text has
            // been shown in this session, which a line failed at launch may not have been yet.
            bool known = line.Elements.Count > 0;
            _failElementLabel.Show(known
                ? string.Join("\n", line.Elements)
                : Tr("Element not seen yet: it is known once the text shows in-game"));
            _failExcludeRow.Visible = known;

            _attemptAt = 0;

            // The proposals open for a new line; they fold once the field is written or a
            // proposal used, and stay as the person leaves them after that.
            _foldedForEditing = false;
            _gameText.Expanded = true;
            _proposals.Expanded = true;

            _failInput.Text = "";
            _failStatus.Say("");
            _failureEditor.Visible = true;
            CheckFailInput();
            // This line may be the one an answer is still on its way for — the button says so.
            RefreshRetranslateButton();

            ShowAttempt();
            RegisterFailureShares();
            ShareFailures();
            ShareFailuresSoon();
        }

        /// <summary>
        /// The proposal the pager is on, written into the same row: turning a page changes the
        /// words and the heights, and nothing flashes. The arrows grey at either end.
        /// </summary>
        private void ShowAttempt()
        {
            if (_failure == null) return;
            int count = _failure.Attempts.Count;
            if (count == 0)
            {
                FillText(_attemptList, _attemptRows, "");
                _failErrorsLabel.Show(Tr("No proposal kept"));
                _attemptIndexLabel.Show("0/0");
                _prevAttemptBtn.Enabled = _nextAttemptBtn.Enabled = _useAttemptBtn.Enabled = false;
            }
            else
            {
                _attemptAt = Math.Max(0, Math.Min(_attemptAt, count - 1));
                var attempt = _failure.Attempts[_attemptAt];
                FillText(_attemptList, _attemptRows, Readable(attempt.Value));
                // Brief, like the line under the field: a proposal's faults can run to sixty.
                _failErrorsLabel.Show(EditChecks.Brief(string.Join("; ", FailureWords.Lines(_failure.Source ?? _failure.Key, attempt))));
                _attemptIndexLabel.Show($"{_attemptAt + 1}/{count}");
                _prevAttemptBtn.Enabled = _attemptAt > 0;
                _nextAttemptBtn.Enabled = _attemptAt < count - 1;
                // A server error leaves an attempt with its reason and no text: nothing to use.
                _useAttemptBtn.Enabled = !string.IsNullOrEmpty(attempt.Value);
            }
            _attemptList.ToTop();
            ShareFailures();
            ShareFailuresSoon();
        }

        private void OnPrevAttemptClicked()
        {
            if (_attemptAt <= 0) return;
            _attemptAt--;
            ShowAttempt();
        }

        private void OnNextAttemptClicked()
        {
            if (_failure == null || _attemptAt >= _failure.Attempts.Count - 1) return;
            _attemptAt++;
            ShowAttempt();
        }

        private void OnUseAttemptClicked()
        {
            if (_failure == null || _attemptAt >= _failure.Attempts.Count) return;
            _failInput.Text = Readable(_failure.Attempts[_attemptAt].Value);
            FoldProposals();
        }

        /// <summary>
        /// Typed into, or filled by Use: the field is checked as it stands, and the proposals
        /// fold the first time the field holds something — the room is the field's then. Opened
        /// again by hand to use another proposal, they are not folded a second time.
        /// </summary>
        private void OnFailInputChanged()
        {
            CheckFailInput();
            if (!_foldedForEditing && !string.IsNullOrEmpty(_failInput.Text)) FoldProposals();
            // What the field holds changed: its share of the body follows.
            ShareFailures();
            ShareFailuresSoon();
        }

        private void FoldProposals()
        {
            _foldedForEditing = true;
            if (_proposals == null || !_proposals.Expanded) return;
            _proposals.Expanded = false;   // no callback on a set: the share is asked for here
            ShareFailures();
            ShareFailuresSoon();
        }

        /// <summary>
        /// Said while it is typed, not after the click — the same check and the same words as
        /// the in-game text editor (EditChecks): Save greys, the line under the field says which
        /// placeholder is missing or doubled.
        /// </summary>
        private void CheckFailInput()
        {
            if (_failure == null || _failInput == null) return;
            string field = _failInput.Text ?? "";
            bool has = !string.IsNullOrEmpty(field);
            string problem = EditChecks.Problem(_failure.Key, field);
            if (_failSaveBtn != null) _failSaveBtn.Enabled = has && problem == null;
            EditChecks.Show(_failInputCheck, problem);
        }

        /// <summary>
        /// A text into a scroll area, as many rows as a label can draw (TextChunks.Split). The
        /// rows are written in place while their number holds — turning a page changes the words
        /// and nothing else — and rebuilt only when a text needs more or fewer of them.
        /// </summary>
        private void FillText(ScrollList list, List<BuiltScreen> rows, string text)
        {
            var pieces = TextChunks.Split(text);
            if (rows.Count != pieces.Count)
            {
                list.Clear();
                rows.Clear();
                for (int i = 0; i < pieces.Count; i++)
                    rows.Add(_screen.Instantiate("TextRow", list.Rows, _ => null));
                list.Filled();
            }
            for (int i = 0; i < pieces.Count; i++)
                rows[i].Say("text", pieces[i]);
        }

        /// <summary>What the AI last proposed for the line open in the editor, or null: saved as it came it is the machine's (A).</summary>
        private string _aiProposal;

        private void CloseFailureEditor()
        {
            _aiProposal = null;
            _failure = null;
            _failurePrepared = null;
            _attemptRows.Clear();
            _failureEditor.Visible = false;
            HighlightOpenFailure();
            RegisterFailureShares();
            ShareFailures();
            ShareFailuresSoon();
        }

        private void OnFailSaveClicked()
        {
            if (_failure == null) return;
            string value = _failInput.Text;
            if (string.IsNullOrEmpty(value))
            {
                _failStatus.Say("Enter a translation first");
                _failStatus.Tone = Tone.Warning;
                return;
            }
            // A belt: the button is grey while the line under the field says what is wrong
            // (CheckFailInput), and a greyed button is a hint, not a guarantee.
            string broken = EditChecks.Problem(_failure.Key, value);
            if (broken != null)
            {
                _failStatus.Say(broken);
                _failStatus.Tone = Tone.Error;
                return;
            }

            // The write door settles the line (Failures.Remove inside it).
            // A refusal stays on the screen it was asked on, said in the line under the field: the failure is not settled.
            // The tag is the socle's one rule: the AI's proposal kept as it came is V, what a person wrote H (LineEditing.TagOfWords)
            string tag = LineEditing.TagOfWords(TranslatorCore.GetTranslationTag(_failure.Key), value, _aiProposal);
            string notSaved = TranslatorCore.SetTranslationFromEditor(_failure.Key, value, tag);
            if (notSaved != null)
            {
                _failStatus.Say(notSaved);
                _failStatus.Tone = Tone.Warning;
                return;
            }
            CloseFailureEditor();
            _failStatus.Say(tag == "A" ? "Saved as the AI's translation" : "Saved as a human translation");
            _failStatus.Tone = Tone.Success;
        }

        /// <summary>
        /// Ask the AI again — and it PROPOSES. The answer lands in the field and waits for Save,
        /// which is the same door and the same contract as the inspector's Retranslate.
        ///
        /// 🔴 **It used to pass the default, which WRITES** (2026-09-19): the answer went straight
        /// into the game and the line left the ledger, so nobody ever read what had been kept in
        /// their name. Everything else about the two screens already agreed — one argument did
        /// not, and `storeResult` defaults to the dangerous half.
        /// </summary>
        private void OnFailRetranslateClicked()
        {
            if (_failure == null) return;
            string key = _failure.Key;
            // Asking twice would race two answers for one field. The button is already greyed
            // while one is on the way; this is the belt behind it.
            if (string.Equals(_retranslateAsked, key, StringComparison.Ordinal)) return;

            // Said only when it is true, as the inspector does: any refusal used to read "switched
            // off", which sent people to a setting that was already on.
            if (TranslatorCore.Config == null || !TranslatorCore.Config.IsTranslationEnabled)
            {
                _failStatus.Say(AiAsk.Say(AiRefusal.Off, null));
                _failStatus.Tone = Tone.Warning;
                return;
            }

            if (!TranslatorCore.RemoveTranslationForRetranslate(key, storeResult: false))
            {
                _failStatus.Say(AiAsk.CouldNotAsk);
                _failStatus.Tone = Tone.Error;
                return;
            }

            _retranslateAsked = key;
            RefreshRetranslateButton();
            _failStatus.Say(AiAsk.Asking);
            _failStatus.Tone = Tone.Accent;
        }

        /// <summary>
        /// An answer came back. Raised on the WORKER thread — everything below touches Unity
        /// objects, so it hops to the main thread first.
        /// </summary>
        private void OnRetranslateFinished(string key, string value, RetranslateOutcome outcome)
        {
            TranslatorUIManager.RunOnMainThread(() => ShowRetranslateResult(key, value, outcome));
        }

        /// <summary>
        /// The proposal, into the field. ⚠ `value` is already in the file's own form — what
        /// AddToCache would have stored — so it is NOT passed through <see cref="Readable"/>,
        /// which restores a model's wire answer and belongs to the ledger's attempts alone.
        /// </summary>
        private void ShowRetranslateResult(string key, string value, RetranslateOutcome outcome)
        {
            // The event is static and every screen that can ask is listening: this one answers
            // only for the line it asked about.
            if (_retranslateAsked == null || !string.Equals(_retranslateAsked, key, StringComparison.Ordinal)) return;
            _retranslateAsked = null;
            RefreshRetranslateButton();

            // Another line was opened while the AI was answering. The proposal wrote nothing, so
            // nothing is damaged — but it has nowhere to land, and "I asked and got nothing" must
            // have an explanation somewhere rather than nowhere.
            if (_failure == null || !string.Equals(_failure.Key, key, StringComparison.Ordinal))
            {
                TranslatorCore.LogInfo("[Retranslate] Answer arrived after another line was opened — proposal discarded");
                return;
            }

            if (outcome == RetranslateOutcome.Replaced && value != null)
            {
                _aiProposal = value;
                _failInput.Text = value;
                CheckFailInput();
                if (!_foldedForEditing) FoldProposals();
                ShareFailures();
                ShareFailuresSoon();
                _failStatus.Say("New translation proposed — Save to keep it");
                _failStatus.Tone = Tone.Success;
            }
            else if (outcome == RetranslateOutcome.Unchanged)
            {
                _failStatus.Say(AiAsk.SameAgain);
                _failStatus.Tone = Tone.Warning;
            }
            else
            {
                _failStatus.Say(AiAsk.NothingCame);
                _failStatus.Tone = Tone.Error;
            }
        }

        /// <summary>Greyed while an answer for the open line is on its way — no second ask, no race.</summary>
        private void RefreshRetranslateButton()
        {
            if (_failRetranslateBtn == null) return;
            // Greyed with its reason BEFORE the click when the AI cannot answer (the same decision as the queue's door), and while an answer is on its way
            var why = _failure != null ? TranslatorCore.WhyNotAsk(_failure.Key, isOwnUI: false, needsAnswer: true, explicitRequest: true) : AiRefusal.None;
            _failRetranslateBtn.Enabled = _failure != null && why == AiRefusal.None
                                          && !string.Equals(_retranslateAsked, _failure.Key, StringComparison.Ordinal);
            _helpZone?.Describe(_failRetranslateBtn, AiAsk.Say(why, TranslatorCore.LanguageConflict) ?? AiAsk.AskedForAnother);
        }

        private void OnFailSkipClicked()
        {
            if (_failure == null) return;
            string key = _failure.Key;
            // Kept as the game shows it and no longer asked: the filing of a line the AI declines
            // (Answers.Filing.KeptAsIs), decided here by a person. Until the game changes the
            // text — a new version writes a new key — which is what the exclusion is for.
            TranslatorCore.AddToCache(key, key, "S");
            TranslatorCore.SaveCache();
            TranslatorCore.Failures.Remove(key);
            CloseFailureEditor();
            _failStatus.Say("Skipped: kept as the game shows it");
            _failStatus.Tone = Tone.Success;
        }

        private void OnFailExcludeElementClicked() => ExcludeFailedElements(path => path);

        private void OnFailExcludePatternClicked() => ExcludeFailedElements(path => "**/" + LeafOf(path));

        /// <summary>
        /// Through the one door every exclusion takes on this screen — pending until Apply, listed
        /// in Exclusions with the added mark — never straight into the file as the inspector does:
        /// this window applies, so what it queues is seen and undone like any other change.
        /// </summary>
        private void ExcludeFailedElements(Func<string, string> patternOf)
        {
            if (_failure == null || _failure.Elements.Count == 0) return;
            int added = 0;
            foreach (string path in _failure.Elements)
                if (AddPendingExclusion(patternOf(path), quiet: true)) added++;

            TranslatorCore.Failures.Remove(_failure.Key);
            CloseFailureEditor();
            _failStatus.Say(added > 0 ? "Added to Exclusions: applied on Apply" : "Already in Exclusions");
            _failStatus.Tone = Tone.Secondary;
            if (added > 0) NoteAwaitingApply(_failStatus);
            RefreshExclusionsList();
            UpdateApplyButtonText();

            // 🔴 Taken to where the decision now waits. The pattern was queued on another tab, and
            // Apply lit there, with nothing on this one saying that a click was still owed: the
            // exclusion sat pending until somebody noticed the count on the button. The
            // Exclusions tab shows the row with its added mark, and its status line says so.
            if (added > 0)
            {
                _tabBar?.SelectTab("Exclusions");
                _exclusionsStatus.Say(added == 1 ? "1 exclusion added from Failures: applied on Apply" : $"{added} exclusions added from Failures: applied on Apply");
                _exclusionsStatus.Tone = Tone.Secondary;
                NoteAwaitingApply(_exclusionsStatus);
            }
        }

        private static string LeafOf(string path)
        {
            int at = path.LastIndexOf('/');
            return at >= 0 ? path.Substring(at + 1) : path;
        }

        public void OpenOnBitmapReplaceTab()
        {
            SetActive(true);
            _tabBar?.SelectTab("Images");
            RefreshImageReplacementsList();
        }

        public void OpenOnToolsTab()
        {
            SetActive(true);
            _tabBar?.SelectTab("Tools");
            Window.ToBack();
        }

        public void OpenOnFontsTab()
        {
            SetActive(true);
            _tabBar?.SelectTab("Fonts");
            _fontsSubTabBar?.SelectTab("Global");
            Window.ToBack();
        }

        public void OpenOnFontOverridesTab()
        {
            SetActive(true);
            _tabBar?.SelectTab("Fonts");
            _fontsSubTabBar?.SelectTab("Overrides");
            RefreshFontOverridesList();
            Window.ToBack();
        }

        private void OnStartInspectorClicked()
        {
            PickInGame(InspectorMode.Exclusion);
        }

        private void OnStartImageInspectorClicked()
        {
            PickInGame(InspectorMode.BitmapReplace);
        }

        private void OnAddManualPatternClicked()
        {
            string pattern = _manualPatternInput.Text?.Trim();

            if (string.IsNullOrEmpty(pattern))
            {
                _exclusionsStatus.Say("Enter a pattern first");
                _exclusionsStatus.Tone = Tone.Warning;
                return;
            }

            if (!AddPendingExclusion(pattern)) return;

            _manualPatternInput.Text = "";
            _exclusionsStatus.Say("Pattern will be added on Apply");
            _exclusionsStatus.Tone = Tone.Secondary;
            NoteAwaitingApply(_exclusionsStatus);

            RefreshExclusionsList();
            UpdateApplyButtonText();
        }

        /// <summary>
        /// Queues a pattern for Apply — the one door every addition on this screen takes, whether
        /// typed, picked from a search, or taken from a failed line. False when it is already
        /// there; said on the Exclusions status unless <paramref name="quiet"/>.
        /// </summary>
        private bool AddPendingExclusion(string pattern, bool quiet = false)
        {
            bool alreadyExists = TranslatorCore.UserExclusions.Contains(pattern) ||
                                 _pendingExclusionAdds.Contains(pattern);
            bool wasRemoved = _pendingExclusionRemoves.Contains(pattern);

            if (alreadyExists && !wasRemoved)
            {
                if (!quiet)
                {
                    _exclusionsStatus.Say("Pattern already exists");
                    _exclusionsStatus.Tone = Tone.Warning;
                }
                return false;
            }

            // If it was pending removal, just cancel the removal
            if (wasRemoved) _pendingExclusionRemoves.Remove(pattern);
            else _pendingExclusionAdds.Add(pattern);
            return true;
        }

        private void OnFindByValueClicked()
        {
            string searchValue = _findByValueInput?.Text?.Trim();
            if (string.IsNullOrEmpty(searchValue))
            {
                _exclusionsStatus.Say("Enter text to search for");
                _exclusionsStatus.Tone = Tone.Warning;
                return;
            }

            // Show results container
            _findResultsList.Visible = true;

            // Clear previous results
            _findResultsList.Clear();

            // 🔴 One enumeration for every framework, not a list of type names written here.
            // This used to name UI.Text and TMP_Text in its own code, so a player on an NGUI, tk2d,
            // TMProOld, TextMesh or UI Toolkit game could see their text translated and never find
            // it from this screen — while the scanner knew about it all along.
            // See analyse/text-targets-audit.md.
            var found = new List<KeyValuePair<string, string>>();
            var seenPaths = new HashSet<string>();

            foreach (var target in TextTargets.All(text => text.Contains(searchValue)))
            {
                string path = target.Path;
                if (string.IsNullOrEmpty(path) || !seenPaths.Add(path)) continue;

                // The framework, not a snippet of the text: the text is what was searched for, so
                // showing it back says nothing. What the reader cannot guess is why one path looks
                // like a GameObject hierarchy and the next like a list of USS classes.
                found.Add(new KeyValuePair<string, string>(path, target.Engine));
            }

            if (found.Count == 0)
            {
                _exclusionsStatus.Say("No results");
                _exclusionsStatus.Tone = Tone.Warning;
                return;
            }

            foreach (var kvp in found)
            {
                var capturedPath = kvp.Key;
                var row = _screen.Instantiate("FindResult", _findResultsList.Rows, act => act == "pick" ? (Action)(() =>
                {
                    if (!_pendingExclusionAdds.Contains(capturedPath))
                    {
                        _pendingExclusionAdds.Add(capturedPath);
                        RefreshExclusionsList();
                        UpdateApplyButtonText();
                        _exclusionsStatus.Show(Tr("Added:") + $" {capturedPath}");
                        _exclusionsStatus.Tone = Tone.Success;
                        NoteAwaitingApply(_exclusionsStatus);
                    }
                }) : null);
                // Which framework drew it. A UI Toolkit path is a list of USS classes and reads
                // nothing like a GameObject hierarchy — without this, one of the two looks broken.
                row.Say("path", kvp.Key);
                row.Say("engine", kvp.Value);
            }

            _findResultsList.Filled(anotherSubject: true);
            _exclusionsStatus.Say($"Found {found.Count} component(s)");
            _exclusionsStatus.Tone = Tone.Success;
        }

        private void RefreshExclusionsList()
        {
            if (_exclusionsList == null) return;
            Pending.ClearGroup("exclusions");
            _exclusionsList.Clear();

            // Build effective list: current - pending removes + pending adds
            var effectiveExclusions = new List<(string pattern, bool isPending, bool isRemoved)>();

            // Add current exclusions (mark removed ones)
            foreach (var pattern in TranslatorCore.UserExclusions)
            {
                bool isRemoved = _pendingExclusionRemoves.Contains(pattern);
                effectiveExclusions.Add((pattern, false, isRemoved));
            }

            // Add pending additions
            foreach (var pattern in _pendingExclusionAdds)
            {
                effectiveExclusions.Add((pattern, true, false));
            }

            if (effectiveExclusions.Count == 0) return;

            foreach (var (pattern, isPending, isRemoved) in effectiveExclusions)
            {
                var capturedPattern = pattern;
                var row = _screen.Instantiate("ExclusionRow", _exclusionsList.Rows, act =>
                {
                    switch (act)
                    {
                        case "undo": return () =>
                        {
                            _pendingExclusionRemoves.Remove(capturedPattern);
                            RefreshExclusionsList();
                            UpdateApplyButtonText();
                            // "Pattern will be removed on Apply" announced the removal just undone.
                            if (_pendingExclusionRemoves.Count == 0) WithdrawIfStillSaid(_exclusionsStatus);
                        };
                        case "delete": return () => OnDeleteExclusionClicked(capturedPattern);
                        default: return null;
                    }
                });

                // What this row is waiting for is said by the shared mark (green added, red
                // removed) and, for a removal, in words — the row stays until Apply so the
                // removal can be seen and undone, exactly like a change to any other field.
                row.Say("pattern", pattern);
                row.Label("PatternLabel").Tone = isRemoved ? Tone.Muted : Tone.Plain;

                var state = isPending ? PendingState.Added : isRemoved ? PendingState.Removed : PendingState.None;
                Pending.TrackState(row.Root, () => state, "exclusions");

                row.Label("RemovedLabel").Visible = isRemoved;
                row.Button("UndoBtn").Visible = isRemoved;
                row.Button("DeleteBtn").Visible = !isRemoved;
            }

            _exclusionsList.Filled();
        }

        private void OnDeleteExclusionClicked(string pattern)
        {
            // If it was a pending add, just remove from pending
            if (_pendingExclusionAdds.Contains(pattern))
            {
                _pendingExclusionAdds.Remove(pattern);
                _exclusionsStatus.Say("Pending pattern cancelled");
                _exclusionsStatus.Tone = Tone.Secondary;
                NoteAwaitingApply(_exclusionsStatus);
                // The Failures tab may still say an addition waits for Apply: none does any more.
                if (_pendingExclusionAdds.Count == 0) WithdrawIfStillSaid(_failStatus);
            }
            else
            {
                // Mark for removal on Apply
                _pendingExclusionRemoves.Add(pattern);
                _exclusionsStatus.Say("Pattern will be removed on Apply");
                _exclusionsStatus.Tone = Tone.Secondary;
                NoteAwaitingApply(_exclusionsStatus);
            }

            RefreshExclusionsList();
            UpdateApplyButtonText();
        }

        #endregion

        #region Fonts Tab

        // Font overrides UI
        private ScrollList _fontOverridesList;
        private TabBar _fontsSubTabBar;
        private Host _fontsSubTabHost;

        // Font override UI fields
        private LabelHandle _overridesCountLabel;
        private LabelHandle _fontOverrideStatus;
        private FieldHandle _fontOverrideFindInput;
        private FieldHandle _fontOverrideManualInput;
        private ScrollList _fontOverrideFindResultsList;

        // Pending font overrides (local copy, applied on Apply button)
        private List<FontOverrideRule> _pendingFontOverrides = new List<FontOverrideRule>();
        private List<FontOverrideRule> _initialFontOverrides = new List<FontOverrideRule>();
        // Rules that go away on Apply. Kept in the pending list (and on screen, marked) until
        // then, so the removal can be seen and undone; Apply writes the list without them.
        private readonly HashSet<FontOverrideRule> _removedFontOverrides = new HashSet<FontOverrideRule>();

        /// <summary>
        /// Each rule the panel opened with, by the rule — its saved copy. 🔴 **By the rule, no longer
        /// by its place** (2026-10-22): rules move now (↑ ↓, a precise one added above a broad one),
        /// and a comparison by index set each row against its neighbour's saved values.
        /// </summary>
        private readonly Dictionary<FontOverrideRule, FontOverrideRule> _initialOf = new Dictionary<FontOverrideRule, FontOverrideRule>();

        /// <summary>The rules Apply will keep: everything pending, minus what is marked for removal.</summary>
        private List<FontOverrideRule> KeptFontOverrides()
        {
            var kept = new List<FontOverrideRule>(_pendingFontOverrides.Count);
            foreach (var rule in _pendingFontOverrides)
                if (!_removedFontOverrides.Contains(rule)) kept.Add(rule);
            return kept;
        }

        private void InitPendingFontOverrides()
        {
            _pendingFontOverrides.Clear();
            _initialFontOverrides.Clear();
            _removedFontOverrides.Clear();
            _initialOf.Clear();
            foreach (var rule in TranslatorCore.FontOverrides)
            {
                var pending = CloneRule(rule);
                var initial = CloneRule(rule);
                _pendingFontOverrides.Add(pending);
                _initialFontOverrides.Add(initial);
                _initialOf[pending] = initial;
            }
        }

        // ⚠ Every field of the rule, and HasFontOverrideChanges compares every one of them: a
        // field left out here is dropped from every saved rule at the next Apply, and left out
        // there is a change the Apply button never sees. rtl_alignment was both — "Keep game's"
        // chosen in the dropdown, no Apply offered, and the rule's value lost on any other Apply.
        private static FontOverrideRule CloneRule(FontOverrideRule r)
        {
            return new FontOverrideRule
            {
                match = r.match,
                replacement = r.replacement,
                size_multiplier = r.size_multiplier,
                enabled = r.enabled,
                comment = r.comment,
                rtl_alignment = r.rtl_alignment,
            };
        }

        private void OnStartFontOverrideInspector() => PickInGame(InspectorMode.FontOverride);

        /// <summary>
        /// Called from InspectorPanel when a font override target is selected.
        /// </summary>
        public void AddFontOverrideFromInspector(string path)
        {
            // SetActive FIRST so LoadCurrentState initializes _pendingFontOverrides
            SetActive(true);
            _tabBar?.SelectTab("Fonts");
            _fontsSubTabBar?.SelectTab("Overrides");
            // THEN add the new rule (on top of initialized state)
            AddFontOverrideForPath(path);
            // Ensure we're in front of MainPanel (which may have been restored)
            Window.ToBack();
        }

        private void OnAddManualFontOverride()
        {
            string pattern = _fontOverrideManualInput?.Text?.Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                _fontOverrideStatus.Say("Enter a pattern first");
                _fontOverrideStatus.Tone = Tone.Warning;
                return;
            }

            AddFontOverrideForPath(pattern);
            _fontOverrideManualInput.Text = "";
        }

        private void OnFindForFontOverride()
        {
            string searchValue = _fontOverrideFindInput?.Text?.Trim();
            if (string.IsNullOrEmpty(searchValue))
            {
                _fontOverrideStatus.Say("Enter text to search for");
                _fontOverrideStatus.Tone = Tone.Warning;
                return;
            }

            _fontOverrideFindResultsList.Visible = true;
            _fontOverrideFindResultsList.Clear();

            // 🔴 Aligned on the Exclusions tab's Find: TextTargets.All() instead of the old
            // TypeHelper-based uGUI/TMP enumeration, which found nothing on a game drawn by any
            // other framework (NGUI, tk2d, TMProOld, TextMesh, UI Toolkit). The case-insensitive
            // match stays — that is this Find's own trait, not something to align away.
            var found = new List<KeyValuePair<string, string>>();
            var seenPaths = new HashSet<string>();

            foreach (var target in TextTargets.All(text => text.IndexOf(searchValue, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                string path = target.Path;
                if (string.IsNullOrEmpty(path) || !seenPaths.Add(path)) continue;
                found.Add(new KeyValuePair<string, string>(path, target.Engine));
            }

            if (found.Count == 0)
            {
                _fontOverrideStatus.Say("No results");
                _fontOverrideStatus.Tone = Tone.Warning;
                return;
            }

            foreach (var kvp in found)
            {
                var capturedPath = kvp.Key;
                var row = _screen.Instantiate("FindResult", _fontOverrideFindResultsList.Rows,
                    act => act == "pick" ? (Action)(() => AddFontOverrideForPath("path:" + capturedPath)) : null);
                row.Say("path", kvp.Key);
                row.Say("engine", kvp.Value);
            }

            _fontOverrideFindResultsList.Filled(anotherSubject: true);
            _fontOverrideStatus.Say($"Found {found.Count} component(s)");
            _fontOverrideStatus.Tone = Tone.Success;
        }

        private void AddFontOverrideForPath(string match)
        {
            var rule = new FontOverrideRule
            {
                match = match,
                size_multiplier = 1.0f,
                enabled = true
            };
            _pendingFontOverrides.Add(rule);
            // Where the rule is asked (FontRules.InPriority): a precise path added after a broad
            // one goes above it, as it will be when applied.
            var ordered = FontRules.InPriority(_pendingFontOverrides);
            _pendingFontOverrides.Clear();
            _pendingFontOverrides.AddRange(ordered);
            RefreshFontOverridesList();
            UpdateApplyButtonText();
            SayOverrideStatus(rule, "Added", awaitsApply: true, Tone.Success);
        }

        // What the line under the rules last said about ONE rule, so it follows that rule: its
        // pattern edited, the line names the new one; its removal undone, the line goes.
        private FontOverrideRule _overrideStatusRule;
        private string _overrideStatusVerb;
        private bool _overrideStatusAwaitsApply;

        private void SayOverrideStatus(FontOverrideRule rule, string verb, bool awaitsApply, Tone tone)
        {
            if (_fontOverrideStatus == null) return;
            _overrideStatusRule = rule;
            _overrideStatusVerb = verb;
            _overrideStatusAwaitsApply = awaitsApply;
            _fontOverrideStatus.Tone = tone;
            WriteOverrideStatus();
        }

        private void WriteOverrideStatus()
        {
            string what = string.IsNullOrEmpty(_overrideStatusRule.match) ? "(empty rule)" : _overrideStatusRule.match;
            _fontOverrideStatus.Show(_overrideStatusAwaitsApply ? $"{_overrideStatusVerb}: {what} (Apply to save)" : $"{_overrideStatusVerb}: {what}");
            // Even "Removed: X" for a rule never saved: it tells this window's pending session.
            NoteAwaitingApply(_fontOverrideStatus);
        }

        /// <summary>The rule the line names has changed: the line says it again (or goes, when what
        /// it announced was undone), unless something else was written there since.</summary>
        private void OverrideStatusFollows(FontOverrideRule rule, bool withdrawn)
        {
            if (_fontOverrideStatus == null || rule == null || !ReferenceEquals(rule, _overrideStatusRule)) return;
            bool stillSaid = _awaitingApplySaid.TryGetValue(_fontOverrideStatus, out var said) && said == _fontOverrideStatus.Value;
            if (!stillSaid || withdrawn)
            {
                WithdrawIfStillSaid(_fontOverrideStatus);
                _overrideStatusRule = null;
            }
            else WriteOverrideStatus();
        }

        // 🔴 A status line about a change waiting for Apply ("will be added on Apply", "Removed: …
        // (Apply to save)", "Pending pattern cancelled") is a claim about what is pending, and the
        // pending state is replaced as a whole by Apply and by the window opening again (a choice
        // not applied does not survive it). Each such line is noted with what it said, and
        // withdrawn at those two moments — unless something else has been written there since.
        // ⚠ Written 2026-10-02: "Added: <old pattern> (Apply to save)" stayed under a rule whose
        // pattern had been edited, then saved — naming a rule that no longer existed.
        // (The Fonts list's own line needs none of this: RefreshFontsList rewrites it at both moments.)
        private readonly Dictionary<LabelHandle, string> _awaitingApplySaid = new Dictionary<LabelHandle, string>();

        private void NoteAwaitingApply(LabelHandle label)
        {
            if (label != null) _awaitingApplySaid[label] = label.Value;
        }

        /// <summary>What the line announced was undone: it goes, if it still says it.</summary>
        private void WithdrawIfStillSaid(LabelHandle label)
        {
            if (label == null || !_awaitingApplySaid.TryGetValue(label, out var said)) return;
            if (label.Value == said) label.Say("");
            _awaitingApplySaid.Remove(label);
        }

        private void WithdrawAwaitingApply()
        {
            foreach (var kvp in _awaitingApplySaid)
                if (kvp.Key.Value == kvp.Value) kvp.Key.Say("");
            _awaitingApplySaid.Clear();
            _overrideStatusRule = null;
        }

        private void RefreshFontOverridesList()
        {
            if (_fontOverridesList == null) return;

            _rtlControlsVisible = TranslatorCore.TargetIsRightToLeft || FontManager.AnyFontCrossesDirection;

            foreach (var dropdown in _overrideRtlDropdowns)
                dropdown.Destroy();
            _overrideRtlDropdowns.Clear();

            _fontOverridesList.Clear();
            _overrideRowOf.Clear();
            Pending.ClearGroup("overrides");

            if (_overridesCountLabel != null)
            {
                int kept = _pendingFontOverrides.Count - _removedFontOverrides.Count;
                _overridesCountLabel.Show(kept > 0 ? $"{kept} rule(s)" : "No rules defined");
            }

            for (int i = 0; i < _pendingFontOverrides.Count; i++)
            {
                CreateFontOverrideRow(i, _pendingFontOverrides[i]);
            }

            if (_pendingFontOverrides.Count > 0) _fontOverridesList.Filled();
        }

        /// <summary>
        /// A rule that goes away on Apply: its card stays, reduced to what identifies it, marked
        /// and worded as waiting, with the one action that still makes sense.
        /// </summary>
        private void CreateRemovedFontOverrideRow(int index, FontOverrideRule rule)
        {
            var row = _screen.Instantiate("RemovedOverrideRow", _fontOverridesList.Rows, act => act == "undo" ? (Action)(() =>
            {
                _removedFontOverrides.Remove(rule);
                RefreshFontOverridesList();
                UpdateApplyButtonText();
                // "Removed: … (Apply to save)" announced what was just undone.
                OverrideStatusFollows(rule, withdrawn: true);
            }) : null);
            Pending.TrackState(row.Root, () => PendingState.Removed, "overrides");
            row.Say("match", string.IsNullOrEmpty(rule.match) ? "(empty rule)" : rule.match);
            _overrideRowOf[rule] = row;
        }

        private void CreateFontOverrideRow(int index, FontOverrideRule rule)
        {
            if (_removedFontOverrides.Contains(rule)) { CreateRemovedFontOverrideRow(index, rule); return; }

            // A rule the panel opened with is compared field by field to what it was (its saved copy,
            // found by the rule: rules move); a rule added since is one thing waiting as a whole. A
            // removal keeps its slot until Apply.
            _initialOf.TryGetValue(rule, out FontOverrideRule initial);
            // ⚠ The acts read the rule itself, never the place it was built at: a move swaps two
            // cards without rebuilding them (MoveFontOverride).

            BuiltScreen row = null;
            row = _screen.Instantiate("OverrideRow", _fontOverridesList.Rows, act =>
            {
                switch (act)
                {
                    case "matchChanged": return () =>
                    {
                        if (_fillingRows || !_pendingFontOverrides.Contains(rule)) return;
                        rule.match = row.Field("MatchInput").Text;
                        UpdateApplyButtonText();
                        OverrideStatusFollows(rule, withdrawn: false);
                    };
                    // Delete: a rule the panel opened with waits for Apply, marked and undoable;
                    // one added since simply goes, there is nothing on disk to take back.
                    case "delete": return () =>
                    {
                        if (!_pendingFontOverrides.Contains(rule)) return;
                        if (initial != null) _removedFontOverrides.Add(rule);
                        else _pendingFontOverrides.Remove(rule);
                        RefreshFontOverridesList();
                        UpdateApplyButtonText();

                        // The line under the rules still said "Added: … (Apply to save)" about a
                        // rule that no longer exists. It now says what just happened: gone at once
                        // for a rule never saved, waiting for Apply for one that was.
                        SayOverrideStatus(rule, "Removed", awaitsApply: initial != null, Tone.Secondary);
                    };
                    case "sizeChanged": return () =>
                    {
                        if (_fillingRows) return;
                        float rounded = FontOverrideRule.RoundSize(row.Slider("OverrideSize").Value);
                        if (_pendingFontOverrides.Contains(rule))
                        {
                            rule.size_multiplier = rounded;
                            UpdateApplyButtonText();
                        }
                        ShowOverrideSizeButtons(row, rule, initial);
                    };
                    // Undo: back to the size this rule was saved with (a rule added since has
                    // nothing saved, and shows no Undo).
                    case "sizeUndo": return () =>
                    {
                        if (initial == null || !_pendingFontOverrides.Contains(rule)) return;
                        SetOverrideSizeSlider(row, initial.size_multiplier);
                        rule.size_multiplier = initial.size_multiplier;
                        UpdateApplyButtonText();
                        ShowOverrideSizeButtons(row, rule, initial);
                    };
                    case "sizeDefault": return () =>
                    {
                        if (!_pendingFontOverrides.Contains(rule)) return;
                        SetOverrideSizeSlider(row, 1f);
                        rule.size_multiplier = 1f;
                        UpdateApplyButtonText();
                        ShowOverrideSizeButtons(row, rule, initial);
                    };
                    case "moveUp": return () => MoveFontOverride(rule, -1);
                    case "moveDown": return () => MoveFontOverride(rule, +1);
                    case "rtlChanged": return () =>
                    {
                        if (_fillingRows || !_pendingFontOverrides.Contains(rule)) return;
                        string selected = row.Dropdown("OverrideRtl").SelectedValue;
                        rule.rtl_alignment =
                            selected == "Mirror" ? "mirror" : selected == "Keep game's" ? "keep" : null;
                        UpdateApplyButtonText();
                    };
                    default: return null;
                }
            });
            _overrideRowOf[rule] = row;
            if (initial == null) Pending.TrackState(row.Root, () => PendingState.Added, "overrides");
            else Pending.TrackState(row.Root, () => MovedFromSaved(rule, initial) ? PendingState.Modified : PendingState.None, "overrides");

            ShowMoveButtons(row, rule);

            _fillingRows = true;
            try
            {
                var matchInput = row.Field("MatchInput");
                matchInput.Text = rule.match ?? "";
                if (initial != null)
                    Pending.Track(matchInput, () => (rule.match ?? "") != (initial.match ?? ""), "overrides");

                // Size multiplier — the mod's other "Size:" slider (the Fonts sub-tab's per-font
                // row) reads label → slider → value, and so does this one.
                var sizeSlider = row.Slider("OverrideSize");
                sizeSlider.Value = rule.size_multiplier > 0.001f ? rule.size_multiplier : 1.0f;
                if (initial != null)
                    Pending.Track(sizeSlider, () => Math.Abs(rule.size_multiplier - initial.size_multiplier) > 0.001f, "overrides");
                ShowOverrideSizeButtons(row, rule, initial);

                // RTL alignment for the matched components (only when this translation involves
                // right-to-left text): inherit the font's setting, or force mirror/keep here — the
                // per-rule refinement the bench demanded (one game, mirroring pane next to
                // one-side-built buttons).
                if (_rtlControlsVisible)
                {
                    row.Host("RtlRow").Visible = true;
                    string initialRtl = string.Equals(rule.rtl_alignment, "mirror", StringComparison.OrdinalIgnoreCase) ? "Mirror"
                                      : string.Equals(rule.rtl_alignment, "keep", StringComparison.OrdinalIgnoreCase) ? "Keep game's"
                                      : "Inherit from font";
                    var rtlDropdown = row.Dropdown("OverrideRtl");
                    rtlDropdown.SetOptions(new[] { "Inherit from font", "Mirror", "Keep game's" });
                    rtlDropdown.SelectedValue = initialRtl;
                    _overrideRtlDropdowns.Add(rtlDropdown);
                    if (initial != null)
                        Pending.Track(rtlDropdown.Handle, () => !string.Equals(rule.rtl_alignment, initial.rtl_alignment, StringComparison.OrdinalIgnoreCase), "overrides");
                }
            }
            finally { _fillingRows = false; }
        }

        /// <summary>
        /// One rule a place up (-1) or down (+1), when the two may change places (FontRules.CanSwap):
        /// the two cards swap and arrive where they now stand.
        ///
        /// 🔴 **Nothing rebuilt** (user, 2026-10-22): rebuilding the list made every card's Match
        /// field blink, which drew the eye away from the two cards that moved.
        /// </summary>
        private void MoveFontOverride(FontOverrideRule rule, int by)
        {
            int index = _pendingFontOverrides.IndexOf(rule);
            int other = index + by;
            if (index < 0 || other < 0 || other >= _pendingFontOverrides.Count) return;
            int upper = Math.Min(index, other), lower = Math.Max(index, other);
            if (!FontRules.CanSwap(_pendingFontOverrides[upper], _pendingFontOverrides[lower])) return;

            var neighbour = _pendingFontOverrides[other];
            _pendingFontOverrides[index] = neighbour;
            _pendingFontOverrides[other] = rule;

            if (_overrideRowOf.TryGetValue(rule, out var movedRow) && _overrideRowOf.TryGetValue(neighbour, out var neighbourRow))
            {
                _fontOverridesList.Swap(movedRow.Root, neighbourRow.Root);
                movedRow.Root.Arrive();
                neighbourRow.Root.Arrive();
            }
            else RefreshFontOverridesList();

            // What each card may do depends on its neighbours, which have just changed.
            foreach (var kvp in _overrideRowOf) ShowMoveButtons(kvp.Value, kvp.Key);
            UpdateApplyButtonText();
        }

        /// <summary>Each rule's card, by the rule — to move it without rebuilding the list.</summary>
        private readonly Dictionary<FontOverrideRule, BuiltScreen> _overrideRowOf = new Dictionary<FontOverrideRule, BuiltScreen>();

        /// <summary>
        /// Up and down, where the order is the author's to decide: not past a path rule of other
        /// precision, which keeps its place by precision (FontRules.CanSwap). A card waiting for
        /// removal has no such buttons.
        /// </summary>
        private void ShowMoveButtons(BuiltScreen row, FontOverrideRule rule)
        {
            if (_removedFontOverrides.Contains(rule)) return;
            int index = _pendingFontOverrides.IndexOf(rule);
            row.Button("MoveUpBtn").Enabled = index > 0 && FontRules.CanSwap(_pendingFontOverrides[index - 1], rule);
            row.Button("MoveDownBtn").Enabled = index >= 0 && index < _pendingFontOverrides.Count - 1
                                                && FontRules.CanSwap(rule, _pendingFontOverrides[index + 1]);
        }

        /// <summary>
        /// Whether a saved rule stands elsewhere than it was saved — its rank among the saved rules,
        /// the ones added since left out, against its saved rank.
        /// </summary>
        private bool MovedFromSaved(FontOverrideRule rule, FontOverrideRule initial)
        {
            int rank = 0;
            foreach (var other in _pendingFontOverrides)
            {
                if (ReferenceEquals(other, rule)) break;
                if (_initialOf.ContainsKey(other)) rank++;
            }
            return rank != _initialFontOverrides.IndexOf(initial);
        }

        /// <summary>Moves a rule's size slider without its move being taken as the user's.
        /// A rule with no size of its own (0) is drawn at 100%, as when the row is built.</summary>
        private void SetOverrideSizeSlider(BuiltScreen row, float sizeMultiplier)
        {
            _fillingRows = true;
            try { row.Slider("OverrideSize").Value = sizeMultiplier > 0.001f ? sizeMultiplier : 1.0f; }
            finally { _fillingRows = false; }
        }

        /// <summary>Undo when the rule's size differs from the one it was saved with; 100% when
        /// the size shown is not already 100%.</summary>
        private static void ShowOverrideSizeButtons(BuiltScreen row, FontOverrideRule rule, FontOverrideRule initial)
        {
            float shown = FontOverrideRule.RoundSize(row.Slider("OverrideSize").Value);
            row.Button("SizeUndoBtn").Visible = initial != null && Math.Abs(rule.size_multiplier - initial.size_multiplier) > 0.001f;
            row.Button("SizeDefaultBtn").Visible = Math.Abs(shown - 1f) > 0.001f;
        }

        /// <summary>
        /// The font cards built, in the order shown, each with the font it was built for. Kept from
        /// one opening to the next: building one costs some 6 ms under IL2CPP (301 ms for 47 fonts,
        /// measured 2026-10-09), filling it again 0.6.
        /// </summary>
        private readonly List<KeyValuePair<string, BuiltScreen>> _fontRows = new List<KeyValuePair<string, BuiltScreen>>();

        /// <summary>
        /// The fonts still to be built into cards, from <see cref="_fontsBuilt"/> on — built a few
        /// per frame from Update, inside <see cref="TranslatorScanner.DeliberateBudgetMs"/>: the
        /// window opens at once and the list fills while the person reaches the Fonts tab (user,
        /// 2026-10-09: « ça finira en quelques frames »). Null when nothing is being built.
        /// </summary>
        private List<FontDisplayInfo> _fontsToBuild;
        private int _fontsBuilt;

        /// <summary>
        /// 🔴 **The fonts are read again in full every time**, and the cards are reused only when
        /// they are EXACTLY the same fonts in the same order: one font appeared, left or moved, and
        /// the list is built again from nothing, as it always was. A font found since the last
        /// opening can therefore never be missed (user, 2026-10-09) — at worst the build is paid.
        /// A reused card is filled in full: everything it shows is set again, shown or hidden.
        /// Cards to build are built a few per frame (<see cref="BuildSomeFontRows"/>); a refresh
        /// asked meanwhile starts over from what is detected then.
        /// </summary>
        /// <param name="detected">The fonts as just read by the caller, so one opening reads them
        /// once (36 ms each time, measured); null reads them here.</param>
        private void RefreshFontsList(List<FontDisplayInfo> detected = null)
        {
            if (_fontsList == null) return;
            _fontsToBuild = null;

            _rtlControlsVisible = TranslatorCore.TargetIsRightToLeft || FontManager.AnyFontCrossesDirection;
            TranslatorCore.LogDebug($"[TranslationParametersPanel] RefreshFontsList called");
            Pending.ClearGroup("fonts");
            _rtlToggles.Clear();
            _screen.Host("RtlAllRow").Visible = false;

            long at = SpentFrom;
            var fonts = detected ?? FontManager.GetDetectedFontsInfo();
            at = Spent("detected fonts", at);
            fonts = ApplyStableFontOrder(fonts);
            Spent("font order", at);

            bool reuse = SameFontRows(fonts);
            // 🔴 Fonts gone or added, the rest unchanged and in order: the cards of the fonts still
            // there are kept — the person's place in the list with them — and only the new ones are
            // built, at the end where the frozen order puts them. Rebuilt from nothing, the list
            // emptied and went back to its first row after an Apply (user, 2026-10-10).
            var keptRows = reuse ? null : RowsKeptFor(fonts);
            if (keptRows != null)
            {
                RemoveFontRowsNotIn(fonts);
                if (DiagnosticOnce.First("fonts-list-partial", $"{_fontRows.Count}/{fonts.Count}"))
                    TranslatorCore.LogDebug($"[TranslationParametersPanel] fonts list: {_fontRows.Count} card(s) kept, {fonts.Count - _fontRows.Count} to build");
                _fontsList.Filled();
                for (int i = 0; i < _fontRows.Count; i++)
                    FillFontRow(_fontRows[i].Value, fonts[i]);
                if (_fontRows.Count == fonts.Count) { FinishFontsList(fonts.Count); return; }
                _fontsToBuild = fonts;
                _fontsBuilt = _fontRows.Count;
                BuildSomeFontRows();
                return;
            }
            if (!reuse)
            {
                // Why from nothing, once per distinct case (Debug logging): the first place the cards
                // and the fonts part.
                if (TranslatorCore.DebugMode && _fontRows.Count > 0)
                {
                    int at0 = 0;
                    while (at0 < fonts.Count && at0 < _fontRows.Count && fonts[at0].Name == _fontRows[at0].Key) at0++;
                    string why = $"{_fontRows.Count} card(s) for {fonts.Count} font(s), first apart at {at0}: card '{(at0 < _fontRows.Count ? _fontRows[at0].Key : "-")}' font '{(at0 < fonts.Count ? fonts[at0].Name : "-")}'";
                    if (DiagnosticOnce.First("fonts-list-rebuilt", why))
                        TranslatorCore.LogDebug($"[TranslationParametersPanel] fonts list built again from nothing: {why}");
                }
                // Clean up searchable dropdowns first
                foreach (var dropdown in _fallbackDropdowns)
                {
                    dropdown.Destroy();
                }
                _fallbackDropdowns.Clear();

                _fontsList.Clear();
                _fontRows.Clear();
                _identifyByFont.Clear();
                // Its row has just been destroyed: dressing that "?" back threw on every later reset —
                // closing this window, clicking another "?", starting the override inspector (which
                // then never opened). The font stays shown; its new "?" is found below.
                _highlightedButton = null;
            }

            if (fonts.Count == 0)
            {
                RebindHighlight();
                if (_fontsStatus != null)
                {
                    _fontsStatus.Say("0 fonts detected");
                    _fontsStatus.Tone = Tone.Muted;
                }
                return;
            }

            // Cache system fonts if not already done
            if (_systemFonts == null)
            {
                _systemFonts = FontManager.SystemFonts;
            }

            _fontsList.Filled();

            if (reuse)
            {
                for (int i = 0; i < fonts.Count; i++)
                    FillFontRow(_fontRows[i].Value, fonts[i]);
                FinishFontsList(fonts.Count);
                return;
            }

            _fontsToBuild = fonts;
            _fontsBuilt = 0;
            if (_fontsStatus != null)
            {
                _fontsStatus.Say($"{fonts.Count} font(s) detected");
                _fontsStatus.Tone = Tone.Secondary;
            }
            BuildSomeFontRows();
        }

        /// <summary>
        /// The next cards, at least one, then more while this frame's budget lasts. Asked from
        /// Update, which runs while the window is open: a window closed before the end leaves a
        /// list shorter than the fonts, which the next opening sees and builds again.
        /// </summary>
        private void BuildSomeFontRows()
        {
            var fonts = _fontsToBuild;
            if (fonts == null) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            float budgetMs = TranslatorScanner.DeliberateBudgetMs();
            do
            {
                var info = fonts[_fontsBuilt++];
                var row = BuildFontRow(info);
                _fontRows.Add(new KeyValuePair<string, BuiltScreen>(info.Name, row));
                FillFontRow(row, info);
            }
            while (_fontsBuilt < fonts.Count && watch.Elapsed.TotalMilliseconds < budgetMs);

            // The bulk verbs act on the boxes built so far; shown from the first one.
            _screen.Host("RtlAllRow").Visible = _rtlToggles.Count > 0;

            if (_fontsBuilt < fonts.Count) return;
            _fontsToBuild = null;
            FinishFontsList(fonts.Count);
        }

        private void FinishFontsList(int count)
        {
            RebindHighlight();
            _screen.Host("RtlAllRow").Visible = _rtlToggles.Count > 0;

            if (_fontsStatus != null)
            {
                _fontsStatus.Say($"{count} font(s) detected");
                _fontsStatus.Tone = Tone.Success;
            }
        }

        /// <summary>The cards built are these fonts, in this order, and still exist.</summary>
        private bool SameFontRows(List<FontDisplayInfo> fonts)
        {
            if (fonts == null || fonts.Count != _fontRows.Count || fonts.Count == 0) return false;
            for (int i = 0; i < fonts.Count; i++)
            {
                if (!string.Equals(fonts[i].Name, _fontRows[i].Key, StringComparison.Ordinal)) return false;
                var built = _fontRows[i].Value;
                if (built == null || built.Root == null || built.Root.Object == null) return false;
            }
            return true;
        }

        /// <summary>
        /// Whether the cards built can stay for these fonts: every font that has a card comes first,
        /// in the cards' own order, and the fonts without one after them (the frozen order appends
        /// newcomers, ApplyStableFontOrder). Null when not — the list is then built from nothing.
        /// </summary>
        private HashSet<string> RowsKeptFor(List<FontDisplayInfo> fonts)
        {
            if (fonts == null || fonts.Count == 0 || _fontRows.Count == 0) return null;
            var built = new Dictionary<string, BuiltScreen>(StringComparer.Ordinal);
            foreach (var kv in _fontRows)
            {
                if (kv.Value == null || kv.Value.Root == null || kv.Value.Root.Object == null) return null;
                built[kv.Key] = kv.Value;
            }
            var kept = new HashSet<string>(StringComparer.Ordinal);
            int next = 0;                                     // the next card, in the cards' order
            bool newcomerSeen = false;
            foreach (var font in fonts)
            {
                if (!built.ContainsKey(font.Name)) { newcomerSeen = true; continue; }
                if (newcomerSeen) return null;                // a kept card after a new one: reordered
                while (next < _fontRows.Count && _fontRows[next].Key != font.Name) next++;
                if (next == _fontRows.Count) return null;     // out of the cards' order
                kept.Add(font.Name);
                next++;
            }
            return kept.Count == 0 ? null : kept;
        }

        /// <summary>The cards of fonts no longer detected, taken out with their menu and Identify button.</summary>
        private void RemoveFontRowsNotIn(List<FontDisplayInfo> fonts)
        {
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var font in fonts) wanted.Add(font.Name);
            for (int i = _fontRows.Count - 1; i >= 0; i--)
            {
                var kv = _fontRows[i];
                if (wanted.Contains(kv.Key)) continue;
                var dropdown = kv.Value.Dropdown("Fallback");
                if (dropdown != null && _fallbackDropdowns.Remove(dropdown)) dropdown.Destroy();
                _identifyByFont.Remove(kv.Key);
                // Its "?" goes with it: dressing it back would throw (see the full rebuild).
                if (kv.Key == _highlightedFontName) _highlightedButton = null;
                _fontsList.Remove(kv.Value.Root);
                _fontRows.RemoveAt(i);
            }
        }

        // Row order held for the whole editing session. Rebuilt only when the user opens the panel
        // or asks for a refresh — never behind their back.
        private List<string> _fontRowOrder;

        /// <summary>Forget the frozen order so the next list build re-ranks from scratch.</summary>
        private void InvalidateFontOrder() => _fontRowOrder = null;

        /// <summary>
        /// Keep the rows where the user last saw them. The ranking (configured first, then presence
        /// in the scene) is a good STARTING order, but it must not move under the user's hands:
        /// ApplySettings rebuilds this list, and the scene keeps changing while the panel is open,
        /// so re-ranking there moved the very row that had just been edited. Fonts appearing since
        /// the order was taken are appended, keeping their relative ranking.
        /// </summary>
        private List<FontDisplayInfo> ApplyStableFontOrder(List<FontDisplayInfo> fonts)
        {
            if (fonts == null || fonts.Count == 0) return fonts;

            if (_fontRowOrder == null)
            {
                _fontRowOrder = new List<string>(fonts.Count);
                foreach (var f in fonts) _fontRowOrder.Add(f.Name);
                return fonts;
            }

            var byName = new Dictionary<string, FontDisplayInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in fonts) byName[f.Name] = f;

            var ordered = new List<FontDisplayInfo>(fonts.Count);
            foreach (var name in _fontRowOrder)
            {
                if (byName.TryGetValue(name, out var f))
                {
                    ordered.Add(f);
                    byName.Remove(name);
                }
            }
            // Newly detected fonts: appended in ranking order, and joining the frozen order so they
            // stay put from now on.
            foreach (var f in fonts)
            {
                if (!byName.ContainsKey(f.Name)) continue;
                ordered.Add(f);
                _fontRowOrder.Add(f.Name);
            }
            return ordered;
        }

        /// <summary>
        /// One detected font, from its template: name and presence, the Translate box and the
        /// Identify button on the first line; the RTL box when this translation involves
        /// right-to-left text; the fallback picker for fonts that support one; the size slider
        /// with its Auto box for the font types whose design-scale means something.
        /// </summary>
        private BuiltScreen BuildFontRow(FontDisplayInfo fontInfo)
        {
            // Capture values for closure — a card is reused only for the font it was built for
            string capturedFontName = fontInfo.Name;

            long at = SpentFrom;
            BuiltScreen row = null;
            row = _screen.Instantiate("FontRow", _fontsList.Rows, act =>
            {
                switch (act)
                {
                    case "identify": return () => ToggleFontHighlight(capturedFontName, row.Button("IdentifyBtn"));
                    case "extract": return () => ExtractFont(capturedFontName);
                    case "enabledChanged": return () => { if (!_fillingRows) OnFontEnableChanged(capturedFontName, row.Toggle("EnableToggle").IsOn); };
                    case "rtlChanged": return () => { if (!_fillingRows) OnFontRtlAlignChanged(capturedFontName, row.Toggle("RtlMirrorToggle").IsOn); };
                    case "fallbackChanged": return () =>
                    {
                        if (_fillingRows) return;
                        // Markers are display only — what gets stored is the font name
                        string selectedValue = FontManager.StripOptionMarker(row.Dropdown("Fallback").SelectedValue);
                        string fallback = selectedValue == "(None)" ? null : selectedValue;
                        OnFontFallbackChanged(capturedFontName, fallback);
                    };
                    case "scaleChanged": return () =>
                    {
                        if (_fillingRows) return;
                        OnFontScaleChanged(capturedFontName, (float)Math.Round(row.Slider("Scale").Value, 2));
                        ShowScaleButtons(row, capturedFontName);
                    };
                    // Undo: back to the size saved for this font, nothing left waiting.
                    case "scaleUndo": return () =>
                    {
                        float saved = SavedFontSizePercent(capturedFontName);
                        SetScaleSlider(row, saved);
                        var cur = GetEffectiveFontSettings(capturedFontName);
                        _pendingFontSettings[capturedFontName] = (cur.enabled, cur.fallback, saved, cur.scaleAuto, cur.mirrorRtl, cur.keepLines);
                        if (_fontsStatus != null)
                        {
                            _fontsStatus.Show($"Font size of {capturedFontName} back to {(int)Math.Round(saved * 100f)}%");
                            _fontsStatus.Tone = Tone.Secondary;
                        }
                        UpdateApplyButtonText();
                        ShowScaleButtons(row, capturedFontName);
                    };
                    // 100%: the slider's wheel and drag move in small steps, so the exact native
                    // size is hard to land on by hand. Waits for Apply like any other move.
                    case "scaleDefault": return () =>
                    {
                        SetScaleSlider(row, 1f);
                        OnFontScaleChanged(capturedFontName, 1f);
                        ShowScaleButtons(row, capturedFontName);
                    };
                    case "autoScaleChanged": return () => { if (!_fillingRows) OnFontAutoScaleChanged(capturedFontName, row.Toggle("AutoScale").IsOn); };
                    case "keepLinesChanged": return () => { if (!_fillingRows) OnFontKeepLinesChanged(capturedFontName, row.Toggle("KeepLines").IsOn); };
                    default: return null;
                }
            });
            _identifyByFont[capturedFontName] = row.Button("IdentifyBtn");
            _extractByFont[capturedFontName] = row.Button("ExtractBtn");
            _extractType[capturedFontName] = fontInfo.Type;
            LookUpExtract(capturedFontName);
            ShowExtract(capturedFontName);
            Spent("card build", at);
            return row;
        }

        // ── Extract: one game font's file into fonts/ (GameFontFiles) ───────────────────────────

        private const string ExtractHelp = "Saves this font's file from the game into the fonts folder. It then appears among the Custom fonts.";
        private readonly Dictionary<string, ButtonHandle> _extractByFont = new Dictionary<string, ButtonHandle>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _extractSource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _extractType = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The family a TMP asset was made from, when no link to its file survived the build (FaceFamilyOf).
        private readonly Dictionary<string, string> _extractFamily = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private string FamilyOf(string fontName) => _extractFamily.TryGetValue(fontName, out var f) ? f : null;
        private int _extractSeen = -1;

        // Fonts that are an SDF asset Extract can trace (TMP, UI Toolkit), looked up once per card.
        private readonly HashSet<string> _extractTraceable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The asset name to trace when the font has no file (an SDF asset: its atlas), or null.</summary>
        private string TraceNameOf(string fontName) => _extractTraceable.Contains(fontName) ? fontName : null;

        private static string FontsFolder => System.IO.Path.Combine(TranslatorCore.ModFolder, UnityGameTranslator.Common.AssetPacks.FontsFolder);

        /// <summary>
        /// What Extract works from for one card — the game's Font it is drawn from, its family, its
        /// atlas — looked up in the assets loaded NOW (a TMP asset's source file means a scan of them).
        /// </summary>
        private void LookUpExtract(string fontName)
        {
            _extractType.TryGetValue(fontName, out var type);
            _extractSource[fontName] = FontManager.SourceFontNameOf(fontName, type);
            _extractFamily[fontName] = _extractSource[fontName] == null ? FontManager.FaceFamilyOf(fontName, type) : null;
            if (FontManager.TraceableAssetOf(fontName, type) != null) _extractTraceable.Add(fontName);
            else _extractTraceable.Remove(fontName);
        }

        /// <summary>
        /// Every card's Extract asked again, when the window opens.
        ///
        /// 🔴 **Why** (2026-10-22, « il ne me dégrise jamais Extract ») : what a card answers was
        /// looked up once, when the card was built, and cards are kept from one opening to the next.
        /// A TextMesh Pro font of another room, not loaded then, stayed « no atlas » for the session
        /// once the game had loaded it; a file deleted from the fonts folder stayed « already there ».
        /// One scan of the loaded assets tells which fonts came in since; only those are looked up
        /// again. The folder is read again by ShowExtract itself.
        /// </summary>
        private void RecheckExtract()
        {
            if (_extractByFont.Count == 0) return;
            HashSet<string> loaded = null;
            foreach (var name in new List<string>(_extractByFont.Keys))
            {
                if (_extractTraceable.Contains(name)) { ShowExtract(name); continue; }
                if (loaded == null) loaded = FontManager.LoadedTraceableNames();
                if (loaded.Contains(name)) LookUpExtract(name);
                ShowExtract(name);
            }
        }

        /// <summary>A TextMesh Pro font whose atlas the game holds nowhere right now (not loaded).</summary>
        private bool NotLoaded(string fontName) =>
            !_extractTraceable.Contains(fontName) && _extractType.TryGetValue(fontName, out var type) && FontManager.IsTmpType(type);

        /// <summary>Extract on one card: offered when the game holds the font's file, greyed with the reason otherwise.</summary>
        private void ShowExtract(string fontName)
        {
            if (!_extractByFont.TryGetValue(fontName, out var button) || button == null) return;
            _extractSource.TryGetValue(fontName, out var source);
            string why = GameFontFiles.WhyNotExtract(source, FamilyOf(fontName), TraceNameOf(fontName), FontsFolder, out _, NotLoaded(fontName));
            button.Enabled = why == null;
            // Said once per font and reason: a greyed Extract read only on hover left nothing to diagnose by.
            if (why != null && DiagnosticOnce.First("extract-greyed", fontName + "\u0001" + why))
                TranslatorCore.LogInfo($"[GameFonts] Extract on '{fontName}' ({(_extractType.TryGetValue(fontName, out var t) ? t : "?")}): {why}");
            _helpZone?.Describe(button, why ?? ExtractHelp);
        }

        /// <summary>The cards' Extract, drawn again when the index or an extraction changed what they answer.</summary>
        private void ShowExtractChanges()
        {
            if (_extractSeen == GameFontFiles.Changes) return;
            _extractSeen = GameFontFiles.Changes;
            foreach (var name in new List<string>(_extractByFont.Keys)) ShowExtract(name);
        }

        /// <summary>Opens the fonts folder in the system's file browser — as the packs card opens its own.</summary>
        private void OnOpenFontsFolderClicked()
        {
            System.IO.Directory.CreateDirectory(FontsFolder);
            if (!TranslatorCore.OpenFolderSafe(FontsFolder) && _fontsStatus != null)
            {
                _fontsStatus.Show("Could not open the fonts folder: " + FontsFolder);
                _fontsStatus.Tone = Tone.Warning;
            }
        }

        /// <summary>
        /// Extract, asked first: a game's font has its own licence, and the copy is for adapting it for
        /// one's own use — said before it is written (user, 2026-10-10; the Manager's Export says the same).
        /// </summary>
        private void ExtractFont(string fontName)
        {
            _extractSource.TryGetValue(fontName, out var source);
            if (GameFontFiles.WhyNotExtract(source, FamilyOf(fontName), TraceNameOf(fontName), FontsFolder, out var font) != null) return;
            string shown = font?.Name ?? TraceNameOf(fontName);
            Intents.Confirm("Extract font",
                $"{UnityGameTranslator.Common.UnityFiles.GameFonts.ExportNotice}\n\n{shown} is saved in the fonts folder, where it becomes a Custom font.",
                "Extract", () => RunExtract(fontName), isDanger: false);
        }

        private void RunExtract(string fontName)
        {
            _extractSource.TryGetValue(fontName, out var source);
            string traceName = TraceNameOf(fontName);
            if (GameFontFiles.WhyNotExtract(source, FamilyOf(fontName), traceName, FontsFolder, out var font) != null) return;
            string shown = font?.Name ?? traceName;
            Action<string> done = written =>
            {
                if (_fontsStatus != null)
                {
                    _fontsStatus.Show(written != null
                        ? $"{shown} extracted into the fonts folder. It is now a Custom font."
                        : $"Could not extract {shown}. See the log.");
                    _fontsStatus.Tone = written != null ? Tone.Success : Tone.Warning;
                }
                // The new Custom font joins every card's menu; the cards keep their order and the view
                // its place — an Extract is no Refresh List, and re-ranking sent the list back to its
                // first row under the card just extracted from (2026-10-10).
                if (written != null) { CustomFontLoader.Rescan(); RefreshFontsList(); }
            };
            // The game's file when it has one (exact); otherwise the letters traced from the atlas.
            if (font != null) GameFontFiles.Extract(font, FontsFolder, done);
            else GameFontFiles.ExtractTraced(FontManager.TraceableAssetOf(fontName, _extractType[fontName]), traceName, FontsFolder, done);
            ShowExtract(fontName);
        }

        /// <summary>
        /// What one card shows, set in full — a reused card must not keep anything from the
        /// opening before: every optional part is shown or hidden here, never only shown.
        /// </summary>
        private void FillFontRow(BuiltScreen row, FontDisplayInfo fontInfo)
        {
            string capturedFontName = fontInfo.Name;
            long at = SpentFrom;

            _fillingRows = true;
            try
            {
                // Font name and type
                row.Say("font", $"{fontInfo.Name} ({fontInfo.Type})");

                // How present this font is on the screen right now — the figure that tells the user
                // whether a font is worth configuring. -1 means the count couldn't be taken; say
                // nothing rather than show a misleading zero.
                var count = row.Label("SceneCount");
                count.Visible = fontInfo.SceneCount >= 0;
                if (fontInfo.SceneCount >= 0)
                {
                    row.Say("sceneCount", $"{fontInfo.SceneCount} " + Tr("in scene"));
                    count.Tone = fontInfo.SceneCount > 0 ? Tone.Secondary : Tone.Muted;
                }

                // What the translation wrote with this font and the font cannot display — characters it
                // lacks, or text it cannot shape — measured, any language (FontManager.Coverage). The
                // corner's own sentence while no fallback is chosen (the way out is this row's picker);
                // once one is, what that fallback still lacks — the corner no longer asks (FontNotices).
                var problem = FontManager.ProblemOf(capturedFontName);
                row.Label("MissingChars").Visible = problem != null;
                if (problem != null)
                    row.Say("missingChars", FontNotices.ForFont(problem.Value));

                // Its fallback cannot draw the underlines, strikethroughs or highlights the translation
                // uses. Said here even once the translator kept it (the corner's Ignore): this row is
                // where the fallback is chosen, so where it is weighed.
                bool noDecorations = FontManager.DecorationProblemOf(capturedFontName) != null;
                row.Label("NoDecorations").Visible = noDecorations;
                if (noDecorations)
                    row.Say("noDecorations", FontNotices.DecorationsOnRow());

                // Enable toggle
                var enableToggle = row.Toggle("EnableToggle");
                enableToggle.IsOn = fontInfo.Enabled;
                Pending.Track(enableToggle, () => FontFieldChanged(capturedFontName, (p, i) => p.enabled != i.enabled), "fonts");

                // RTL alignment (only when this translation involves right-to-left text): mirror the
                // component's alignment to follow the reading direction, or keep the game's own —
                // per font and shared with the translation, refinable per rule below.
                bool rtl = RtlControlsFor(capturedFontName);
                row.Host("RtlRow").Visible = rtl;
                if (rtl)
                {
                    var rtlToggle = row.Toggle("RtlMirrorToggle");
                    rtlToggle.IsOn = GetEffectiveFontSettings(capturedFontName).mirrorRtl;
                    Pending.Track(rtlToggle, () => FontFieldChanged(capturedFontName, (p, i) => p.mirrorRtl != i.mirrorRtl), "fonts");
                    _rtlToggles.Add(new KeyValuePair<string, ToggleHandle>(capturedFontName, rtlToggle));
                }

                at = Spent("card fill", at);
                row.Host("FallbackRow").Visible = fontInfo.SupportsFallback;
                // The hint for fonts that take no fallback
                row.Label("NoFallbackLabel").Visible = !fontInfo.SupportsFallback;
                if (fontInfo.SupportsFallback)
                    FillFallback(row, fontInfo, capturedFontName);
                at = Spent("fallback menu", at);

                // Size — the DELIBERATE size percent (fit/readability, e.g. a longer cross-script
                // translation vs the HUD). Orthogonal to the auto design-scale: the two combine
                // multiplicatively (Model B). 100% = native. Always active; it does NOT replace the
                // auto design-scale, it applies on top of it.
                var scaleSlider = row.Slider("Scale");
                scaleSlider.Value = Math.Min(2.0f, FontManager.GetFontSizePercent(capturedFontName));
                Pending.Track(scaleSlider, () => FontFieldChanged(capturedFontName, (p, i) => Math.Abs(p.sizePercent - i.sizePercent) > 0.001f), "fonts");
                ShowScaleButtons(row, capturedFontName);

                // Auto design-scale toggle — folds the font's native design-scale into the size as a
                // baseline (so an imported font matches the game's original size), on top of which the
                // slider % still applies. Default ON for freshly detected TMP fonts. HIDDEN for font
                // types where the design-scale has no meaning (UI.Text / non-TMP clone-atlas preserves
                // the game's metrics). Commits on Apply only (UX rule: no immediate application).
                bool designScale = FontManager.SupportsDesignScale(fontInfo.Type);
                row.Toggle("AutoScale").Visible = designScale;
                if (designScale)
                {
                    var autoToggle = row.Toggle("AutoScale");
                    autoToggle.IsOn = FontManager.GetFontSettings(capturedFontName)?.scale_auto ?? false;
                    Pending.Track(autoToggle, () => FontFieldChanged(capturedFontName, (p, i) => p.scaleAuto != i.scaleAuto), "fonts");
                }

                // The game's lines kept — this font's texts stay on the lines the game laid out,
                // whatever size or replacement they are drawn with (FontManager.HeadLines). Hidden
                // where it is not done: only TextMesh Pro takes its lines from the font.
                bool keptLines = FontManager.SupportsKeptLines(fontInfo.Type);
                row.Host("LinesRow").Visible = keptLines;
                if (keptLines)
                {
                    var linesToggle = row.Toggle("KeepLines");
                    linesToggle.IsOn = GetEffectiveFontSettings(capturedFontName).keepLines;
                    Pending.Track(linesToggle, () => FontFieldChanged(capturedFontName, (p, i) => p.keepLines != i.keepLines), "fonts");
                }
                Spent("card fill", at);
            }
            finally { _fillingRows = false; }
        }

        /// <summary>
        /// The fallback picker of one font: the game's fonts first, then the system's, then the
        /// custom ones — grouped by origin — with the configured fallback found among them.
        /// </summary>
        private void FillFallback(BuiltScreen row, FontDisplayInfo fontInfo, string capturedFontName)
        {
            // The same list wherever a font is chosen to draw text (FontOptions): the Options
            // window's fonts for the mod's own window take the legacy one.
            bool isTMPFont = FontManager.IsTmpType(fontInfo.Type);
            long at = SpentFrom;
            var options = FontOptions.For(fontInfo.Type == "TMP (alt)" ? FontOptionKind.AltTmp : isTMPFont ? FontOptionKind.Tmp : FontOptionKind.Legacy,
                                          _systemFonts);
            at = Spent("fallback: option list", at);

            var dropdown = row.Dropdown("Fallback");

            // Both states set: a reused card may have shown the other one.
            bool none = options.Count <= 1;
            dropdown.Handle.Visible = !none;
            row.Label("NoFontsLabel").Visible = none;
            if (none) return;

            // Determine initial value.
            // Matched against the options AS DISPLAYED but marker-insensitive: the same font
            // shows as "[Game] X" or "[Game] X (not loaded)" depending on what the game has
            // loaded right now, and a configured fallback must find its entry either way.
            // The selected value must BE one of the options, otherwise the list opens with
            // nothing highlighted and the user cannot see what is currently set.
            string initialValue = "(None)";
            if (!string.IsNullOrEmpty(fontInfo.FallbackFont))
            {
                string match = FontOptions.Find(options, fontInfo.FallbackFont)
                    // Migration: old JSON might have a game font name without [Game] prefix
                    ?? FontOptions.Find(options, AssetPacks.GameFontPrefix + fontInfo.FallbackFont);

                if (match == null)
                {
                    // 🔴 Said as the game uses it (FontReferences): an installed font this computer
                    // lacks is still served by a copy of it in the fonts folder — "incompatible"
                    // there would be untrue. TextMeshPro reads the copy itself; legacy text reads it
                    // when the engine is shown the fonts folder (FontFolderRedirect, from the start
                    // of the game — a copy added since through the pool, FontManager.LegacyReach).
                    string name = FontReferences.Name(fontInfo.FallbackFont);
                    var served = FontReferences.Serving(fontInfo.FallbackFont,
                        gameHas: FontManager.IsGameFont(name),
                        customHas: CustomFontLoader.CustomFonts.ContainsKey(name),
                        systemHas: AssetAvailability.IsSystemFontAvailable(name));

                    var copyReach = isTMPFont ? FontFolderRedirect.Reach.Now : FontManager.LegacyReach(name);
                    match = fontInfo.FallbackFont + (served != FontSource.Custom || copyReach == FontFolderRedirect.Reach.Never
                        ? FontManager.IncompatibleMarker
                        : copyReach == FontFolderRedirect.Reach.NextLaunch
                            ? FontManager.AfterRestartMarker
                            : FontManager.FromFontsFolderMarker);
                    options.Add(match);
                }

                initialValue = match;
            }

            at = Spent("fallback: current choice", at);
            dropdown.CategoryProvider = FontManager.GetFontOrigin;
            dropdown.SetOptions(options.ToArray());
            dropdown.SelectedValue = initialValue;
            Spent("fallback: menu filled", at);

            if (!_fallbackDropdowns.Contains(dropdown)) _fallbackDropdowns.Add(dropdown);
            Pending.Track(dropdown.Handle, () => FontFieldChanged(capturedFontName, (p, i) => p.fallback != i.fallback), "fonts");
        }

        /// <summary>
        /// Whether one setting of a font differs from what the panel opened with. A font that
        /// appeared after the opening (Refresh List) has no snapshot: what is stored for it now
        /// stands in, which is what "as it was" means for that font.
        /// </summary>
        private bool FontFieldChanged(string fontName,
            Func<(bool enabled, string fallback, float sizePercent, bool scaleAuto, bool mirrorRtl, bool keepLines),
                 (bool enabled, string fallback, float sizePercent, bool scaleAuto, bool mirrorRtl, bool keepLines), bool> differs)
        {
            if (!_pendingFontSettings.TryGetValue(fontName, out var pending)) return false;
            if (!_initialFontSettings.TryGetValue(fontName, out var initial))
            {
                var settings = FontManager.GetFontSettings(fontName);
                initial = (settings?.enabled ?? true, settings?.fallback, FontManager.GetFontSizePercent(fontName),
                           settings?.scale_auto ?? false,
                           !string.Equals(settings?.rtl_alignment, "keep", StringComparison.OrdinalIgnoreCase),
                           settings?.keep_lines ?? false);
            }
            return differs(pending, initial);
        }

        /// <summary>The size percent saved for a font: the snapshot taken at opening, else what is stored now.</summary>
        private float SavedFontSizePercent(string fontName) =>
            _initialFontSettings.TryGetValue(fontName, out var initial) ? initial.sizePercent : FontManager.GetFontSizePercent(fontName);

        /// <summary>Moves a font row's size slider without its move being taken as the user's.</summary>
        private void SetScaleSlider(BuiltScreen row, float sizePercent)
        {
            _fillingRows = true;
            try { row.Slider("Scale").Value = Math.Min(2.0f, sizePercent); }
            finally { _fillingRows = false; }
        }

        /// <summary>
        /// Undo when the size waiting differs from the saved one; 100% when the size shown is not
        /// already 100%. Neither shows when its verb could do nothing.
        /// </summary>
        private void ShowScaleButtons(BuiltScreen row, string fontName)
        {
            float shown = GetEffectiveFontSettings(fontName).sizePercent;
            row.Button("ScaleUndoBtn").Visible = Math.Abs(shown - SavedFontSizePercent(fontName)) > 0.001f;
            row.Button("ScaleDefaultBtn").Visible = Math.Abs(shown - 1f) > 0.001f;
        }

        /// <summary>
        /// Toggle font highlight: click to show, click again (or click another) to clear.
        /// </summary>
        private void ToggleFontHighlight(string fontName, ButtonHandle button)
        {
            if (_highlightedFontName == fontName)
            {
                // Same font clicked again - clear highlight
                TranslatorScanner.ClearHighlight();
                ResetHighlightButton();
            }
            else
            {
                // Different font or first click - highlight this one
                TranslatorScanner.ClearHighlight();
                ResetHighlightButton();

                TranslatorScanner.HighlightFont(fontName);
                _highlightedFontName = fontName;
                ShowAsHighlighted(button);
            }
        }

        /// <summary>The "?" of the font shown in game, dressed as active.</summary>
        private void ShowAsHighlighted(ButtonHandle button)
        {
            _highlightedButton = button;
            button.Text.Show("X");
            button.Text.Tone = Tone.Plain;
            button.Tone = ButtonTone.Primary;
        }

        /// <summary>
        /// After the rows are rebuilt: the font still shown in game gets its new row's "?" — or,
        /// when it is no longer in the list, is no longer shown.
        /// </summary>
        private void RebindHighlight()
        {
            if (_highlightedFontName == null) return;
            if (_identifyByFont.TryGetValue(_highlightedFontName, out var button) && button != null)
            {
                ShowAsHighlighted(button);
                return;
            }
            TranslatorScanner.ClearHighlight();
            _highlightedFontName = null;
        }

        /// <summary>
        /// Hovering a font's "?" shows that font in game in the preview colour, as a click would but
        /// without keeping it; leaving it puts back what is selected (or nothing). A click keeps
        /// working as before (ToggleFontHighlight). Polled from the tick, like the help zone:
        /// pointer events never reach the mod's controls on IL2CPP.
        /// </summary>
        public override void FollowFacts()
        {
            base.FollowFacts();
            string hovered = null;
            if (_tabBar?.SelectedName == "Fonts")
                foreach (var kv in _identifyByFont)
                    if (kv.Value != null && kv.Value.UnderPointer) { hovered = kv.Key; break; }
            if (hovered == _hoveredFontName) return;
            _hoveredFontName = hovered;

            if (hovered != null && hovered != _highlightedFontName)
                TranslatorScanner.HighlightFont(hovered, TranslatorScanner.PreviewColor);
            else if (_highlightedFontName != null)
                TranslatorScanner.HighlightFont(_highlightedFontName);
            else
                TranslatorScanner.ClearHighlight();
        }

        private void ResetHighlightButton()
        {
            if (_highlightedButton != null)
            {
                _highlightedButton.Text.Show("?");
                _highlightedButton.Text.Tone = Tone.Secondary;
                _highlightedButton.Tone = ButtonTone.Secondary;
            }
            _highlightedFontName = null;
            _highlightedButton = null;
            // Asked again on the next tick: a pointer still over a "?" shows that font as a preview.
            _hoveredFontName = null;
        }

        /// <summary>
        /// Resolve a font's current settings for change-tracking: pending edit if any, else the
        /// captured initial, else the live font state. Single source so each handler mutates one
        /// field and preserves the others (enabled, fallback, sizePercent, scaleAuto).
        /// </summary>
        private (bool enabled, string fallback, float sizePercent, bool scaleAuto, bool mirrorRtl, bool keepLines) GetEffectiveFontSettings(string fontName)
        {
            if (_pendingFontSettings.TryGetValue(fontName, out var pending))
                return pending;
            if (_initialFontSettings.TryGetValue(fontName, out var initial))
                return initial;
            var settings = FontManager.GetFontSettings(fontName);
            return (settings?.enabled ?? true, settings?.fallback,
                    FontManager.GetFontSizePercent(fontName),  // deliberate percent (not the effective)
                    settings?.scale_auto ?? false,
                    !string.Equals(settings?.rtl_alignment, "keep", StringComparison.OrdinalIgnoreCase),
                    settings?.keep_lines ?? false);
        }

        /// <summary>
        /// All / None: every listed font's box set the same way, as if each had been clicked —
        /// the box's own answer (OnFontRtlAlignChanged) is called for it, so nothing reaches the
        /// file before Apply.
        /// </summary>
        private void SetEveryRtlMirror(bool mirror)
        {
            // "Every font" means every font, not the cards built so far: a list still being built
            // is finished first.
            while (_fontsToBuild != null) BuildSomeFontRows();

            foreach (var entry in _rtlToggles)
            {
                if (entry.Value == null) continue;
                entry.Value.IsOn = mirror;
                OnFontRtlAlignChanged(entry.Key, mirror);
            }
        }

        private void OnFontRtlAlignChanged(string fontName, bool mirror)
        {
            var cur = GetEffectiveFontSettings(fontName);
            _pendingFontSettings[fontName] = (cur.enabled, cur.fallback, cur.sizePercent, cur.scaleAuto, mirror, cur.keepLines);
            UpdateApplyButtonText();
        }

        private void OnFontEnableChanged(string fontName, bool enabled)
        {
            var cur = GetEffectiveFontSettings(fontName);
            _pendingFontSettings[fontName] = (enabled, cur.fallback, cur.sizePercent, cur.scaleAuto, cur.mirrorRtl, cur.keepLines);

            if (_fontsStatus != null)
            {
                _fontsStatus.Show(enabled ? $"Translation enabled for {fontName}" : $"Translation disabled for {fontName}");
                _fontsStatus.Tone = Tone.Secondary;
            }

            UpdateApplyButtonText();
        }

        private void OnFontFallbackChanged(string fontName, string fallbackFont)
        {
            var cur = GetEffectiveFontSettings(fontName);
            _pendingFontSettings[fontName] = (cur.enabled, fallbackFont, cur.sizePercent, cur.scaleAuto, cur.mirrorRtl, cur.keepLines);

            if (_fontsStatus != null)
            {
                if (string.IsNullOrEmpty(fallbackFont))
                {
                    _fontsStatus.Show($"Fallback will be removed from {fontName}");
                }
                else
                {
                    _fontsStatus.Show($"Fallback '{fallbackFont}' will be applied to {fontName}");
                }
                _fontsStatus.Tone = Tone.Secondary;
            }

            UpdateApplyButtonText();
        }

        private void OnFontScaleChanged(string fontName, float sizePercent)
        {
            var cur = GetEffectiveFontSettings(fontName);
            // The slider is the deliberate size percent — orthogonal to the auto design-scale, so
            // scaleAuto is preserved (Model B: the two combine).
            _pendingFontSettings[fontName] = (cur.enabled, cur.fallback, sizePercent, cur.scaleAuto, cur.mirrorRtl, cur.keepLines);

            if (_fontsStatus != null)
            {
                int percent = (int)Math.Round(sizePercent * 100f);
                _fontsStatus.Show($"Font size {percent}% will be applied to {fontName}");
                _fontsStatus.Tone = Tone.Secondary;
            }

            UpdateApplyButtonText();
        }

        /// <summary>
        /// Toggle the auto design-scale for a font. Orthogonal to the size slider: it only folds the
        /// design-scale baseline in/out; the deliberate percent is preserved. Applied on Apply only.
        /// </summary>
        private void OnFontAutoScaleChanged(string fontName, bool scaleAuto)
        {
            var cur = GetEffectiveFontSettings(fontName);
            _pendingFontSettings[fontName] = (cur.enabled, cur.fallback, cur.sizePercent, scaleAuto, cur.mirrorRtl, cur.keepLines);

            if (_fontsStatus != null)
            {
                _fontsStatus.Show(scaleAuto
                    ? $"Auto native size enabled for {fontName}"
                    : $"Auto native size disabled for {fontName}");
                _fontsStatus.Tone = Tone.Secondary;
            }

            UpdateApplyButtonText();
        }

        /// <summary>
        /// Keep this font's texts on the game's lines, or let them take the lines of what draws
        /// them. Applied on Apply only.
        /// </summary>
        private void OnFontKeepLinesChanged(string fontName, bool keepLines)
        {
            var cur = GetEffectiveFontSettings(fontName);
            _pendingFontSettings[fontName] = (cur.enabled, cur.fallback, cur.sizePercent, cur.scaleAuto, cur.mirrorRtl, keepLines);

            if (_fontsStatus != null)
            {
                _fontsStatus.Show(keepLines
                    ? $"The game's lines will be kept for {fontName}"
                    : $"The game's lines will no longer be kept for {fontName}");
                _fontsStatus.Tone = Tone.Secondary;
            }

            UpdateApplyButtonText();
        }

        #endregion

        #region Images Tab

        private void RefreshImageReplacementsList()
        {
            if (_imagesList == null) return;
            _imagesList.Clear();

            var replacements = ImageReplacer.GetAll();
            if (replacements.Count == 0) return;

            foreach (var kvp in replacements)
            {
                var entry = kvp.Value;
                var spriteName = entry.SpriteName;
                bool isLoaded = ImageReplacer.IsReplacementLoaded(spriteName);
                bool fileExists = ImageReplacer.HasReplacementFile(spriteName);
                var capturedName = spriteName;

                var row = _screen.Instantiate("ImageRow", _imagesList.Rows, act => act == "remove" ? (Action)(() =>
                {
                    ImageReplacer.RemoveReplacement(capturedName);
                    TranslatorCore.SaveCache();
                    RefreshImageReplacementsList();
                    _imagesStatus.Show(Tr("Removed:") + $" {capturedName}");
                    _imagesStatus.Tone = Tone.Secondary;
                }) : null);

                row.Say("name", $"{spriteName} ({entry.OriginalWidth}x{entry.OriginalHeight})");

                // Status
                string statusText; Tone statusTone;
                if (isLoaded)
                {
                    statusText = "Replacement active";
                    statusTone = Tone.Success;
                }
                else if (fileExists)
                {
                    statusText = $"File ready: {entry.File} (click Load All)";
                    statusTone = Tone.Warning;
                }
                else
                {
                    statusText = "Edit the exported PNG, then Load All";
                    statusTone = Tone.Muted;
                }
                row.Say("status", statusText);
                row.Label("Status").Tone = statusTone;
            }

            _imagesList.Filled();
        }

        private void OnLoadAllReplacementsClicked()
        {
            // Force reload all (user may have edited PNGs on disk)
            int loaded = ImageReplacer.LoadAllReplacements(forceReload: true);
            int applied = ImageReplacer.ApplyToScene();
            RefreshImageReplacementsList();

            if (loaded > 0)
            {
                _imagesStatus.Say($"Loaded {loaded} replacement(s)");
                _imagesStatus.Tone = Tone.Success;
            }
            else
            {
                _imagesStatus.Say("No new replacements to load");
                _imagesStatus.Tone = Tone.Muted;
            }
        }

        #endregion

        #region Variables Tab

        /// <summary>
        /// 🔴 **The button is where the eye is**, so it is the button that says a scan is running
        /// — and the button that stops it. Reported 2026-09-19: the progress line went to
        /// VarsStatus, the LAST child of the card, below two lists and two spacers, while Scan
        /// sits at the top; somebody pressed Scan, saw nothing move where they were looking,
        /// concluded it had finished and closed the window mid-scan.
        ///
        /// ⚠ One button, two verbs, as the mod-update box already does ("Download" / "View
        /// Release"): the word follows what pressing it will actually do. It is not a second door
        /// to the same act — it is the same control, refusing to lie about its state.
        /// </summary>
        private void OnScanClicked()
        {
            if (_isScanning)
            {
                VariableManager.CancelScan();
                EndScanning("Scan cancelled", Tone.Secondary);
                return;
            }

            string value = _scanValueInput?.Text?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                _variablesStatus.Say("Enter a value to search for");
                _variablesStatus.Tone = Tone.Warning;
                return;
            }

            _isScanning = true;
            if (_scanBtn != null) _scanBtn.Label = "Cancel";
            _variablesStatus.Say("Scanning...");
            _variablesStatus.Tone = Tone.Secondary;
            // The scan spreads over frames and reports counts as it goes; the mark says it is
            // still going between two of those reports. Turned off by EndScanning — the one way
            // back to rest, whether the scan finished, failed or was called off.
            _variablesStatus.Waiting = true;

            // The bar sits under the Scan button, where the eye is when it was pressed; it moves
            // with each pass (the code, then the objects).
            if (_scanBar != null) { _scanBar.Value = 0f; _scanBar.Visible = true; }

            // Show results container
            _scanResultsList.Visible = true;

            // Clear previous results
            _scanResultsList.Clear();

            // 🔴 Spread over frames, not run in one go (2026-09-19). This used to call the scan
            // straight from here: the whole scene walked on the main thread, so the game froze —
            // and "Scanning..." above was never even drawn, because the frame never ended. The
            // scan now hands the frame back on a budget and reports as it goes.
            // No CancelScan here: the coroutine takes the next token as it starts, which calls off
            // whatever was running. Cancelling is for the window closing, where nothing replaces it.
            RunOverFrames(VariableManager.ScanForValue(
                value,
                (said, share) =>
                {
                    _variablesStatus.Say(said);
                    _variablesStatus.Tone = Tone.Secondary;
                    if (_scanBar != null) _scanBar.Value = share;
                },
                ShowScanResults));
        }

        /// <summary>The scan is done: its candidates, already sorted by the rule.</summary>
        private void ShowScanResults(System.Collections.Generic.List<VariableManager.VariableCandidate> candidates)
        {
            try
            {
                if (candidates.Count == 0)
                {
                    _variablesStatus.Say("No results found");
                    _variablesStatus.Tone = Tone.Warning;
                }
                else
                {
                    foreach (var candidate in candidates)
                    {
                        // Show the matched value: with partial matches (composed display
                        // strings like "seedA-seedB"), the path alone doesn't tell the
                        // user which piece of the text each candidate holds.
                        string valPreview = (candidate.CurrentValue ?? "").Replace("\r", " ").Replace("\n", " ");
                        if (valPreview.Length > 24) valPreview = valPreview.Substring(0, 24) + "...";
                        string display = $"{candidate.ClassName}.{candidate.FieldPath} = \"{valPreview}\"";
                        if (candidate.IsStatic) display += " (static)";

                        var capturedCandidate = candidate;
                        var row = _screen.Instantiate("ScanCandidate", _scanResultsList.Rows, act => act == "add" ? (Action)(() =>
                        {
                            // Prompt for a name — use the field name as default
                            string varName = capturedCandidate.FieldPath.Split('.').Last();
                            VariableManager.AddVariable(varName, capturedCandidate.ClassName, capturedCandidate.FieldPath);
                            TranslatorCore.SaveCache();
                            RefreshVariablesList();
                            _variablesStatus.Show($"Added: {varName} ({capturedCandidate.ClassName}.{capturedCandidate.FieldPath})");
                            _variablesStatus.Tone = Tone.Success;
                        }) : null);
                        row.Say("label", display);
                    }

                    _scanResultsList.Filled(anotherSubject: true);

                    _variablesStatus.Say($"Found {candidates.Count} candidate(s). Click + to add.");
                    _variablesStatus.Tone = Tone.Success;
                }
            }
            catch (Exception ex)
            {
                _variablesStatus.Show($"Scan error: {ex.Message}");
                _variablesStatus.Tone = Tone.Error;
            }

            EndScanning(null, Tone.Secondary);
        }

        /// <summary>Back to rest: the button offers Scan again, and a new one may start.</summary>
        private void EndScanning(string said, Tone tone)
        {
            _isScanning = false;
            if (_scanBtn != null) _scanBtn.Label = "Scan";
            // Before the early return below: a scan that ends with nothing to say still ends.
            _variablesStatus.Waiting = false;
            if (_scanBar != null) _scanBar.Visible = false;
            if (said == null) return;
            _variablesStatus.Say(said);
            _variablesStatus.Tone = tone;
        }

        private void RefreshVariablesList()
        {
            if (_variablesList == null) return;
            _variablesList.Clear();

            var definitions = VariableManager.Definitions;
            if (definitions.Count == 0) return;

            // Refresh values
            VariableManager.RefreshValues();

            for (int i = 0; i < definitions.Count; i++)
            {
                var def = definitions[i];
                int stableId = def.Id;
                string currentVal = VariableManager.GetValue(stableId);

                int capturedId = stableId;
                var row = _screen.Instantiate("VariableRow", _variablesList.Rows, act => act == "remove" ? (Action)(() =>
                {
                    VariableManager.RemoveVariable(capturedId);
                    TranslatorCore.SaveCache();
                    RefreshVariablesList();
                    _variablesStatus.Say("Variable removed");
                    _variablesStatus.Tone = Tone.Secondary;
                }) : null);

                row.Say("name", $"[!STR*{stableId}] {def.Name}");

                string pathStr = $"{def.ClassName}.{def.FieldPath}";
                string valStr = currentVal != null ? $" = \"{currentVal}\"" : " = (not resolved)";
                row.Say("detail", pathStr + valStr);
                row.Label("Detail").Tone = currentVal != null ? Tone.Secondary : Tone.Warning;
            }

            _variablesList.Filled();
        }

        #endregion

        #region Panel Lifecycle

        protected override bool IsWindowSection => true;
        protected override bool GivesSectionDefaultSize => true;
        public override int PendingChanges => CountPendingChanges();

        public override void SetActive(bool active)
        {
            bool wasActive = Enabled;
            bool opening = active && !wasActive;
            if (opening) StartOpenTiming();
            base.SetActive(active);
            if (opening)
            {
                Lap("show");
                // Back from another section of the one window: what was chosen and not applied stays.
                if (KeepsHeldChoices) RefreshFacts();
                else LoadCurrentState();
                // What the cards' Extract answers may have changed while the window was closed.
                RecheckExtract();

                // The seams between the Failures tab's areas go back to the rule's division: a
                // window opened again is opened afresh.
                _failShares.ResetHandles();

                // Keeps the window from resizing when the visitor switches tabs — both rows of
                // them, since the font settings carry their own
                KeepPanelHeightAcrossTabs(_tabBar);
                KeepPanelHeightAcrossTabs(_fontsSubTabBar);
                Lap("tabs");
            }
            else if (!active && wasActive)
            {
                // Clear font highlight when closing the panel
                TranslatorScanner.ClearHighlight();
                ResetHighlightButton();

                // A variable scan now spreads over frames, so closing the window while one runs
                // would leave it crawling over a scene nobody is watching — and would leave the
                // guard latched, since the flag is cleared where the results arrive.
                VariableManager.CancelScan();
                EndScanning(null, Tone.Secondary);
            }
        }

        public override void Update()
        {
            base.Update();
            ReportOpenTiming();
            BuildSomeFontRows();
            ShowExtractChanges();

            // Poll state changes to update Apply button text (IL2CPP-safe, no AddListener)
            if (Enabled)
            {
                UpdateApplyButtonText();
            }
        }

        /// <summary>
        /// Reloads UI state from current config (debug toggles mainly).
        /// Called externally when a hotkey flips the config flag, so the panel stays in sync.
        /// Also resets the dirty-tracking snapshot (the hotkey already saved the config).
        /// </summary>
        /// <summary>
        /// Rebuild everything this panel shows, because the translation under it has been replaced.
        ///
        /// 🔴 **Each list is otherwise built when ITS tab is opened, and never again.** So a
        /// download, a merge or a backup put back left whatever was on screen describing a file
        /// that is no longer there — and the lists are the fonts, the font rules, the exclusions,
        /// the images and the variables, which is to say everything a translation carries besides
        /// its lines.
        ///
        /// ⚠ Seen on a real install (2026-09-08): a Chinese→English translation restored over a
        /// Chinese→French one. The game was right — the log says the image was taken back off the
        /// scene — and the Images tab went on listing it, because nobody had told the panel.
        ///
        /// 🔴 **And every answer not yet applied is dropped with the file it was made on** (user,
        /// 2026-10-02: « si l'utilisateur change de traduction et qu'il a pas validé c'est qu'il en
        /// veut plus. les règles d'override et de fonts voyagent avec la traduction avec laquelle
        /// elles ont été faites »). Only the lists were redrawn before: the pending rules and the
        /// snapshots they are compared to still described the previous file, so the Overrides tab
        /// listed its rules — and an Apply would have written them into the new one.
        ///
        /// ⚠ Not on <see cref="TranslationReload.LinesOnly"/>: a browser edit or the Main's lines
        /// merged in leave the settings as they were, and a live edit session reloads at every
        /// save — dropping the answers there would erase them while the person is still choosing.
        /// </summary>
        public void RefreshFromTranslation(TranslationReload what)
        {
            if (what == TranslationReload.Replaced)
            {
                LoadCurrentState();
            }
            else
            {
                RefreshFromConfig();
                RefreshFontsList();
                RefreshFontOverridesList();
                RefreshExclusionsList();
            }
            RefreshImageReplacementsList();
            RefreshVariablesList();
        }

        public void RefreshFromConfig()
        {
            if (_enableFontReplacementToggle != null)
                _enableFontReplacementToggle.IsOn = TranslatorCore.Config.enable_font_replacement;
            if (_enableImageReplacementToggle != null)
                _enableImageReplacementToggle.IsOn = TranslatorCore.Config.enable_image_replacement;

            UpdateApplyButtonText();
        }

        private void OnEnableFontReplacementChanged()
        {
            // Just notify the Apply button — actual application happens on Apply.
            UpdateApplyButtonText();
        }

        private void OnEnableImageReplacementChanged()
        {
            UpdateApplyButtonText();
        }

        /// <summary>
        /// Where opening this window goes, under Debug logging: one line per opening, each step's
        /// milliseconds, and the frame after — where Unity lays out and draws what was built.
        /// An opening was measured at 450-800 ms only from the gap between two log lines
        /// (2026-10-09), which says how long, never where.
        /// </summary>
        private readonly System.Diagnostics.Stopwatch _openWatch = new System.Diagnostics.Stopwatch();
        private List<string> _openLaps;
        private long _lastLapMs;
        private int _openFrame;

        private void StartOpenTiming()
        {
            if (!TranslatorCore.DebugMode) { _openLaps = null; return; }
            _openLaps = new List<string>();
            _openSpent.Clear();
            _lastLapMs = 0;
            _openFrame = TranslatorUIManager.Frame;
            _openWatch.Reset();
            _openWatch.Start();
        }

        /// <summary>
        /// Time spent in a step that repeats — one per font card — added up for the opening's line.
        /// Returns the moment to measure the next one from; nothing is kept while not timing.
        /// </summary>
        private readonly Dictionary<string, long> _openSpent = new Dictionary<string, long>(StringComparer.Ordinal);

        private long Spent(string step, long since)
        {
            if (_openLaps == null) return 0;
            long now = _openWatch.ElapsedTicks;
            _openSpent.TryGetValue(step, out var sum);
            _openSpent[step] = sum + (now - since);
            return now;
        }

        private long SpentFrom => _openLaps != null ? _openWatch.ElapsedTicks : 0;

        private void Lap(string step)
        {
            if (_openLaps == null) return;
            long now = _openWatch.ElapsedMilliseconds;
            _openLaps.Add($"{step} {now - _lastLapMs}");
            _lastLapMs = now;
        }

        /// <summary>
        /// The first Update of a LATER frame than the opening's: what that frame cost — layout and
        /// drawing of everything just built — said with the steps. An Update of the same frame
        /// would close the count before Unity has laid anything out.
        /// </summary>
        private void ReportOpenTiming()
        {
            if (_openLaps == null || TranslatorUIManager.Frame <= _openFrame) return;
            Lap("until next frame");
            var inside = new List<string>();
            foreach (var kv in _openSpent)
                inside.Add($"{kv.Key} {kv.Value * 1000 / System.Diagnostics.Stopwatch.Frequency}");
            TranslatorCore.LogDebug($"[TranslationParametersPanel] opened in {_openWatch.ElapsedMilliseconds} ms: "
                                    + string.Join(", ", _openLaps.ToArray()) + " (ms each)"
                                    + (inside.Count > 0 ? " | of which, added up: " + string.Join(", ", inside.ToArray()) : ""));
            _openLaps = null;
            _openWatch.Stop();
        }

        private void LoadCurrentState()
        {
            // A pack added and not applied does not survive the window closing — like every other
            // answer here.
            ForgetPacks();

            // The Export card's System fonts choice made again (never remembered), and the last
            // export's outcome gone with the window it belonged to.
            _exportIncludeSystem = false;
            _lastExport = null;
            if (_exportShowBtn != null) _exportShowBtn.Visible = false;

            // Debug toggles
            if (_enableFontReplacementToggle != null)
                _enableFontReplacementToggle.IsOn = TranslatorCore.Config.enable_font_replacement;
            if (_enableImageReplacementToggle != null)
                _enableImageReplacementToggle.IsOn = TranslatorCore.Config.enable_image_replacement;
            _pendingAtlasSize = TranslatorCore.Config.max_font_atlas_size;

            // ⚠ Every pending answer is dropped and every snapshot taken BEFORE a list is built: a
            // row reads its value from the pending answer, else from the snapshot. Built first, the
            // fonts list showed the previous snapshot — the previous FILE's settings, when the
            // translation had been replaced since (RefreshFromTranslation).
            _initialFontSettings.Clear();
            _pendingFontSettings.Clear();
            _pendingExclusionAdds.Clear();
            _pendingExclusionRemoves.Clear();

            // A removal not applied does not survive the window closing.
            _pendingHeadForgets.Clear();

            // Capture initial font overrides for change tracking
            InitPendingFontOverrides();

            RefreshFacts();

            // Every pending answer was just dropped: so are the lines that announced them.
            WithdrawAwaitingApply();

            UpdateApplyButtonText();
        }

        /// <summary>
        /// What the game holds, read again, and every list built from it — the answers waiting
        /// for Apply left as they are: a row shows its pending answer, else what the game holds.
        /// The second half of an opening (LoadCurrentState), and the whole of a return to this
        /// section of the one window while answers wait (2026-10-15: the lists stayed as the
        /// previous visit left them — a font detected since, a pack dropped in the folder).
        /// </summary>
        private void RefreshFacts()
        {
            // The packs folder is read again: a file may have been dropped in meanwhile.
            RefreshPacksFolder();
            Lap("packs");
            RefreshExport();
            Lap("export");

            // The snapshot of a font is taken the first time it is seen, and kept: a font already
            // snapshotted may carry a pending answer, which is compared against that snapshot.
            List<FontDisplayInfo> detected = null;
            try
            {
                detected = FontManager.GetDetectedFontsInfo();
                foreach (var fontInfo in detected)
                {
                    if (_initialFontSettings.ContainsKey(fontInfo.Name)) continue;
                    var settings = FontManager.GetFontSettings(fontInfo.Name);
                    var enabled = settings?.enabled ?? true;
                    var fallback = settings?.fallback;
                    var sizePercent = FontManager.GetFontSizePercent(fontInfo.Name);  // deliberate percent
                    var scaleAuto = settings?.scale_auto ?? false;
                    var mirrorRtl = !string.Equals(settings?.rtl_alignment, "keep", StringComparison.OrdinalIgnoreCase);
                    _initialFontSettings[fontInfo.Name] = (enabled, fallback, sizePercent, scaleAuto, mirrorRtl, settings?.keep_lines ?? false);
                }
            }
            catch (Exception ex) { TranslatorCore.LogWarning($"[TranslationParametersPanel] Font settings capture failed: {ex.Message}"); }
            Lap("font settings");

            // The exclusions as the game holds them; the additions and removals waiting are kept apart.
            _initialExclusions.Clear();
            foreach (var pattern in TranslatorCore.UserExclusions)
            {
                _initialExclusions.Add(pattern);
            }

            RefreshHeldList();
            Lap("held");

            try { RefreshExclusionsList(); }
            catch (Exception ex) { TranslatorCore.LogWarning($"[TranslationParametersPanel] RefreshExclusionsList failed: {ex.Message}"); }
            Lap("exclusions");

            // Opening the panel is the other moment a fresh ranking is expected.
            InvalidateFontOrder();
            try { RefreshFontsList(detected); }
            catch (Exception ex) { TranslatorCore.LogWarning($"[TranslationParametersPanel] RefreshFontsList failed: {ex.Message}"); }
            Lap("fonts list");

            try { RefreshFontOverridesList(); }
            catch (Exception ex) { TranslatorCore.LogWarning($"[TranslationParametersPanel] RefreshFontOverridesList failed: {ex.Message}"); }
            Lap("override rules");

            UpdateApplyButtonText();
        }

        #endregion

        #region Apply / Change Tracking

        private void OnApplyClicked()
        {
            int changes = CountPendingChanges();
            if (changes > 0)
            {
                ApplySettings();
            }
            else
            {
                // No changes - just close (the window: another section may hold some)
                Intents.LeaveWindow(this, () => SetActive(false), ownDiscarded: true);
            }
        }

        private void ApplySettings()
        {
            TranslatorCore.LogInfo("[TranslationParametersPanel] Applying settings...");
            try
            {
                // Apply pending font changes
                if (_pendingFontSettings.Count > 0)
                    TranslatorCore.SetMetadataDirty();
                foreach (var kvp in _pendingFontSettings)
                {
                    string fontName = kvp.Key;
                    var pending = kvp.Value;

                    // 🔴 **settleNow: false — the global pass and the save happen ONCE, below.**
                    // Each of these three used to run a full ForceRefreshAllText and rewrite the
                    // whole translations.json, so changing K fonts cost K+1 of each while this
                    // method then did both again. What stays per font is RefreshForFont, inside
                    // the door: the global pass cannot re-apply a font on an already-translated
                    // component (issue #21).
                    //
                    // enabled/fallback always applied (does not touch size_percent/scale_auto).
                    FontManager.UpdateFontSettings(fontName, pending.enabled, pending.fallback,
                                                   settleNow: false);

                    // Auto design-scale toggle (orthogonal to the deliberate percent). SetFontAutoScale
                    // recompensates the shadow in place (no revert/re-scan).
                    bool initialAuto = _initialFontSettings.TryGetValue(fontName, out var init0) && init0.scaleAuto;
                    if (pending.scaleAuto != initialAuto)
                        FontManager.SetFontAutoScale(fontName, pending.scaleAuto, settleNow: false);

                    // The game's lines kept or not — pushed only when it moved.
                    bool initialLines = _initialFontSettings.TryGetValue(fontName, out var init2) && init2.keepLines;
                    if (pending.keepLines != initialLines)
                        FontManager.SetFontKeepLines(fontName, pending.keepLines, settleNow: false);

                    // Deliberate size percent — pushed only when the slider actually moved (editing
                    // only fallback/enabled must not touch the size). UpdateFontScale also recompensates
                    // the shadow in place.
                    if (Math.Abs(pending.sizePercent - FontManager.GetFontSizePercent(fontName)) > 0.001f)
                        FontManager.UpdateFontScale(fontName, pending.sizePercent, settleNow: false);

                    // RTL alignment choice — pushed only when it moved; null is the default
                    // (mirror), "keep" the deliberate opt-out, both shared with the translation.
                    bool initialMirror = !_initialFontSettings.TryGetValue(fontName, out var init1)
                                         || init1.mirrorRtl;
                    if (pending.mirrorRtl != initialMirror)
                        FontManager.SetFontRtlAlignment(fontName, pending.mirrorRtl ? null : "keep");
                }

                // Apply pending exclusion changes
                foreach (var pattern in _pendingExclusionAdds)
                {
                    TranslatorCore.AddExclusion(pattern);
                }
                foreach (var pattern in _pendingExclusionRemoves)
                {
                    TranslatorCore.RemoveExclusion(pattern);
                }

                // Held texts the person removed: sent again from their element next time.
                var forgets = new List<string>(_pendingHeadForgets);
                _pendingHeadForgets.Clear();
                foreach (var id in forgets)
                {
                    int cut = id.IndexOf('\u0001');
                    TranslatorCore.Router.ForgetHead(id.Substring(0, cut), id.Substring(cut + 1));
                }

                // Apply font overrides
                bool fontOverridesChanged = HasFontOverrideChanges();
                if (fontOverridesChanged)
                {
                    TranslatorCore.SetFontOverrides(KeptFontOverrides());
                }

                // Apply behavior settings
                if (_typewritingDetectionToggle != null)
                    TranslatorCore.TypewritingDetection = _typewritingDetectionToggle.IsOn;
                if (_concatDetectionToggle != null)
                    TranslatorCore.ConcatDetection = _concatDetectionToggle.IsOn;
                if (_originalTextToggle != null)
                    TranslatorCore.SetReturnOriginalText(_originalTextToggle.IsOn);

                // Apply debug toggles — only act when the value actually changed, to avoid
                // unnecessarily restoring/applying when the user didn't touch these.
                if (_enableFontReplacementToggle != null)
                {
                    bool fontEnabled = _enableFontReplacementToggle.IsOn;
                    if (fontEnabled != TranslatorCore.Config.enable_font_replacement)
                    {
                        TranslatorCore.Config.enable_font_replacement = fontEnabled;
                        if (!fontEnabled)
                            FontManager.RestoreAllOriginalFonts();
                    }
                }

                if (_enableImageReplacementToggle != null)
                {
                    bool imgEnabled = _enableImageReplacementToggle.IsOn;
                    if (imgEnabled != TranslatorCore.Config.enable_image_replacement)
                    {
                        TranslatorCore.Config.enable_image_replacement = imgEnabled;
                        if (imgEnabled)
                            ImageReplacer.ApplyToScene();
                        else
                            ImageReplacer.RestoreAllOriginalImages();
                    }
                }

                // Apply font render quality (sharpness). If it changed, rebuild replacement fonts
                // at the new resolution: revert components + drop derived assets + invalidate the
                // source atlas — the ForceRefreshAllText below then re-applies, which re-rasterizes
                // via the .gen budget check. Reuses the proven toggle-off/on paths to stay clear of
                // the fragile font-application timing (issue #21).
                if (_fontAtlasSizeDropdown != null && _pendingAtlasSize != TranslatorCore.Config.max_font_atlas_size)
                {
                    TranslatorCore.Config.max_font_atlas_size = _pendingAtlasSize;
                    try
                    {
                        FontManager.RestoreAllOriginalFonts();
                        FontManager.ClearCreatedFontAssets();
                        CustomFontLoader.InvalidateLoadedFonts();
                    }
                    catch (Exception ex)
                    {
                        TranslatorCore.LogWarning($"[TranslationParametersPanel] Font sharpness rebuild failed: {ex.Message}");
                    }
                }

                // Asset packs: their image settings must be in memory before the translation is saved
                // just below, so they land in the file with the rest.
                ApplyPacks();

                TranslatorCore.SaveConfig();

                // 🔴 Off the interface thread: this serialises the WHOLE translation — seconds on
                // a large file — and nothing below reads it back from disk. The snapshot is taken
                // now, so what lands is what was just applied; only the writing is deferred, and
                // an act that needs the file on disk (upload, merge, fork) still calls SaveCache.
                TranslatorCore.SaveCacheInBackground(); // saves _settings to translations.json

                // Force refresh all text to apply new settings (fonts, translations, overrides)
                // This re-triggers ProcessTextPatchPrefix for all components, which:
                // - Re-evaluates font override patterns (FontManager.ApplyRuleScale)
                // - Re-applies font scale via ApplyFontScale (uses per-component overrides)
                // reapplyAllScales: discrete Apply — re-derive size for components the game doesn't
                // re-trigger so a changed scale/enable/override lands everywhere (issue #21).
                // ⚠ Spread over frames, like the Options Apply: same pass, same components, the
                // tick's budget. See TranslatorScanner.SpreadRefreshAllText.
                TranslatorScanner.SpreadRefreshAllText(reapplyAllScales: true, rulesChanged: fontOverridesChanged);

                // Update initial font settings
                _initialFontSettings.Clear();
                foreach (var fontInfo in FontManager.GetDetectedFontsInfo())
                {
                    var settings = FontManager.GetFontSettings(fontInfo.Name);
                    _initialFontSettings[fontInfo.Name] = (settings?.enabled ?? true, settings?.fallback, FontManager.GetFontSizePercent(fontInfo.Name), settings?.scale_auto ?? false,
                        !string.Equals(settings?.rtl_alignment, "keep", StringComparison.OrdinalIgnoreCase), settings?.keep_lines ?? false);
                }
                _pendingFontSettings.Clear();

                // Update initial exclusions
                _initialExclusions.Clear();
                foreach (var pattern in TranslatorCore.UserExclusions)
                {
                    _initialExclusions.Add(pattern);
                }
                _pendingExclusionAdds.Clear();
                _pendingExclusionRemoves.Clear();

                // Update initial font overrides
                InitPendingFontOverrides();

                // Refresh lists to show applied state
                RefreshFontsList();
                RefreshExclusionsList();
                RefreshFontOverridesList();

                // Nothing waits for Apply any more: the lines that said something did are withdrawn.
                WithdrawAwaitingApply();

                // What an export carries follows what was just applied (fonts, rules, images).
                RefreshExport();

                // The mod's window may draw the game's text with a game font object a fallback just
                // pointed elsewhere (GameTextFonts): its fonts are looked at again.
                GameTextFonts.PutAll();

                UpdateApplyButtonText();

                TranslatorCore.LogInfo("[TranslationParametersPanel] Settings applied successfully");
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"[TranslationParametersPanel] Failed to apply settings: {e.Message}");
            }
        }

        /// <summary>
        /// Counts how many settings differ from their initial values.
        /// </summary>
        /// <summary>
        /// How many things Apply will act on — counted AND marked in one pass, from what the
        /// fields and the list rows registered (see PendingMarks).
        /// </summary>
        private int CountPendingChanges() => Pending.Refresh();

        /// <summary>
        /// Updates the Apply button text based on pending changes count.
        /// Shows "Apply (x)" when there are changes, "Close" when there are none.
        /// </summary>
        private bool HasFontOverrideChanges()
        {
            if (_removedFontOverrides.Count > 0)
                return true;
            if (_pendingFontOverrides.Count != _initialFontOverrides.Count)
                return true;

            for (int i = 0; i < _pendingFontOverrides.Count; i++)
            {
                var p = _pendingFontOverrides[i];
                var o = _initialFontOverrides[i];
                if (p.match != o.match ||
                    p.replacement != o.replacement ||
                    Math.Abs(p.size_multiplier - o.size_multiplier) > 0.001f ||
                    p.enabled != o.enabled ||
                    !string.Equals(p.rtl_alignment, o.rtl_alignment, StringComparison.OrdinalIgnoreCase) ||
                    p.comment != o.comment)
                    return true;
            }
            return false;
        }

        private void UpdateApplyButtonText()
        {
            if (_applyBtn == null) return;

            int changes = CountPendingChanges();
            // Translated at set-time (cache/placeholder-aware) — no race with the async pipeline.
            _applyBtn.Label = changes > 0 ? $"Apply ({changes})" : "Close";

            // Same rule as the Options screen: Cancel only against Apply. With nothing pending it
            // and "Close" are the same act, side by side.
            if (_cancelBtn != null) _cancelBtn.Visible = changes > 0;
        }

        #endregion
    }
}
