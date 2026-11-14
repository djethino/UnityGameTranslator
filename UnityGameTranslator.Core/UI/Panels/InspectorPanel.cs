using System;
using System.Collections.Generic;
using UniverseLib.UI;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.UI;
using UnityGameTranslator.Core.UI.Components;

namespace UnityGameTranslator.Core.UI.Panels
{
    /// <summary>
    /// Inspector mode: determines behavior for exclusion or bitmap replacement.
    /// </summary>
    public enum InspectorMode
    {
        Exclusion,
        BitmapReplace,
        FontOverride,
        TextEdit
    }

    /// <summary>
    /// Inspector panel for visually selecting UI elements.
    /// Dual mode: Exclusion (select text to exclude) or BitmapReplace (select images to replace).
    /// DevTools-style: hover preview with highlight overlay, click to select.
    ///
    /// ⚠ Migrated to the UI vocabulary 2026-09-08 (see
    /// analyse/inventaire-couches/brief-migration-panneau.md): everything that actually touches
    /// Unity — the reflection-based IL2CPP-safe raycast, the highlight overlay, camera picking —
    /// moved to <see cref="InspectorPicker"/>. This class keeps only what a panel is for: buttons,
    /// labels, the text-edit list, and the per-mode decisions.
    /// </summary>
    public class InspectorPanel : TranslatorPanelBase
    {
        /// <summary>The screen as a document — common/spec/screens/inspector.json — read once; the base's constructor reads the sizes below through it.</summary>
        private static readonly ScreenDocument Doc = ScreenDocument.FromEmbedded("inspector");

        /// <summary>What the builder made of the document: every piece by name.</summary>
        private BuiltScreen _screen;

        // ⚠ The name is the key the window's position is remembered under, and each mode keeps
        // its own: a rule, not a shape, so it stays here. The document names the ordinary one.
        public override string Name => _currentMode == InspectorMode.BitmapReplace ? "Image Inspector"
            : _currentMode == InspectorMode.FontOverride ? "Font Override Inspector"
            : Doc.Name;
        public override int MinWidth => Doc.MinWidth;
        /// <summary>
        /// The document's floor, or — while texts are listed — what the laid-out screen comes to
        /// with the list at its least (BodySized): smaller than that, the body would wrap a
        /// scrollbar around the camera, hover and selection blocks, which must stay in sight.
        /// </summary>
        public override int MinHeight => Math.Max(Doc.MinHeight, _floor);

        /// <summary>
        /// Never taller than everything shown — every text field showing all it holds — nor than
        /// the screen; before texts are listed, the base's measure of the content.
        /// </summary>
        public override int MaxHeight => _ceiling > 0 ? Math.Min(Math.Max(_ceiling, MinHeight), TallestOnCanvas) : base.MaxHeight;

        /// <summary>
        /// What the window opens at: the body with the list and its fields showing everything
        /// (user, 2026-10-09: « le panel devrait s'adapter à la hauteur en fonction de son
        /// contenu »). The base then opens it at that, or at what the screen allows.
        /// </summary>
        protected override float ContentHeightFloor => _bodyShares.ContentWhole(BodyContentHeight);
        public override int PanelWidth => Doc.Width;
        public override int PanelHeight => Doc.Height;

        // TextEdit mode contains a scrollable list of child texts that benefits from extra
        // vertical room when the user enlarges the panel.
        protected override bool HasFlexibleContent => true;

        // The in-game half of the inspector — see its own class summary.
        private readonly InspectorPicker _picker;

        // Mode
        private InspectorMode _currentMode = InspectorMode.Exclusion;

        // UI elements — shared
        private LabelHandle _hoveredPathLabel;
        private LabelHandle _selectedPathLabel;
        // What the hovered / selected thing says under its path: the game's text, then what is on
        // screen when it differs (user, 2026-10-22: « on devrait voir le texte pour être sûr qu'on a
        // bien pris le bon élément »).
        private LabelHandle _hoveredTextLabel;
        private LabelHandle _hoveredShownLabel;
        private LabelHandle _selectedTextLabel;
        private LabelHandle _selectedShownLabel;
        private LabelHandle _statusLabel;
        private ButtonHandle _cancelBtn;
        private ButtonHandle _parentBtn;
        private LabelHandle _titleLabel;
        private Components.HelpZone _helpZone;

        // UI elements — Exclusion mode
        private ButtonHandle _excludeThisBtn;
        private ButtonHandle _excludePatternBtn;
        private Host _exclusionActionsRow;

        // UI elements — FontOverride mode
        private ButtonHandle _addOverrideBtn;
        private Host _fontOverrideActionsRow;

        // UI elements — BitmapReplace mode
        private ButtonHandle _exportOriginalBtn;
        private ButtonHandle _markReplaceBtn;
        private Host _imageActionsRow;
        private ImageHandle _imagePreview;
        private Host _slotStrip;
        private LabelHandle _spriteInfoLabel;

        // UI elements — TextEdit mode
        private Host _textEditRow;
        private ScrollList _textEditList;
        private LabelHandle _textEditCountLabel;
        // Under the texts found: what their fonts — or this window's — draw wrongly, and the way out
        // (user, 2026-10-01: the corner notice is less visible than this, where the texts are).
        private LabelHandle _textFontNoticeLabel;
        private readonly List<long> _textEditIds = new List<long>();

        /// <summary>
        /// The least the text list is shown in, written once in the document. Under it the list
        /// scrolls rather than shrinks; above it, it takes what the body leaves (BodySized).
        /// </summary>
        private static int TextEditListMinHeight => Doc.Nodes["TextEditScroll"].Int("minHeight") ?? 0;

        /// <summary>
        /// Rows waiting for an AI retranslation. The answer arrives seconds later, on the worker
        /// thread, long after the click — without this the row would stay on "Queued for AI..."
        /// forever, which is exactly what "the button does nothing" looked like.
        /// A list, not a dictionary: the same text can be shown by several components at once.
        /// </summary>
        private readonly List<TextEditRowState> _pendingRetranslateRows = new List<TextEditRowState>();
        // The rows drawn, so that a term changed can reach the sentences that cite it
        private readonly List<TextEditRowState> _rowStates = new List<TextEditRowState>();
        /// <summary>
        /// The keys THIS panel asked about. The end of a retranslation is announced to everyone
        /// who listens — the Failures tab asks too — so an answer with no row here is only "lost"
        /// when this panel was the one waiting for it. Without this, every answer the Failures tab
        /// received was logged as discarded.
        /// </summary>
        private readonly HashSet<string> _askedKeys = new HashSet<string>();

        /// <summary>
        /// One editable line of the in-game text editor, whole. Its handlers, the answer that
        /// comes back from another thread seconds later, and the button/preview refresh all read
        /// from this — passing the pieces around one by one is how one of them gets forgotten.
        /// </summary>
        private sealed class TextEditRowState
        {
            public string Key;
            public object Component;
            // Live values of the [!v*N] placeholders as displayed when the row was built: what is
            // stored and edited carries placeholders, what the game draws carries numbers.
            public Dictionary<int, string> LiveNumbers;

            public FieldHandle Input;
            public FieldHandle SourceField;
            /// <summary>
            /// The tag's coloured square and the letter on it — what the website has always drawn
            /// and this panel wrote as `[H] ` in front of the key, in the same grey as the key.
            /// Kept on the row because four different gestures rewrite it: saving, retranslating,
            /// reverting, and the periodic refresh.
            /// </summary>
            public TagChipHandle TagChip;
            public LabelHandle PreviewLabel;
            public ButtonHandle SaveBtn;
            public ButtonHandle RetranslateBtn;
            public ButtonHandle RevertBtn;

            /// <summary>
            /// The question the last Save came back with, and the edit to keep with it (the words typed and every answer already
            /// given): both null while nothing is asked. A change of the words abandons them — the question was about other words.
            /// </summary>
            public EditQuestion? Asked;
            public LineEdit? Kept;

            /// <summary>
            /// The conversation of a sentence that cites a term (null for every line of a file of the format 1): the words typed, the
            /// links, the question. Opened with the row and again after each write; the field's text is told to it at every change.
            /// </summary>
            public LineEdit? Edit;
            /// <summary>The passage whose pill was pressed (the term zone shows its term, Unlink acts on it); -1 when none.</summary>
            public int Selected = -1;
            /// <summary>The place proposed whose pill was pressed (<c>Link to term</c> acts on it); -1 when none.</summary>
            public int SelectedPlace = -1;
            public List<EditorPlace> Places = new List<EditorPlace>();
            public List<EditorPill> Pills = new List<EditorPill>();
            public Host LinksPreviewRow, PillsHost, LinkActionsRow;
            public LabelHandle LinksPreviewLabel;
            public ButtonHandle LinkBtn, UnlinkBtn, NewTermBtn;
            public string KeptTag;
            /// <summary>
            /// What the field held when it last equalled the file (at the row's opening, after each write): an untouched field is one that still
            /// holds it, and takes the new words of a term that changed (<see cref="TermApplied"/>); a field typed in keeps its text.
            /// </summary>
            public string LastShown;
            public Host QuestionRow;
            public LabelHandle QuestionLabel;
            public ButtonHandle AllTextsBtn, OnlyThisBtn;

            /// <summary>
            /// What the AI last proposed for this line, or null. Kept so that saving it untouched
            /// can be filed as "A" — the machine wrote it — instead of claiming a human did.
            /// </summary>
            public string AiProposal;

        }

        // Camera selection — the dropdown lives here (it is UI); which camera is picked lives in
        // the picker, which is what actually needs a Camera reference.
        private Components.SearchableDropdown _cameraDropdown;

        // State kept about the current selection, for the buttons below to act on. The Unity side
        // of a selection (the GameObject/element it came from) never leaves the picker.
        private string _lastSelectedPath = "";
        private string _lastSelectedName = "";
        private object _lastSelectedSpriteObj = null;

        public InspectorPanel(UIBase owner) : base(owner)
        {
            _picker = new InspectorPicker();
            _picker.Hovered += OnHovered;
            _picker.Picked += OnPicked;

            // Panels are built once for the life of the process (CreatePanels), so this
            // subscription needs no matching removal — and must not be made per row, which would
            // pile up one handler per click on a static event.
            TranslatorCore.OnRetranslateFinished += OnRetranslateFinished;
        }

        /// <summary>
        /// The screen is inspector.json; this builds it and keeps hold of what the code writes,
        /// shows or enables. What the document carries, and why — a document has no comments:
        /// - the title sits above the card, with the Local scope: everything here writes this
        ///   machine's files (exclusions, images, edited lines) and publishes nothing;
        /// - the card stretches so the text-edit list absorbs the room when the window grows; the
        ///   list states its floor once, and BodySized gives it what the body leaves;
        /// - two rows of actions in the body, one per mode (exclusion, image), shown by
        ///   UpdateUIForMode; Select Parent, Clear Selection and Stop sit in the footer, so they
        ///   never leave the window;
        /// - the camera list is the picker's, set at show time (`options: code`).
        /// </summary>
        protected override void ConstructPanelContent()
        {
            Layout(out var body, out var footer, Doc.Width - 40);
            _helpZone = CreateHelpZone(footer, Doc.Help);
            _screen = ScreenBuilder.Build(Doc, body, footer, ActOf, help: _helpZone, title: ScopedTitle);

            _titleLabel = _screen.Label("Title");
            _cameraDropdown = _screen.Dropdown("CameraTarget");
            _hoveredPathLabel = _screen.Label("HoverPathValue");
            _selectedPathLabel = _screen.Label("SelectedPathValue");
            _hoveredTextLabel = _screen.Label("HoverTextValue");
            _hoveredShownLabel = _screen.Label("HoverShownValue");
            _selectedTextLabel = _screen.Label("SelectedTextValue");
            _selectedShownLabel = _screen.Label("SelectedShownValue");
            _fontOverrideActionsRow = _screen.Host("FontOverrideActionRow");
            _addOverrideBtn = _screen.Button("AddOverrideBtn");
            _imagePreview = _screen.Picture("ImagePreview");
            _slotStrip = _screen.Host("SlotStrip");
            _spriteInfoLabel = _screen.Label("SpriteInfo");
            _exclusionActionsRow = _screen.Host("ExclusionActionRow");
            _excludeThisBtn = _screen.Button("ExcludeThisBtn");
            _excludePatternBtn = _screen.Button("ExcludePatternBtn");
            _imageActionsRow = _screen.Host("ImageActionRow");
            _exportOriginalBtn = _screen.Button("ExportOriginalBtn");
            _markReplaceBtn = _screen.Button("MarkReplaceBtn");
            _textEditRow = _screen.Host("TextEditRow");
            _textEditCountLabel = _screen.Label("TextEditCount");
            _textEditList = _screen.List("TextEditScroll");
            _termHost = _screen.Host("TermHost");
            _termZone = new TermZone();
            _termZone.CreateUI(_termHost, CloseTerm, TermApplied);
            _editSplit = _screen.Host("EditSplit");
            _unfoldedList = new UnfoldedList(_textEditList, _fieldAreas);
            _textFontNoticeLabel = _screen.Label("TextFontNotice");
            _cancelBtn = _screen.Button("CancelBtn");
            _parentBtn = _screen.Button("ParentBtn");
            _statusLabel = _screen.Label("Status");

            // Nothing is hovered or selected yet: the sentences that say so, and the acts closed
            // until something is.
            _hoveredPathLabel.Say("(move cursor over a UI element)");
            _selectedPathLabel.Say("(click to select)");
            _excludeThisBtn.Enabled = false;
            _excludePatternBtn.Enabled = false;
            _addOverrideBtn.Enabled = false;
            _exportOriginalBtn.Enabled = false;
            _markReplaceBtn.Enabled = false;
            _cancelBtn.Enabled = false;
            _parentBtn.Enabled = false;

            // The picker's list arrives at show time; until then the one choice every mode has.
            _cameraDropdown.SetOptions(new[] { "UI Only" });
            _cameraDropdown.SelectedValue = "UI Only";
        }

        /// <summary>What each verb the document asks for does. A verb with no answer here fails at construction, not at the click.</summary>
        private Action ActOf(string act)
        {
            switch (act)
            {
                case "cameraChanged": return OnCameraSelected;
                case "excludeThis": return OnExcludeThisClicked;
                case "excludePattern": return OnExcludePatternClicked;
                case "addOverride": return OnAddOverrideClicked;
                case "exportOriginal": return OnExportOriginalClicked;
                case "markReplace": return OnMarkReplaceClicked;
                case "clearSelection": return OnCancelClicked;
                case "selectParent": return OnParentClicked;
                case "stop": return OnStopClicked;
                default: return null;
            }
        }

        /// <summary>
        /// Set the inspector mode. Must be called before SetActive(true).
        /// </summary>
        public void SetMode(InspectorMode mode)
        {
            _currentMode = mode;
        }

        private void UpdateUIForMode()
        {
            bool isImage = _currentMode == InspectorMode.BitmapReplace;
            bool isFontOverride = _currentMode == InspectorMode.FontOverride;
            bool isTextEdit = _currentMode == InspectorMode.TextEdit;

            // Update title
            if (_titleLabel != null)
                _titleLabel.Say(isImage ? "Image Inspector"
                    : isFontOverride ? "Font Override — Select an element"
                    : isTextEdit ? "Text Editor — Click on text to edit"
                    : "Element Inspector");

            // Toggle action button visibility per mode
            _exclusionActionsRow.Visible = !isImage && !isFontOverride && !isTextEdit;
            _fontOverrideActionsRow.Visible = isFontOverride;
            _imageActionsRow.Visible = isImage;
            _imagePreview.Visible = isImage;
            _spriteInfoLabel.Visible = isImage;
            _textEditRow.Visible = false; // Shown only after clicking a text
            ForgetShares();
            _textEditIds.Clear();

            // The picker already rebuilt its camera list in Start(); mirror it into the dropdown, on
            // the camera this inspector picked through last when the scene holds it (RememberedCamera).
            _cameraDropdown.SetOptions(_picker.CameraNames);
            string remembered = RememberedCamera();
            int rememberedAt = remembered != null ? Array.IndexOf(_picker.CameraNames, remembered) : -1;
            _cameraDropdown.SelectedValue = rememberedAt > 0 ? remembered : "UI Only";
            if (rememberedAt > 0) _picker.SelectCamera(rememberedAt);
        }

        /// <summary>
        /// Which inspector this is, for what it remembers: each keeps its own camera (user,
        /// 2026-10-22: « pas forcément la même pour chaque inspecteur »).
        /// </summary>
        private string ModeKey
        {
            get
            {
                switch (_currentMode)
                {
                    case InspectorMode.BitmapReplace: return "image";
                    case InspectorMode.FontOverride: return "font";
                    case InspectorMode.TextEdit: return "text";
                    default: return "exclusion";
                }
            }
        }

        /// <summary>
        /// The camera this inspector last picked through, as the Target list names it — kept in
        /// config.json (window_preferences.inspectorCameras), like a window's place. Null: UI Only.
        /// </summary>
        private string RememberedCamera()
        {
            var cameras = TranslatorCore.Config.window_preferences?.inspectorCameras;
            return cameras != null && cameras.TryGetValue(ModeKey, out string name) && !string.IsNullOrEmpty(name) ? name : null;
        }

        private void OnCameraSelected()
        {
            int index = Array.IndexOf(_picker.CameraNames, _cameraDropdown.SelectedValue);
            _picker.SelectCamera(index);

            // Remembered for the next time this inspector opens — UI Only as no entry at all.
            var prefs = TranslatorCore.Config.window_preferences;
            if (prefs != null)
            {
                if (prefs.inspectorCameras == null) prefs.inspectorCameras = new Dictionary<string, string>();
                string before = RememberedCamera();
                string now = index > 0 ? _cameraDropdown.SelectedValue : null;
                if (!string.Equals(before, now, StringComparison.Ordinal))
                {
                    if (now == null) prefs.inspectorCameras.Remove(ModeKey);
                    else prefs.inspectorCameras[ModeKey] = now;
                    TranslatorCore.SaveConfig();
                }
            }

            ClearSelection();
            ClearHover();
        }

        public override void SetActive(bool active)
        {
            bool wasActive = Enabled;
            base.SetActive(active);

            if (active)
            {
                if (!wasActive)
                {
                    _picker.Start(_currentMode, Rect);
                    ClearSelection();
                    ClearHover();
                    _statusLabel.Show("");
                    UpdateUIForMode();
                    // The Main is hidden while inspecting and put back after — the ScreenRouter's
                    // rule, run on this panel's VisibilityChanged (reported on the request, before
                    // UniverseLib's deferred close), so a hotkey close counts too and the Main is
                    // back BEFORE OnStopClicked reopens Translation Tools on top of it.
                }
            }
            else
            {
                _picker.Stop();
            }
        }

        public override void Update()
        {
            base.Update();

            if (!Enabled) return;
            _picker.Tick();
            if (_termZone != null && _termZone.Open != null) _termZone.Tick();
            // ONE budget for this frame's work on the text list — the search and the rows share it,
            // never one each: two consumers of the same budget made a frame twice as long.
            float budgetMs = TranslatorScanner.DeliberateBudgetMs();
            var frame = System.Diagnostics.Stopwatch.StartNew();
            // The texts under a selection, read over frames (StepTextSearch).
            if (_search != null) StepTextSearch(budgetMs);
            // The next rows of a long text list, as its view nears the end (BuildSomeTextRows).
            if (TextRowsWanted) BuildSomeTextRows(budgetMs - (float)frame.Elapsed.TotalMilliseconds);
            // Follows a fallback set or removed while the texts are on screen.
            if (_textEditIds.Count > 0) RefreshTextFontNotice();
        }

        /// <summary>
        /// The fonts behind the texts found that draw the translation wrongly, one line each, and
        /// this window when its own font cannot shape what it shows — the corner's sentences
        /// (FontNotices). Hidden when there is nothing to say.
        /// </summary>
        private void RefreshTextFontNotice()
        {
            if (_textFontNoticeLabel == null) return;
            var lines = new List<string>();
            var fonts = new HashSet<string>(StringComparer.Ordinal);
            foreach (long id in _textEditIds)
            {
                string font = FontManager.FontOfComponent(id);
                if (font == null || !fonts.Add(font)) continue;
                var problem = FontManager.ProblemOf(font);
                if (problem != null) lines.Add(FontNotices.ForFont(problem.Value));
            }
            foreach (var part in FontManager.WindowPartsUnshaped()) lines.Add(FontNotices.ForWindow(part));
            string text = string.Join("\n", lines);
            if (text == _textFontNoticeLabel.Value && _textFontNoticeLabel.Visible == (lines.Count > 0)) return;
            _textFontNoticeLabel.Show(text);
            _textFontNoticeLabel.Visible = lines.Count > 0;
        }

        /// <summary>The hovered path changed (or was cleared: <paramref name="path"/> is empty).</summary>
        private void OnHovered(string path, object hovered)
        {
            if (string.IsNullOrEmpty(path))
            {
                _hoveredPathLabel.Say("(move cursor over a UI element)");
                _hoveredPathLabel.Tone = Tone.Muted;
            }
            else
            {
                _hoveredPathLabel.Show(path);
                _hoveredPathLabel.Tone = Tone.Secondary;
            }
            _hoveredPathLabel.Italic = true;
            ShowTexts(string.IsNullOrEmpty(path) ? null : hovered, selection: false, _hoveredTextLabel, _hoveredShownLabel);
        }

        /// <summary>The longest a text is shown under a path: enough to recognise a line, not a page.</summary>
        private const int TextShownAtMost = 160;

        /// <summary>
        /// Under a path, what the thing says: the game's text, then what is on screen when it is
        /// different (our translation) — in quotes, on one line, cut past <see cref="TextShownAtMost"/>.
        /// A group that is not a text says how many it holds (a selection only: counting walks the
        /// scene's texts, which a hover must not). Nothing at all in the image inspector, nor for a
        /// thing that says nothing.
        /// </summary>
        private void ShowTexts(object owner, bool selection, LabelHandle sourceLabel, LabelHandle shownLabel)
        {
            string source = null, shown = null;
            int under = 0;
            if (owner != null && _currentMode != InspectorMode.BitmapReplace)
                InspectorPicker.TextsOf(owner, selection, out source, out shown, out under);

            if (!string.IsNullOrEmpty(source)) sourceLabel.Show("\u201C" + OneLine(source) + "\u201D");
            else if (under > 0) sourceLabel.Say(under == 1 ? "Holds 1 text" : $"Holds {under} texts");
            sourceLabel.Visible = !string.IsNullOrEmpty(source) || under > 0;

            if (!string.IsNullOrEmpty(shown)) shownLabel.Show("\u2192 \u201C" + OneLine(shown) + "\u201D");
            shownLabel.Visible = !string.IsNullOrEmpty(shown);
        }

        /// <summary>A text on one line — its line breaks and runs of spaces as one space — cut with an ellipsis.</summary>
        private static string OneLine(string text)
        {
            var sb = new System.Text.StringBuilder(Math.Min(text.Length, TextShownAtMost + 1));
            bool space = false;
            foreach (char c in text.Trim())
            {
                if (TextShaping.UnicodeInfo.IsWhiteSpace(c)) { space = true; continue; }
                if (space && sb.Length > 0) sb.Append(' ');
                space = false;
                if (sb.Length >= TextShownAtMost) { sb.Append("..."); break; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Something was picked. Every mode's own reaction lives here — the picker only reports
        /// WHAT was found, never what to do about it.
        ///
        /// ⚠ A UI Toolkit pick never enabled the exclude/export/mark buttons in the original inline
        /// handlers either — <c>SelectUIToolkitAt</c> touched only the path labels and (in
        /// BitmapReplace mode) the sprite line, never a button's <c>interactable</c>. Preserved
        /// here as <c>isCanvasOrWorld</c> rather than silently fixed: see the migration report.
        /// </summary>
        private void OnPicked(PickedTarget target)
        {
            _lastSelectedPath = target.Path;
            _lastSelectedName = target.Name;
            _lastSelectedSpriteObj = target.SpriteObject;

            _selectedPathLabel.Show(target.Path);
            _selectedPathLabel.Tone = Tone.Plain;
            _selectedPathLabel.Italic = false;
            ShowTexts(target.Owner, selection: true, _selectedTextLabel, _selectedShownLabel);
            _cancelBtn.Enabled = true;
            _parentBtn.Enabled = _picker.CanSelectParent;

            bool isCanvasOrWorld = target.Engine != "UI Toolkit";

            if (_currentMode == InspectorMode.TextEdit)
            {
                ShowTextEditUI(target.Path);
            }
            else if (_currentMode == InspectorMode.FontOverride)
            {
                // 🔴 **Selected, not acted on at the click** (2026-10-22, user: the override "does
                // not apply only to the intended object"). The click used to close the window and
                // write a rule for the PARENT with /** — every sibling and everything under them —
                // before anyone could see what had been picked. Now the selection is shown with its
                // text, Select Parent widens it on purpose, and Add Override takes it as it is.
                _addOverrideBtn.Enabled = isCanvasOrWorld;
            }
            else if (_currentMode == InspectorMode.BitmapReplace)
            {
                // The picture first, its name under it: one is recognised, the other is read — and
                // the name is what the replacement rule is keyed on, so it stays.
                //
                // ⚠ The fact "there is no image here" is told ONCE, by the box, which is where the
                // eye already is. It used to be said by this label instead ("No named image on this
                // element."), which left two wordings of one fact three centimetres apart the day a
                // box arrived above it.
                if (target.HasSprite)
                {
                    ShowChosenImage(target.SpriteObject, target.SpriteComponentType,
                                    target.SpriteName, target.SpriteWidth, target.SpriteHeight);
                    BuildSlotStrip(target);
                }
                else
                {
                    // An element can draw a bare shape with no picture at all: there is nothing to
                    // show and nothing to name.
                    _imagePreview.Explain("No image on this element.");
                    _spriteInfoLabel.Show("");
                }

                if (isCanvasOrWorld)
                {
                    _exportOriginalBtn.Enabled = target.HasSprite;
                    _markReplaceBtn.Enabled = target.HasSprite;
                }
            }
            else
            {
                if (isCanvasOrWorld)
                {
                    _excludeThisBtn.Enabled = true;
                    _excludePatternBtn.Enabled = true;
                }
            }

            // ⚠ Not over the text editor's own word: ShowTextEditUI says what it found — and
            // « No text components found » was written over at once by « Element selected ».
            if (isCanvasOrWorld && _currentMode != InspectorMode.TextEdit)
            {
                _statusLabel.Say("Element selected");
                _statusLabel.Tone = Tone.Success;
            }
        }

        private void ClearHover()
        {
            _hoveredPathLabel.Say("(move cursor over a UI element)");
            _hoveredPathLabel.Tone = Tone.Muted;
            _hoveredPathLabel.Italic = true;
            ShowTexts(null, selection: false, _hoveredTextLabel, _hoveredShownLabel);
            _picker.ClearHover();
        }

        private void ClearSelection()
        {
            _lastSelectedPath = "";
            _lastSelectedName = "";
            _lastSelectedSpriteObj = null;
            _selectedPathLabel.Say("(click to select)");
            _selectedPathLabel.Tone = Tone.Muted;
            _selectedPathLabel.Italic = true;
            _excludeThisBtn.Enabled = false;
            _excludePatternBtn.Enabled = false;
            _addOverrideBtn.Enabled = false;
            _exportOriginalBtn.Enabled = false;
            _markReplaceBtn.Enabled = false;
            _cancelBtn.Enabled = false;
            _parentBtn.Enabled = false;
            ShowTexts(null, selection: true, _selectedTextLabel, _selectedShownLabel);
            _spriteInfoLabel.Show("");
            _imagePreview.Clear();
            _slotStrip.Clear();
            _slotStrip.Visible = false;
            _picker.ClearSelection();

            // Clear TextEdit UI — and the search still reading under the previous selection
            _search = null;
            _statusLabel.Waiting = false;
            _pendingRetranslateRows.Clear();
            _rowStates.Clear();
            _textRowsToBuild.Clear();
            _textRowsBuilt = 0;
            CloseTerm();
            _textEditRow.Visible = false;
            _textEditList.Clear();
            ForgetShares();
            _textEditIds.Clear();
            RecalculateSize();
        }

        private void OnExcludeThisClicked()
        {
            if (string.IsNullOrEmpty(_lastSelectedPath)) return;

            TranslatorCore.AddExclusion(_lastSelectedPath);

            _statusLabel.Say("Excluded!");
            _statusLabel.Tone = Tone.Success;

            ClearSelection();
        }

        private void OnExcludePatternClicked()
        {
            if (string.IsNullOrEmpty(_lastSelectedPath) || string.IsNullOrEmpty(_lastSelectedName)) return;

            string pattern = "**/" + _lastSelectedName;

            TranslatorCore.AddExclusion(pattern);
            TranslatorCore.SaveCache();

            _statusLabel.Show(Tr("Excluded:") + $" {pattern}");
            _statusLabel.Tone = Tone.Success;

            ClearSelection();
        }

        /// <summary>
        /// A font override for the selection, exactly as selected — the element and what it holds
        /// (an exact path covers its children). Opened in the Fonts tab, where it takes effect on Apply.
        /// </summary>
        private void OnAddOverrideClicked()
        {
            if (string.IsNullOrEmpty(_lastSelectedPath)) return;
            string path = _lastSelectedPath;
            // Close the inspector FIRST (the router puts the Main back if it was open), THEN open the
            // parameters window, on top.
            SetActive(false);
            Intents.AddFontOverride("path:" + path);
        }

        private void OnCancelClicked()
        {
            ClearSelection();
            _statusLabel.Show("");
        }

        /// <summary>
        /// Climb to the element holding the selected one. The picker makes the new selection the way
        /// a click does, and reports it through Picked — so every mode reacts exactly as to a click.
        /// </summary>
        private void OnParentClicked() => _picker.SelectParent();

        #region BitmapReplace Actions

        /// <summary>
        /// Put one of the object's pictures under the eye, and make it the one the verbs act on.
        ///
        /// 🔴 **The picture first, its name under it.** One is recognised at a glance, the other has
        /// to be read — and both are needed: the name is the key the replacement rule is written on,
        /// so it is what says the rule will hold on every object showing this same texture.
        /// </summary>
        private void ShowChosenImage(object image, string componentType, string name, int width, int height)
        {
            _lastSelectedSpriteObj = image;
            _imagePreview.Show(image);
            _spriteInfoLabel.Show($"{componentType}: \"{name}\" ({width}x{height})");
            _spriteInfoLabel.Tone = Tone.Plain;
        }

        /// <summary>
        /// The row of pictures this object carries, when it carries more than one.
        ///
        /// 🔴 **Thumbnails, not a list of slot names.** A picture is chosen by seeing it; nobody
        /// picks between "_MainTex" and "_EmissionMap" by reading them. The slot stays as a caption
        /// under each one, because it answers the question the choice actually asks — which face of
        /// the object is this — and the full name and size of whichever is chosen stay on the line
        /// below, told once.
        ///
        /// ⚠ Hidden outright for the ordinary object with a single picture: a strip of one is a
        /// choice that is not one, and it would push the verbs down for nothing.
        /// </summary>
        private void BuildSlotStrip(PickedTarget target)
        {
            _slotStrip.Clear();
            if (target.Images.Count < 2)
            {
                _slotStrip.Visible = false;
                return;
            }

            foreach (var carried in target.Images)
            {
                var each = carried;                       // captured per thumbnail, not per loop
                var choice = _screen.Instantiate("SlotChoice", _slotStrip,
                    act => act == "pickSlot"
                        ? (Action)(() => ShowChosenImage(each.Image, target.SpriteComponentType,
                                                         each.Name, each.Width, each.Height))
                        : null);
                choice.Picture("SlotImage").Show(each.Image);
                choice.Say("slotName", each.Slot);
            }

            _slotStrip.Visible = true;
        }

        private void OnExportOriginalClicked()
        {
            if (_lastSelectedSpriteObj == null) return;

            var spriteName = ImageReplacer.GetSpriteName(_lastSelectedSpriteObj);
            if (string.IsNullOrEmpty(spriteName))
            {
                _statusLabel.Say("Cannot export: sprite has no name");
                _statusLabel.Tone = Tone.Error;
                return;
            }

            // Exporting writes the rule too — the file it saves IS the one the game will load back,
            // so there would be nothing to load it into otherwise.
            //
            // ⚠ **And it SAYS so.** Reported by somebody who could no longer remember whether he had
            // pressed Mark for Replace: the rule had appeared in the list on its own. Since the 3D
            // textures it reaches further still — every object sharing that texture — so a silent
            // one is worse than it was. Told rather than made deliberate: the act is right, only
            // its silence was wrong, and a second click to confirm what the first already implies
            // is a step that teaches nothing.
            bool marked = !ImageReplacer.GetAll().ContainsKey(spriteName);
            if (marked) MarkCurrentForReplace(spriteName);

            var exportedPath = ImageReplacer.ExportOriginal(_lastSelectedSpriteObj, spriteName);
            if (exportedPath != null)
            {
                _statusLabel.Show((marked ? Tr("Exported and marked for replacement:") : Tr("Exported:"))
                                  + $" {System.IO.Path.GetFileName(exportedPath)}");
                _statusLabel.Tone = Tone.Success;
                TranslatorCore.SaveCache();
            }
            else
            {
                _statusLabel.Say("Export failed (check log)");
                _statusLabel.Tone = Tone.Error;
            }
        }

        private void OnMarkReplaceClicked()
        {
            if (_lastSelectedSpriteObj == null) return;

            var spriteName = ImageReplacer.GetSpriteName(_lastSelectedSpriteObj);
            if (string.IsNullOrEmpty(spriteName))
            {
                _statusLabel.Say("Cannot mark: sprite has no name");
                _statusLabel.Tone = Tone.Error;
                return;
            }

            MarkCurrentForReplace(spriteName);

            _statusLabel.Show(Tr("Marked:") + $" {spriteName}");
            _statusLabel.Tone = Tone.Success;

            TranslatorCore.SaveCache();
            ClearSelection();
        }

        private void MarkCurrentForReplace(string spriteName)
        {
            ImageReplacer.AddReplacementFromSprite(_lastSelectedSpriteObj, _lastSelectedPath, spriteName);
        }

        #endregion

        #region TextEdit Mode

        /// <summary>
        /// Show what can be edited under a path.
        ///
        /// ⚠ The path is all it needs — it took a GameObject too and never read it, which is what
        /// made the editor look tied to uGUI. It is not: FindTextComponentsAtPath matches on the
        /// path string, so a UI Toolkit element works the same way.
        /// </summary>
        private void ShowTextEditUI(string path)
        {
            if (_textEditRow == null || _textEditList == null) return;

            // 🔴 **Read over several frames, the wheel turning** (user, 2026-10-15: a pick well below
            // the root held a game for twenty seconds before the list began to fill). Resolving
            // what each text under the selection shows to its line of the file runs the
            // translation pipeline's normalization once per text — thousands under a high group.
            // The scene's texts are listed at once (that walk is fast), then worked through within
            // the frame's budget (Update → StepTextSearch); rows appear as their lines are found.
            _pendingRetranslateRows.Clear();
            _rowStates.Clear();
            _textRowsToBuild.Clear();
            _textRowsBuilt = 0;
            CloseTerm();
            _textEditRow.Visible = false;
            _textEditList.Clear();
            ForgetShares();
            _textEditIds.Clear();

            // 🔴 One enumeration for every framework (TextTargets). This used to name UI.Text and
            // TMP_Text here, so the in-game editor could only ever edit those two — on an NGUI, tk2d,
            // TMProOld, TextMesh or UI Toolkit game it opened on an empty list, whatever had been
            // picked. See analyse/text-targets-audit.md.
            var listing = System.Diagnostics.Stopwatch.StartNew();
            _search = new TextSearch { Path = path, Prefix = path, Targets = TextTargets.All() };
            _search.ListedMs = listing.Elapsed.TotalMilliseconds;
            _search.Started = System.Diagnostics.Stopwatch.StartNew();
            _statusLabel.Say("Reading texts...");
            _statusLabel.Tone = Tone.Secondary;
            _statusLabel.Waiting = true;
            StepTextSearch(TranslatorScanner.DeliberateBudgetMs());
        }

        /// <summary>
        /// One search for the texts under a selection: the scene's texts, how far through them, the
        /// prefix asked (the clicked path, then up to two levels above while nothing is found), and
        /// each displayed text resolved once — a line shown by a hundred components is resolved once.
        /// </summary>
        private sealed class TextSearch
        {
            public string Path, Prefix;
            public List<TextTarget> Targets;
            public int Next, LevelsUp, Steps;
            public double ListedMs;
            public System.Diagnostics.Stopwatch Started;
            public readonly List<(object component, string text, string originalKey, string tag, string childPath, Dictionary<int, string> liveNumbers)> Found
                = new List<(object, string, string, string, string, Dictionary<int, string>)>();
            public readonly Dictionary<string, TranslatorCore.DisplayedTextResolution> Resolved
                = new Dictionary<string, TranslatorCore.DisplayedTextResolution>(StringComparer.Ordinal);
            public readonly HashSet<string> Lines = new HashSet<string>(StringComparer.Ordinal);
        }

        private TextSearch _search;

        /// <summary>
        /// The next texts of the search, within this frame's budget; what they show resolved and
        /// handed to the list. At the end: nothing under the path → one level up (twice at most),
        /// as the inline search did; else the list is complete and says so.
        /// </summary>
        private void StepTextSearch(float budgetMs)
        {
            var search = _search;
            if (search == null) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int foundBefore = search.Found.Count;
            search.Steps++;

            while (search.Next < search.Targets.Count && watch.Elapsed.TotalMilliseconds < budgetMs)
            {
                var target = search.Targets[search.Next++];
                try
                {
                    string compPath = target.Path;
                    if (compPath != search.Prefix && !compPath.StartsWith(search.Prefix + "/", StringComparison.Ordinal))
                        continue;

                    // Resolve to the cache entry with pipeline normalization, so texts with dynamic
                    // numbers map to their [!v*N] pattern key — once per displayed text.
                    if (!search.Resolved.TryGetValue(target.Text, out var resolution))
                    {
                        resolution = TranslatorCore.ResolveDisplayedText(target.Text);
                        search.Resolved[target.Text] = resolution;
                    }
                    if (resolution == null) continue;

                    string tag = resolution.Entry?.Tag ?? "\u2014";
                    // Prefill: current translation with placeholders, or the normalized source
                    // text when no entry exists yet
                    string translation = resolution.Entry?.Value ?? resolution.Key;
                    search.Found.Add((target.Owner, translation, resolution.Key, tag, compPath, resolution.CapturedNumbers));
                }
                // One text that cannot be resolved stays off the list; the others still show — said.
                catch (Exception ex) { Faults.Say("InspectorPanel.StepTextSearch", ex, target.Engine); }
            }

            if (search.Found.Count > foundBefore) AddFoundTexts(search, foundBefore);

            if (search.Next < search.Targets.Count) return;   // more next frame

            if (search.Found.Count == 0 && search.LevelsUp < 2)
            {
                // Nothing under the clicked path: one level up, the same texts read again.
                int lastSlash = search.Prefix.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    search.Prefix = search.Prefix.Substring(0, lastSlash);
                    search.LevelsUp++;
                    search.Next = 0;
                    return;
                }
            }

            _search = null;
            _statusLabel.Waiting = false;
            // Under Debug logging, what the search cost and where: the scene's listing in one frame,
            // the resolving spread over the steps.
            if (TranslatorCore.DebugMode)
                TranslatorCore.LogDebug($"[Inspector] texts under '{search.Prefix}': {search.Targets.Count} listed in {search.ListedMs:0} ms, "
                    + $"{search.Found.Count} found, {search.Resolved.Count} distinct resolved, {search.Steps} step(s) over {search.Started.Elapsed.TotalMilliseconds:0} ms, "
                    + $"{_textRowsBuilt} of {_textRowsToBuild.Count} row(s) built so far");
            if (search.Found.Count == 0)
            {
                _statusLabel.Say("No text components found");
                _statusLabel.Tone = Tone.Warning;
                NoteNoText(search.Path);
                return;
            }
            _statusLabel.Say("Edit translations and click Save");
            _statusLabel.Tone = Tone.Secondary;
        }

        /// <summary>
        /// The texts found since the last step, into the list: the first ones open it, the next
        /// ones join the rows still to build, and the count says how many lines so far.
        /// </summary>
        private void AddFoundTexts(TextSearch search, int from)
        {
            bool opening = !_textEditRow.Visible;
            if (opening)
            {
                // Show the edit UI
                _textEditRow.Visible = true;
                // The list shares the body, then its fields share the list; the window opens at
                // what everything comes to (ContentHeightFloor), and grows to it on a new selection
                // (FitToTexts). Measured on the next tick, never in this one: rows just built are
                // not at their width yet, and a ceiling taken from them would shrink the window.
                _bodyShares.Add(_unfoldedList, () => LinesIn(_unfoldedList), UIStyles.RowHeightSmall, 0,
                                least: TextEditListMinHeight);
            }

            for (int i = from; i < search.Found.Count; i++)
            {
                var entry = search.Found[i];
                long id = TypeHelper.GetInstanceID(entry.component);
                if (id != -1) _textEditIds.Add(id);
                // An editable row for each LINE of the file. Two components showing the same line
                // (a text and its shadow, a front and a back) are one line to edit, not two rows
                // saying the same thing — a saved row reaches both through the line.
                if (search.Lines.Add(entry.originalKey ?? "")) _textRowsToBuild.Add(entry);
            }
            _textEditCountLabel.Say($"{search.Lines.Count} text(s) found:");
            RefreshTextFontNotice();

            // 🔴 **Built as the list is read, not all at once** (user, 2026-10-14: Select Parent up
            // to the scene's root froze the game). A row is two scrolling fields and their chrome:
            // the rows that fill the view come first, within the frame's budget; the next ones as
            // the view nears the end (Update). 🔴 Only what the view asks for: building every row
            // as it was found (2026-10-15) laid out a list of hundreds of fields frame after frame —
            // the game fell to one frame every two seconds, and the frame budget, measured on those
            // frames, grew with them.
            // The first ones fill the view now; the next ones come from Update, within the frame's
            // one budget, as the view nears the end.
            if (opening) BuildSomeTextRows(TranslatorScanner.DeliberateBudgetMs());
            if (opening)
            {
                RecalculateSize();
                FitToTextsSoon();
            }
        }

        /// <summary>
        /// The rule every screen of lists uses (ListShares over the socle's ListRooms), the way
        /// Backups shares its body: the text list takes what the body leaves once the camera,
        /// hover and selection blocks are drawn — so the body never scrolls and those blocks never
        /// leave the window (user, 2026-10-09: « ce qu'on veut faire défiler ce sont les textes, pas
        /// tout ça »). Each translation field grows with what it holds, and the list scrolls.
        ///
        /// 🔴 **One level of scrolling, not two** (2026-10-09). The fields used to scroll inside a
        /// list that scrolls too: sharing the list's height between them left four long texts two
        /// lines each, the wheel went to whichever field was under the pointer instead of the list,
        /// and each field had a scrollbar of its own. A field grown alone, before the list shared
        /// the body, had pushed the window past the screen (« rien ne va »); inside a shared list
        /// it only makes the list longer.
        /// </summary>
        private readonly ListShares _bodyShares = new ListShares();

        /// <summary>The lines found under the selection, in order, and how many already have their row.</summary>
        private readonly List<(object component, string text, string originalKey, string tag, string childPath, Dictionary<int, string> liveNumbers)> _textRowsToBuild
            = new List<(object component, string text, string originalKey, string tag, string childPath, Dictionary<int, string> liveNumbers)>();
        private int _textRowsBuilt;

        /// <summary>
        /// The next rows of the text list: at least one, then more while this frame's budget lasts
        /// and while the list has less than one view of rows left below what it shows. Asked when
        /// the list is filled and from Update, so the rows arrive as the person scrolls toward
        /// them. Rows added to a list already shown are sized at once (BodySized).
        /// </summary>
        private void BuildSomeTextRows(float budgetMs)
        {
            if (_textRowsBuilt >= _textRowsToBuild.Count) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            bool first = _textRowsBuilt == 0;
            do CreateTextEditRow(_textRowsToBuild[_textRowsBuilt++]);
            while (_textRowsBuilt < _textRowsToBuild.Count && watch.Elapsed.TotalMilliseconds < budgetMs);
            // The same selection still arriving: the window grows to it as for the first rows.
            if (!first) FitToTexts();
        }

        /// <summary>Whether the list's view nears its last built row while rows are still to build.</summary>
        private bool TextRowsWanted =>
            _textRowsBuilt < _textRowsToBuild.Count && _textEditRow != null && _textEditRow.Visible
            && _textEditList.RoomBelowView < _textEditList.ViewHeight;

        /// <summary>
        /// Per row, its source and translation fields sharing the room that shows the row whole in
        /// the list: each takes all it holds while that fits, and past it they share the room by
        /// what each holds and scroll inside, each with its bar. ⚠ A field never grows by itself
        /// (uGUI's InputField has no preferred height of its own text), so this is what makes it a
        /// form field rather than a two-line slot; and without the cap it never scrolled, which
        /// left its bar's column empty (2026-10-09).
        /// </summary>
        private readonly List<(ListShares Shares, Host Row)> _fieldAreas = new List<(ListShares Shares, Host Row)>();

        /// <summary>
        /// The text list as the body's share sees it: what it holds with every row unfolded, its
        /// fields showing ALL they hold. Measured as drawn, a list of capped fields reports the
        /// capped height as its whole — the window's ceiling then falls to its current height and
        /// it can never be made taller, the trap the resize grip already fell into (2026-10-09).
        /// </summary>
        private sealed class UnfoldedList : ISharedArea
        {
            private readonly ScrollList _list;
            private readonly List<(ListShares Shares, Host Row)> _rows;

            public UnfoldedList(ScrollList list, List<(ListShares Shares, Host Row)> rows)
            {
                _list = list;
                _rows = rows;
            }

            public float ContentHeight
            {
                get
                {
                    float drawn = _list.ContentHeight;   // also brings the rows' layout up to date
                    float unfolded = 0f;
                    foreach (var (shares, row) in _rows)
                    {
                        float h = ScrollList.HeightOf(row);
                        unfolded += shares.ContentWhole(h) - h;
                    }
                    return drawn + unfolded;
                }
            }

            /// <summary>The height last posed on it by the body's share — the room its rows are seen in.</summary>
            public int Given { get; private set; }

            public bool AtTop => _list.AtTop;
            public void ToTop() => _list.ToTop();

            public void SetHeight(int height, bool fill)
            {
                Given = height;
                _list.SetHeight(height, fill);
            }
        }

        private UnfoldedList _unfoldedList;

        private static int TranslationFieldFloor =>
            Doc.Templates["TextEditEntry"].Pieces.Nodes["TranslationInput"].Int("minHeight") ?? UIStyles.MultiLineMedium;

        /// <summary>The window's floor and ceiling as last measured, chrome included; zero while no text is listed.</summary>
        private int _floor, _ceiling;

        private static int LinesIn(ISharedArea area)
            => Math.Max(1, (int)Math.Ceiling(area.ContentHeight / UIStyles.RowHeightSmall));

        private void ForgetShares()
        {
            _bodyShares.Forget();
            _fieldAreas.Clear();
            _floor = _ceiling = 0;
        }

        /// <summary>
        /// Poses the list's height from the measured body — on every resize, after a fill, at a
        /// keystroke — and puts the window back between its floor
        /// and its ceiling if it is outside them.
        /// </summary>
        protected override void BodySized()
        {
            // ⚠ Nothing can be measured on a hidden hierarchy: the layout does not run there.
            if (UIRoot == null || !UIRoot.activeInHierarchy) return;
            if (_textEditRow == null || !_textEditRow.Visible || !_bodyShares.Any) return;

            var body = BodyHeight;
            if (body <= 1f) return;

            // The list first, then its rows inside the height it was just given: capped on the
            // height of a frame before, the fields stayed small in a list the window had grown.
            if (!_bodyShares.Share(body, BodyContentHeight, Rect.rect.height - body)) return;

            _floor = _bodyShares.Floor;
            _ceiling = _bodyShares.Ceiling;

            SizeFields();

            var height = Rect.rect.height;
            if (height < _floor - 0.5f) ResizeTo(_floor);
            else if (height > MaxHeight + 0.5f) ResizeTo(MaxHeight);
        }

        /// <summary>
        /// Each row's fields at all they hold, never past the room that shows the row whole in the
        /// list at the height the body's share has just given it. Its chrome stays as it was —
        /// the list's height is posed, not measured — so this changes no other part's room.
        /// </summary>
        private void SizeFields()
        {
            if (_fieldAreas.Count == 0) return;
            float room = _textEditList.RowRoomAt(_unfoldedList.Given);
            if (room <= 1f) return;
            _ = _textEditList.ContentHeight;   // brings every row's layout up to date for HeightOf

            foreach (var (shares, row) in _fieldAreas)
                shares.Share(room, ScrollList.HeightOf(row), 0f);
        }

        /// <summary>
        /// The same, on the next tick — after the layout has run over the rows just built. A
        /// measure taken in the same frame as a rebuild sees rows at a width that is not yet theirs.
        /// </summary>
        private void FitToTextsSoon() => TranslatorUIManager.RunOnMainThread(FitToTexts);

        /// <summary>
        /// A new selection: shares the body again and GROWS the window to what its texts need,
        /// up to the screen — even past a height picked by hand earlier, which was picked for
        /// another selection (user, 2026-10-09: « le panel devrait s'adapter à la hauteur en
        /// fonction de son contenu »). Never shrinks it: a window made taller by hand stays so,
        /// down to the ceiling BodySized holds anyway. Not saved as the user's size.
        /// </summary>
        private void FitToTexts()
        {
            BodySized();
            if (_ceiling > 0 && Rect.rect.height < Math.Min(_ceiling, TallestOnCanvas) - 0.5f)
                ResizeTo(_ceiling);
        }

        /// <summary>
        /// Why nothing was found under a picked element, once per path: how many texts the scene
        /// holds and the ones whose place is nearest. A picked text that the editor cannot list was
        /// silent (the status was even written over); this says whether the text is not listed at
        /// all or listed somewhere else.
        /// </summary>
        private static void NoteNoText(string path)
        {
            // Debug logging only, asked before marking the path as said (marked while off, it would
            // stay unsaid once turned on) - and before walking every text of the scene again.
            if (!TranslatorCore.DebugMode) return;
            if (string.IsNullOrEmpty(path) || !DiagnosticOnce.First("Inspector.noText", path)) return;
            var all = TextTargets.All();
            int cut = path.LastIndexOf('/');
            string parent = cut > 0 ? path.Substring(0, cut) : path;
            var near = new List<string>();
            foreach (var t in all)
                if (t.Path != null && t.Path.StartsWith(parent, StringComparison.Ordinal))
                    near.Add($"'{t.Path}' ({t.Engine})");
            TranslatorCore.LogDebug($"[Inspector] no text under '{path}': {all.Count} text(s) listed in the scene ({TextTargets.LastWalk}); "
                                   + (near.Count == 0 ? $"none under '{parent}'"
                                      : $"{near.Count} under its parent: " + string.Join(", ", near.ToArray())));
        }

        private void CreateTextEditRow((object component, string text, string originalKey, string tag, string childPath, Dictionary<int, string> liveNumbers) entry)
        {
            // One editable line, from the document's template. Its three verbs are answered by
            // handlers written below, once everything they reach exists.
            //
            // 🔴 The tag as a CHIP, not as `[H] ` in front of the key: written into the key's own
            // label it was grey text among grey text — the one thing on the row that carries a
            // colour everyone has already learnt on the site's tables, and it carried none. The key
            // itself renders its markup literally (richText false in the document): what is edited
            // here is the file's exact text, and `<color=…>` has to be seen to be preserved. The
            // rendering is shown separately, right under the field.
            Action save = null, retranslate = null, revert = null, answerAll = null, answerOnly = null, linkToTerm = null, unlink = null, newTerm = null;
            var row = _screen.Instantiate("TextEditEntry", _textEditList.Rows, act =>
            {
                switch (act)
                {
                    case "save": return () => save?.Invoke();
                    case "retranslate": return () => retranslate?.Invoke();
                    case "revert": return () => revert?.Invoke();
                    case "answerAll": return () => answerAll?.Invoke();
                    case "answerOnly": return () => answerOnly?.Invoke();
                    case "linkToTerm": return () => linkToTerm?.Invoke();
                    case "unlink": return () => unlink?.Invoke();
                    case "newTerm": return () => newTerm?.Invoke();
                    default: return null;
                }
            });

            var tagChip = row.Chip("Tag");
            tagChip.Retag(entry.tag);
            // The game's text in a read-only field, like the Failures tab's: as long as the
            // translation under it, so it scrolls the same way when the two outgrow the list.
            var sourceField = row.Field("Key");
            sourceField.Text = entry.originalKey;

            // Live values of the [!v*N] placeholders, as currently displayed in-game
            if (entry.liveNumbers != null && entry.liveNumbers.Count > 0)
            {
                var parts = new List<string>();
                foreach (var kv in entry.liveNumbers)
                    parts.Add($"[!v*{kv.Key}] = {kv.Value}");
                row.Say("liveValues", $"Keep placeholders as-is. Current values: {string.Join("   ", parts)}");
                row.Label("LiveValues").Visible = true;
            }

            // Editable translation field — raw text, markup included, exactly as the file holds it
            var input = row.Field("TranslationInput");
            input.Text = entry.text;

            // …and right under it, the same string RENDERED. One shows what you are editing, the
            // other what the game will draw — a colour tag broken while typing shows up here
            // immediately, instead of on a screen you have to go back to.
            var previewLabel = row.Label("Preview");

            // Everything this row needs, in one place: its handlers, the answer that arrives
            // seconds later on another thread, and the button-state refresh all work from it.
            // Passing the pieces around separately is how one of them ends up forgotten.
            var rowState = new TextEditRowState
            {
                Key = entry.originalKey,
                Component = entry.component,
                LiveNumbers = entry.liveNumbers,
                Input = input,
                SourceField = sourceField,
                TagChip = tagChip,
                PreviewLabel = previewLabel,
                QuestionRow = row.Host("QuestionRow"),
                QuestionLabel = row.Label("QuestionText"),
                LinksPreviewRow = row.Host("LinksPreviewRow"),
                LinksPreviewLabel = row.Label("LinksPreview"),
                PillsHost = row.Host("PillsHost"),
                LinkActionsRow = row.Host("LinkActionsRow"),
                LinkBtn = row.Button("LinkBtn"),
                UnlinkBtn = row.Button("UnlinkBtn"),
                NewTermBtn = row.Button("NewTermBtn"),
                AllTextsBtn = row.Button("AllTextsBtn"),
                OnlyThisBtn = row.Button("OnlyThisBtn")
            };
            string capturedKey = entry.originalKey;
            object capturedComponent = entry.component;
            var capturedNumbers = entry.liveNumbers;
            _rowStates.Add(rowState);
            Reopen(rowState);

            var saveBtn = row.Button("SaveBtn");
            var retranslateBtn = row.Button("RetranslateBtn");
            var revertBtn = row.Button("RevertBtn");

            rowState.SaveBtn = saveBtn;
            rowState.RetranslateBtn = retranslateBtn;
            rowState.RevertBtn = revertBtn;

            // Both buttons exist before either handler is written: each one has to be able to put
            // the other back in its right state, and a lambda cannot reach a local declared later.
            save = () =>
            {
                string newValue = input.Text;
                if (string.IsNullOrEmpty(newValue)) return;
                // Saving an unchanged field is not a no-op: it would stamp the line "H", turning a
                // machine translation into a human one nobody wrote. The button is greyed for it,
                // and refuses anyway — a greyed button is a hint, not a guarantee.
                if (!HasUnsavedEdit(capturedKey, newValue)) return;

                // ⚠ A belt. The button is already grey while a placeholder is broken and the line
                // under the field says which one, so this is unreachable through the interface —
                // and it stays, because a greyed button is a hint and not a guarantee. It says
                // nothing on screen: the row said it while the text was being typed.
                if (TranslatorCore.ValidateEditedPlaceholders(capturedKey, newValue) != null) return;

                // ⚠ The same belt, for the same reason: a key in presentation forms is the RTL
                // pipeline's display output read back, and saving it would file a key no source
                // text can ever match (D8). Known from the key alone, so the row says it and greys
                // Save before anything is typed; the write door in TranslatorCore refuses it too.
                if (TextShaping.RtlText.ContainsPresentationForms(capturedKey)) return;

                // Who wrote what is being saved — the socle's one rule (LineEditing.TagOfWords): an AI proposal kept as it came is A (H would
                // claim a review nobody performed; the tag drives the quality score, the A → V gesture and what the community sees), anything
                // else a person wrote is H, and a line the mod's own (M) or skipped (S) stays what it is, as every save of the site keeps them.
                string tag = LineEditing.TagOfWords(TranslatorCore.GetTranslationTag(capturedKey), newValue, rowState.AiProposal);

                // 🔴 A refusal is SAID where the other refusals are (the Status line), and nothing else happens: no write to the
                // component, no « Saved! », no new tag on the row. The door used to return nothing, and this said « Saved! » over it.
                rowState.KeptTag = tag;
                Saved(rowState, TranslatorCore.SaveFromEditor(capturedKey, newValue, tag, rowState.Edit, null), newValue, tag, capturedComponent, capturedNumbers);
            };

            // The acts on a passage. Unlink needs a passage pressed; the two that need words selected in the field say so until the
            // selection can be read (the probe under IL2CPP is not made: nothing here guesses at a selection).
            unlink = () =>
            {
                if (!rowState.Edit.HasValue || rowState.Selected < 0) { SayLinkProblem("Select text first."); return; }
                var act = EditorEdit.Unlink(rowState.Edit.Value, rowState.Selected, TranslatorCore.EditorWorld());
                if (act.Problem != null) { SayLinkProblem(LinkProblemWords(act.Problem)); return; }
                rowState.Edit = act.Edit;
                rowState.Selected = -1;
                RefreshRow(rowState);
            };
            linkToTerm = () =>
            {
                if (!rowState.Edit.HasValue || rowState.SelectedPlace < 0) { SayLinkProblem("Select text first."); return; }
                var act = EditorEdit.LinkPlace(rowState.Edit.Value, rowState.Places[rowState.SelectedPlace], TranslatorCore.EditorWorld());
                if (act.Problem != null) { SayLinkProblem(LinkProblemWords(act.Problem)); return; }
                rowState.Edit = act.Edit;
                rowState.SelectedPlace = -1;
                RefreshRow(rowState);
            };
            newTerm = () => SayLinkProblem("Select text first.");

            // The two answers: the question's edit goes back to the same door with the answer, and what comes of it is told as a save is.
            answerAll = () => Answered(rowState, EditAnswer.AllTexts, input, capturedKey, capturedComponent, capturedNumbers);
            answerOnly = () => Answered(rowState, EditAnswer.OnlyThisText, input, capturedKey, capturedComponent, capturedNumbers);

            retranslate = () =>
            {
                if (TranslatorCore.Config == null || !TranslatorCore.Config.IsTranslationEnabled)
                {
                    _statusLabel.Say("Translation is switched off — turn it on in Options first");
                    _statusLabel.Tone = Tone.Warning;
                    return;
                }

                // No confirmation here any more, and its absence is deliberate: a retranslation
                // now only PROPOSES. A hand-written line is replaced by the Save click, never by
                // this one — asking twice for something that has not happened yet trains people to
                // dismiss the question. The browser still asks, because there it does write.
                StartRetranslate(rowState);
            };

            revert = () =>
            {
                // Back to what the file holds — the AI's proposal and anything typed both go.
                input.Text = TranslatorCore.GetTranslationShown(capturedKey) ?? capturedKey;
                rowState.AiProposal = null;
                Ask(rowState, null, null);
                rowState.TagChip.Retag(TranslatorCore.GetTranslationTag(capturedKey));
                _statusLabel.Say("Back to the saved translation");
                _statusLabel.Tone = Tone.Secondary;
                RefreshRow(rowState);
            };

            // FieldHandle.Changed, never a raw InputField event — see UIHelpers.
            // The source and the translation share the room of one row seen whole — the same rule,
            // and the same pair, as the Failures tab's game text and proposal: the same content
            // in two languages, so the same length and the same way of scrolling.
            var rowShares = new ListShares { CapAtContent = true };
            if (sourceField.Area != null)
                rowShares.Add(sourceField.Area, () => LinesIn(sourceField.Area), UIStyles.RowHeightSmall, 0);
            if (input.Area != null)
                rowShares.Add(input.Area, () => LinesIn(input.Area), UIStyles.RowHeightSmall, 0, least: TranslationFieldFloor);
            if (rowShares.Any) _fieldAreas.Add((rowShares, row.Root));
            input.Changed += _ =>
            {
                if (rowState.Edit.HasValue) rowState.Edit = LineEditing.Type(rowState.Edit.Value, input.Text ?? "");
                Ask(rowState, null, null);
                RefreshRow(rowState);
                BodySized();
            };
            RefreshRow(rowState);
        }

        // The colour of the words that come from a term in the preview: the ordinary link, and the words changed that nobody has said what they are.
        private const string LinkedColour = "#6CB6FF", PendingColour = "#FFB454";

        /// <summary>Open the conversation of a row whose sentence cites a term; none for any line of a file of the format 1.</summary>
        private void Reopen(TextEditRowState row)
        {
            row.Selected = -1;
            row.SelectedPlace = -1;
            row.LastShown = row.Input?.Text;
            row.Edit = TranslatorCore.EditorOpens(row.Key) ? (LineEdit?)TranslatorCore.OpenEditorLine(row.Key) : null;
            if (row.Edit.HasValue && row.Input != null) row.Edit = LineEditing.Type(row.Edit.Value, row.Input.Text ?? "");
        }

        /// <summary>
        /// The preview in colour, the pills and the acts of a row that has a conversation; all hidden for a row that has none (every line of a file of
        /// the format 1: nothing is drawn, nothing is built).
        /// </summary>
        private void RefreshLinks(TextEditRowState row)
        {
            bool linked = row.Edit.HasValue;
            // `New term` needs words selected in the field and the selection cannot be read yet: NEVER shown (a button that cannot succeed is not
            // offered). `Link to term` is offered on ONE condition — a place proposed has been pressed — and `Unlink` on a passage pressed.
            row.NewTermBtn.Visible = false;
            if (!linked)
            {
                row.LinksPreviewRow.Visible = false; row.PillsHost.Visible = false; row.LinkActionsRow.Visible = false;
                row.LinkBtn.Visible = false; row.UnlinkBtn.Visible = false;
                return;
            }

            var world = TranslatorCore.EditorWorld();
            var preview = EditorEdit.Preview(row.Edit.Value, world);
            row.Places = EditorEdit.Places(row.Edit.Value, TranslatorCore.EditorTerms(), world);
            if (row.Selected >= preview.Passages.Count) row.Selected = -1;
            if (row.SelectedPlace >= row.Places.Count || (row.SelectedPlace >= 0 && row.Places[row.SelectedPlace].Start < 0)) row.SelectedPlace = -1;
            row.Pills = EditorEdit.Pills(preview, row.Places, row.Selected, row.SelectedPlace);

            row.LinksPreviewRow.Visible = preview.Passages.Count > 0;
            if (preview.Passages.Count > 0) row.LinksPreviewLabel.Show(EditorEdit.Coloured(preview, p => p.View.Pending ? PendingColour : LinkedColour));
            PassagePills.Rebuild(row.PillsHost, row.Pills, UIStyles.CalculateMaxPanelWidth(CanvasSize.x) * 0.5f, i => PressPill(row, i));
            row.UnlinkBtn.Visible = row.Selected >= 0;
            row.LinkBtn.Visible = row.SelectedPlace >= 0;
            row.LinkActionsRow.Visible = row.UnlinkBtn.Visible || row.LinkBtn.Visible;
        }

        /// <summary>A pill pressed: a link opens its term (and is the passage <c>Unlink</c> acts on); a place proposed is the one <c>Link to term</c> acts on; a term written nowhere says so.</summary>
        private void PressPill(TextEditRowState row, int pillIndex)
        {
            if (!row.Edit.HasValue || pillIndex < 0 || pillIndex >= row.Pills.Count) return;
            var pill = row.Pills[pillIndex];
            if (pill.Kind == PillKind.Passage)
            {
                var preview = EditorEdit.Preview(row.Edit.Value, TranslatorCore.EditorWorld());
                if (pill.Index < 0 || pill.Index >= preview.Passages.Count) return;
                row.Selected = pill.Index;
                row.SelectedPlace = -1;
                OpenTerm(preview.Passages[pill.Index].Term);
            }
            else
            {
                var place = row.Places[pill.Index];
                row.Selected = -1;
                row.SelectedPlace = place.Start >= 0 ? pill.Index : -1;
                OpenTerm(place.Term);
                if (place.Start < 0) { _statusLabel.Say(place.State + ": " + place.Term); _statusLabel.Tone = Tone.Secondary; }
            }
            RefreshLinks(row);
        }

        private void SayLinkProblem(string words)
        {
            _statusLabel.Say(words);
            _statusLabel.Tone = Tone.Warning;
        }

        private static string LinkProblemWords(string code)
        {
            switch (code)
            {
                case "already-a-term": return "Already linked to a term.";
                case "answer-first": return EditorQuestions.AnswerFirst;
                case "bad-selection": return "Select text first.";
                default: return "This cannot be done here. Error code: " + code;
            }
        }

        // ── The term zone: to the RIGHT of the sentence, opened by a pill, closed by « Close » ──

        private TermZone _termZone;
        private Host _termHost, _editSplit;
        private float _widenedBy;
        private bool _listHiddenForTerm;

        /// <summary>
        /// Show a term beside the sentences, and share the window's width between the two (written in <c>analyse/smart-suivi-mod.md</c>, "la regle de
        /// partage de la largeur"). The zone WANTS what its longest line needs, measured (never under the document's floor); then, in this order:
        /// the window widens by what it wants when the canvas holds it; if the canvas holds the floor but not the want, the window takes the
        /// canvas and the sentences give way, never under the screen's own minimum; in ONE window (its rectangle is the person's) the zone
        /// takes what the sentences leave above their minimum; and when even the floor does not fit beside them, the list steps aside and
        /// the zone is the ONE panel visible, with its way back. The sentences' fields keep their text: they are hidden, not rebuilt.
        /// </summary>
        private void OpenTerm(string termKey)
        {
            if (string.IsNullOrEmpty(termKey)) return;
            bool wasOpen = _termZone.Open != null;
            // another term while this one holds changes: said once, the second press goes through
            if (wasOpen && _termZone.Open != termKey && _termZone.HoldsChangesForNow()) return;
            // the width is shared again for the term that is shown now (the zone's own words decide what it needs)
            if (wasOpen) GiveBackWidth();
            _termZone.Show(termKey, TranslatorCore.OpenEditorTerm(termKey));

            // the zone has to be laid out to be measured: what its lines need is read on what is on screen
            _termHost.SettleLayout();
            float floor = TermZoneWidth, sentences = MinWidth;
            float want = Math.Max(floor, _termZone.WantedWidth());
            float ceiling = UIStyles.CalculateMaxPanelWidth(CanvasSize.x);
            float window = Rect.rect.width;

            if (!SharesSectionRect)
            {
                float room = ceiling - window;
                float give = room >= floor ? Math.Min(want, room) : Math.Min(want, ceiling - sentences);
                _widenedBy = WidenBy(room >= floor ? give : room);
                _termHost.SetWidth(give);
            }
            else if (window - sentences >= floor)
            {
                _termHost.SetWidth(Math.Max(floor, Math.Min(want, window - sentences)));
            }
            else
            {
                // not even the floor beside the sentences: the zone is alone, as wide as the row the sentences leave empty
                _textEditList.Visible = false;
                _listHiddenForTerm = true;
                _termHost.SetWidth(Math.Max(floor, _editSplit.Width));
            }
            BodySized();
        }

        private void CloseTerm()
        {
            if (_termZone == null || _termZone.Open == null) return;
            _termZone.Hide();
            GiveBackWidth();
            BodySized();
        }

        /// <summary>The window as it was before a zone was shown beside the sentences.</summary>
        private void GiveBackWidth()
        {
            if (_widenedBy > 0f) { NarrowBy(_widenedBy); _widenedBy = 0f; }
            if (_listHiddenForTerm) { _textEditList.Visible = true; _listHiddenForTerm = false; }
        }

        /// <summary>
        /// A term's line was written (<c>Apply</c> of its window): the sentences that cite it are read again. A field nobody typed in takes the
        /// words the sentence shows now, and its conversation opens on the line as it is; a field somebody typed in keeps what was typed - the
        /// conversation goes on from the line as it stands, and says what it makes of the words that are no longer a writing of the term.
        /// </summary>
        private void TermApplied(string termKey)
        {
            foreach (var row in _rowStates)
            {
                if (!TranslatorCore.EditorCites(row.Key, termKey)) continue;
                bool untouched = string.Equals(row.Input.Text ?? "", row.LastShown ?? "", StringComparison.Ordinal);
                string shown = TranslatorCore.GetTranslationShown(row.Key);
                if (untouched && shown != null) row.Input.Text = shown;
                Reopen(row);
                RefreshRow(row);
            }
        }

        /// <summary>The zone's own width, from its document (<c>TermHost</c> asks for at least this much).</summary>
        private static float TermZoneWidth => Doc.Nodes["TermHost"].Int("minWidth") ?? 260;

        /// <summary>What a save came to, told where the others are told; a question opens the row's, a write closes it.</summary>
        private void Saved(TextEditRowState row, EditorSave saved, string newValue, string tag, object component, Dictionary<int, string> numbers)
        {
            if (saved.Question.HasValue)
            {
                Ask(row, saved.Question, saved.Edit);
                _statusLabel.Say(EditorQuestions.AnswerFirst);
                _statusLabel.Tone = Tone.Secondary;
                RefreshRow(row);
                return;
            }
            Ask(row, null, null);
            if (saved.NotSaved == null) Reopen(row);
            // 🔴 A refusal is SAID where the other refusals are (the Status line), and nothing else happens: no write to the
            // component, no « Saved! », no new tag on the row.
            if (saved.NotSaved != null)
            {
                _statusLabel.Say(saved.NotSaved);
                _statusLabel.Tone = Tone.Warning;
                RefreshRow(row);
                return;
            }

            // Apply immediately to the component, with the live numbers re-injected.
            // ⚠ TextTargets, not TypeHelper: the latter is the uGUI answer and does nothing
            // for a UI Toolkit element — the edit would be written to the file and never
            // appear, which reads as the save having failed. It says its own failures.
            TextTargets.Write(component, TextNormalization.RestoreNumbersFromPlaceholders(newValue, numbers));

            _statusLabel.Say(tag == "A" ? "AI translation applied" : "Saved!");
            _statusLabel.Tone = Tone.Success;
            row.TagChip.Retag(tag);
            RefreshRow(row);
        }

        private void Answered(TextEditRowState row, EditAnswer answer, FieldHandle input, string key, object component, Dictionary<int, string> numbers)
        {
            if (!row.Kept.HasValue) return;
            string newValue = input.Text;
            Saved(row, TranslatorCore.SaveFromEditor(key, newValue, row.KeptTag ?? "H", row.Kept, answer), newValue, row.KeptTag ?? "H", component, numbers);
        }

        /// <summary>Open the row's question (with the edit to keep), or close it with null.</summary>
        private static void Ask(TextEditRowState row, EditQuestion? question, LineEdit? kept)
        {
            row.Asked = question;
            row.Kept = kept;
            if (row.QuestionRow == null) return;
            row.QuestionRow.Visible = question.HasValue;
            if (question.HasValue) row.QuestionLabel?.Say(EditorQuestions.Words(question.Value));
        }

        /// <summary>
        /// True when the field holds something the file does not. The comparison is against the
        /// stored value read NOW, so a line the AI or the browser changed under an untouched field
        /// settles back to "nothing to save" on its own.
        /// </summary>
        private static bool HasUnsavedEdit(string key, string fieldText)
        {
            if (string.IsNullOrEmpty(fieldText)) return false;
            // No entry yet: the field was prefilled with the source text, so saving it verbatim
            // would file the source as its own translation — still nothing worth saving.
            string stored = TranslatorCore.GetTranslationShown(key) ?? key;
            return !string.Equals(fieldText, stored, StringComparison.Ordinal);
        }

        /// <summary>
        /// Grey out what would do nothing — Save while the field matches the file or holds a
        /// broken placeholder, Retranslate while an answer for that line is already on its way —
        /// and keep the line under the field in step with what is being typed.
        /// </summary>
        private void RefreshRow(TextEditRowState row)
        {
            if (row?.Input == null) return;

            string field = row.Input.Text ?? "";
            bool changed = HasUnsavedEdit(row.Key, row.Input.Text)
                           || (row.Edit.HasValue && EditorEdit.Changed(row.Edit.Value, TranslatorCore.EditorWorld()));

            // 🔴 **Said while it is being typed, not after the click.** A placeholder dropped or
            // duplicated cannot be saved — so the button goes grey the moment it happens and the
            // line under the field says which token and how many times. Making somebody press a
            // button to be told a refusal we already knew is the shape this project forbids: what
            // is known before the click is said before the click.
            //
            // ⚠ The first of the two is known from the KEY alone, before a character is typed: a
            // row whose key is the RTL pipeline's own display output can never be saved, whatever
            // is put in the field. It said so after the click, on a status line at the other end of
            // the panel; it now says so on the row, from the moment the row exists.
            //
            // ⚠ **And it is judged on what the field holds, not on whether it was touched**
            // (2026-09-19). A line saved earlier with a placeholder dropped used to say nothing
            // until somebody retyped it, so the one moment it mattered — coming back to check —
            // was the one moment it stayed quiet. The site marks such a row on sight; this is the
            // same rule reaching the same verdict. Save and Revert still key off `changed`: a row
            // nobody edited has nothing to save or put back, broken or not.
            string problem = EditChecks.Problem(row.Key, field);

            RefreshLinks(row);

            if (row.SaveBtn != null) row.SaveBtn.Enabled = changed && problem == null && !row.Asked.HasValue;

            // ⚠ Revert stays live on ANY change, broken text included: undoing is exactly what
            // somebody wants when they have just broken something, and greying it here would leave
            // them stuck with a field they cannot save and cannot put back.
            if (row.RevertBtn != null) row.RevertBtn.Enabled = changed;

            if (row.RetranslateBtn != null)
            {
                // Said BEFORE the click: a button the AI cannot answer is greyed, and hovering it says why (the same decision as the queue's door)
                var why = TranslatorCore.WhyNotAsk(row.Key, isOwnUI: false, needsAnswer: true, explicitRequest: true);
                row.RetranslateBtn.Enabled = !_pendingRetranslateRows.Contains(row) && why == AiRefusal.None;
                _helpZone?.Describe(row.RetranslateBtn, AiAsk.Say(why, TranslatorCore.LanguageConflict) ?? AiAsk.AskedForAnother);
            }

            if (row.PreviewLabel != null)
            {
                // One line under the field, two things it can say — and the problem wins, because
                // there is nothing useful to preview about a line the game would break on. A row of
                // its own for each would cost height per entry in a list that routinely holds a
                // dozen, and this panel was reported as too short.
                if (EditChecks.Show(row.PreviewLabel, problem)) return;

                row.PreviewLabel.Tone = Tone.Secondary;

                // Shown only when there is markup THIS label interprets. On a plain line the
                // preview would repeat the field word for word — and so it did on a line holding
                // <u>, which the panel's UI.Text does not render (2026-10-09): the field showed up
                // between the source and a second copy of itself. RichTextIndexMap is the mod's
                // statement of what that generator strips.
                bool worthShowing = TextShaping.RichTextIndexMap.Build(field, out _) != null;
                row.PreviewLabel.Visible = worthShowing;
                if (worthShowing)
                {
                    // The only place in this row where markup is meant to be interpreted. Numbers
                    // are put back too, so this is the line as the game would draw it right now.
                    row.PreviewLabel.Show(TextNormalization.RestoreNumbersFromPlaceholders(field, row.LiveNumbers));
                }
            }
        }

        /// <summary>
        /// Ask the AI for another translation of this line. It PROPOSES: nothing is written, the
        /// answer lands in the field and waits for Save — which is why there is no confirmation
        /// step and nothing to lose if it goes wrong.
        /// </summary>
        private void StartRetranslate(TextEditRowState row)
        {
            if (row == null) return;
            if (!_pendingRetranslateRows.Contains(row))
                _pendingRetranslateRows.Add(row);
            _askedKeys.Add(row.Key);

            if (!TranslatorCore.RemoveTranslationForRetranslate(row.Key, storeResult: false))
            {
                _pendingRetranslateRows.Remove(row);
                _askedKeys.Remove(row.Key);
                _statusLabel.Say("Could not ask the AI — check the backend in Options");
                _statusLabel.Tone = Tone.Error;
                row.TagChip.Retag(TranslatorCore.GetTranslationTag(row.Key));
                RefreshRow(row);
                return;
            }

            _statusLabel.Say("Asking the AI for another translation...");
            _statusLabel.Tone = Tone.Accent;
            // ⚠ The chip keeps the tag the line still HAS while the AI is asked. It used to read
            // `[AI...]`, which announced a provenance the line had not been given yet — and if the
            // request failed, that was simply false. The status line above says what is happening.
            RefreshRow(row);
        }

        /// <summary>
        /// A retranslation ended. Raised on the WORKER thread — everything below touches Unity
        /// objects, so it hops to the main thread first.
        /// </summary>
        private void OnRetranslateFinished(string key, string value, RetranslateOutcome outcome)
        {
            TranslatorUIManager.RunOnMainThread(() => ApplyRetranslateResult(key, value, outcome));
        }

        private void ApplyRetranslateResult(string key, string value, RetranslateOutcome outcome)
        {
            // Somebody else's request: not this panel's to report.
            if (!_askedKeys.Remove(key)) return;

            var rows = _pendingRetranslateRows.FindAll(r => r.Key == key);
            if (rows.Count == 0)
            {
                // The rows were destroyed while the AI was answering — another element was clicked,
                // or the selection was cleared. The proposal has nowhere to land and, being a
                // proposal, was never written anywhere: it is simply lost. Said out loud rather
                // than dropped in silence; nothing is damaged, but "I asked and got nothing" must
                // have an explanation somewhere.
                TranslatorCore.LogInfo("[Retranslate] Answer arrived after its row was gone — proposal discarded");
                return;
            }
            _pendingRetranslateRows.RemoveAll(r => r.Key == key);

            bool proposed = outcome == RetranslateOutcome.Replaced && value != null;

            foreach (var row in rows)
            {
                // The row may have been destroyed since (another element was clicked)
                if (row.Input == null || row.SourceField == null) continue;

                if (proposed)
                {
                    // Into the FIELD, not into the file and not onto the game screen. Remembered
                    // so that accepting it untouched can be filed as A rather than as human work.
                    row.AiProposal = value;
                    row.Input.Text = value;
                }

                row.TagChip.Retag(TranslatorCore.GetTranslationTag(key));
                RefreshRow(row);
            }

            switch (outcome)
            {
                case RetranslateOutcome.Replaced:
                    _statusLabel.Say("New translation proposed — Save to keep it, Revert to drop it");
                    _statusLabel.Tone = Tone.Success;
                    break;
                case RetranslateOutcome.Unchanged:
                    _statusLabel.Say("The AI gave the same translation again — nothing changed");
                    _statusLabel.Tone = Tone.Warning;
                    break;
                default:
                    _statusLabel.Say("The AI returned nothing — the line is untouched");
                    _statusLabel.Tone = Tone.Error;
                    break;
            }
        }

        #endregion

        private void OnStopClicked()
        {
            SetActive(false);

            // Back to the parameters window, on the tab this mode came from
            Intents.OpenTranslationParameters(
                _currentMode == InspectorMode.BitmapReplace ? ParametersTab.Images
                : _currentMode == InspectorMode.FontOverride ? ParametersTab.FontOverrides
                : _currentMode == InspectorMode.TextEdit ? ParametersTab.Tools
                : ParametersTab.Exclusions);
        }
    }
}
