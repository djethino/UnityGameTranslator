using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UniverseLib.UI;
using UniverseLib.UI.Models;
using UniverseLib.UI.Panels;
using UnityGameTranslator.Core.UI.Components;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.UI.Panels
{
    /// <summary>
    /// Base class for all translator panels.
    /// Provides consistent sizing and centering behavior similar to the old IMGUI windows.
    /// Uses UIStyles for centralized theming.
    /// </summary>
    public abstract partial class TranslatorPanelBase : PanelBase, IScreen
    {
        // ── The screen the router sees ──────────────────────────────────────────
        // Registered under a ScreenId by the manager; the router never holds the panel itself.
        bool IScreen.Visible => _reportedVisible;
        void IScreen.Show() => SetActive(true);
        void IScreen.Hide() => SetActive(false);

        /// <summary>
        /// What this panel has told the router, which is the state AS ASKED, not as drawn. A close
        /// asked for from inside a click is deferred a frame by PanelBase (so the click finishes on
        /// a button that still exists); the router hears it at once, as the panel's own SetActive
        /// override used to act on it — so what the router puts back (the Main behind the
        /// inspector) is on screen BEFORE whatever the closing act opens next comes on top of it.
        /// Reported once per change: the drag handle calls SetActive(true) every frame.
        /// A panel is born active (PanelBase), and CreatePanels hides them all.
        /// </summary>
        private bool _reportedVisible = true;

        /// <summary>Raised when the state as asked changed, whichever road asked — see _reportedVisible.</summary>
        public event Action<IScreen, bool> VisibilityChanged;

        // ── One window: the three sections share one rectangle (analyse/fenetre-unique-sections.md) ──

        /// <summary>True for Translation, Translation Tools and Mod Options — the sections of the one window.</summary>
        protected virtual bool IsWindowSection => false;

        /// <summary>True for the section whose declared size is the one window's default (Translation Tools, decided 2026-10-11).</summary>
        protected virtual bool GivesSectionDefaultSize => false;

        /// <summary>One window: this panel is drawn in the rectangle the three sections share.</summary>
        protected bool SharesSectionRect => IsWindowSection && Intents.OneWindow;

        /// <summary>
        /// This opening puts the panel in place of another section of the same window: what it
        /// keeps then is the choices it held, unapplied (decided 2026-10-11) — an opening with the
        /// window closed starts afresh, as every window does.
        /// </summary>
        protected bool ShownInPlaceOfAnotherSection => IsWindowSection && Intents.SwitchingSections;

        /// <summary>
        /// This opening keeps what the section shows instead of reading it again: put up in place
        /// of another section AND holding unapplied choices. ⚠ Both: a section never filled, or one
        /// with nothing waiting, reads afresh like any window (2026-10-14: the Fonts tab came up
        /// with empty lists on the first switch to it).
        /// </summary>
        protected bool KeepsHeldChoices => ShownInPlaceOfAnotherSection && PendingChanges > 0;

        /// <summary>The window preference the three sections share, beside each panel's own.</summary>
        private const string SectionsPreference = "Sections";

        /// <summary>
        /// The one window's rectangle as a section last held it — anchors, pivot, position and
        /// size together. 🔴 **All five, never a size alone** (2026-10-14: the window jumped wider
        /// at every grab of its edge). The dragger resizes by moving the ANCHORS, so a sizeDelta
        /// means nothing without the anchors it was read under; the three sections hang from the
        /// same canvas, so the same five values are the same rectangle.
        /// </summary>
        private struct SectionLayout
        {
            public Vector2 AnchorMin, AnchorMax, Pivot, Position, SizeDelta;
            public static SectionLayout Of(RectTransform r) => new SectionLayout
            { AnchorMin = r.anchorMin, AnchorMax = r.anchorMax, Pivot = r.pivot, Position = r.anchoredPosition, SizeDelta = r.sizeDelta };
            public void ApplyTo(RectTransform r)
            { r.anchorMin = AnchorMin; r.anchorMax = AnchorMax; r.pivot = Pivot; r.sizeDelta = SizeDelta; r.anchoredPosition = Position; }
        }

        /// <summary>The rectangle a section last held, once one has been shown.</summary>
        private static SectionLayout? _sectionLayout;
        private static Vector2 _sectionDefaultSize;

        /// <summary>The name its position and size are saved under.</summary>
        private string PreferenceName => SharesSectionRect ? SectionsPreference : Name;

        /// <summary>
        /// Puts this section in the one window's rectangle: the one the last section held, else
        /// the saved size and position, else the default size at the centre. Never under this
        /// panel's own minimum, never past the screen.
        ///
        /// ⚠ Called on the panel's real hidden → shown change only: SetActive(true) also arrives
        /// on every frame the window's edge is held, and taking the rectangle there undid the
        /// person's drag at each frame (2026-10-14).
        /// </summary>
        private void TakeSectionRect()
        {
            if (Rect == null) return;
            _isProgrammaticResize = true;
            try
            {
                if (_sectionLayout.HasValue) _sectionLayout.Value.ApplyTo(Rect);
                else
                {
                    // A saved position is read from the centre of the canvas, as every window's is.
                    Rect.anchorMin = Rect.anchorMax = Rect.pivot = new Vector2(0.5f, 0.5f);
                    var size = DefaultSectionSize();
                    var position = Vector2.zero;
                    var prefs = TranslatorCore.Config.window_preferences;
                    if (prefs.panels.TryGetValue(SectionsPreference, out var pref) && SavedOnThisScreen(pref, prefs))
                    {
                        if (pref.hasPosition) position = new Vector2(pref.x, pref.y);
                        if (pref.userResized && pref.width > 0 && pref.height > 0) size = new Vector2(pref.width, pref.height);
                    }
                    Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, size.x);
                    Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, size.y);
                    Rect.anchoredPosition = position;
                }
                float width = Mathf.Min(Math.Max(Rect.rect.width, MinWidth), UIStyles.CalculateMaxPanelWidth(CanvasSize.x));
                float height = Mathf.Min(Math.Max(Rect.rect.height, MinPanelHeight), TallestOnCanvas);
                if (Math.Abs(Rect.rect.width - width) > 0.5f) Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, width);
                if (Math.Abs(Rect.rect.height - height) > 0.5f) Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height);
                EnsureValidPosition();
                UpdateDraggerCache();
            }
            finally { _isProgrammaticResize = false; }
            _sectionLayout = SectionLayout.Of(Rect);
        }

        /// <summary>
        /// The one window's size before anybody sizes it: as tall as the screen holds — what
        /// Translation Tools took as a window of its own, its lists asking for every row — and a
        /// quarter wider than tall, never under Translation Tools' declared size (decided 2026-10-11,
        /// user 2026-10-14: « plus grande et plus large par défaut, on a de la place à l'écran »).
        /// Measured on the canvas, the space the window is laid out in, not on the screen's pixels.
        /// </summary>
        private Vector2 DefaultSectionSize()
        {
            var floor = _sectionDefaultSize != Vector2.zero ? _sectionDefaultSize : new Vector2(PanelWidth, PanelHeight);
            var canvas = CanvasSize;
            float height = Math.Max(floor.y, UIStyles.CalculateMaxPanelHeight(canvas.y));
            float width = Mathf.Min(UIStyles.CalculateMaxPanelWidth(canvas.x), Math.Max(floor.x, height * 1.25f));
            return new Vector2(width, height);
        }

        /// <summary>
        /// Where the window's centre is on the canvas, whatever its anchors and pivot — what a place
        /// is saved and compared as. ⚠ Not anchoredPosition: the dragger resizes by moving the
        /// anchors, after which anchoredPosition is measured from somewhere else, and a place saved
        /// that way came back anywhere. Restored under centred anchors, it is the anchoredPosition.
        /// </summary>
        private Vector2 CentreOnCanvas =>
            (Vector2)Rect.localPosition + Vector2.Scale(new Vector2(0.5f, 0.5f) - Rect.pivot, Rect.rect.size);

        /// <summary>
        /// A saved place and size belong to the screen they were taken on. One saved before each
        /// window carried its own screen is judged by the screen saved last, all it has.
        /// </summary>
        private static bool SavedOnThisScreen(WindowPreference pref, WindowPreferences prefs)
        {
            int width = pref.screenWidth > 0 ? pref.screenWidth : prefs.screenWidth;
            int height = pref.screenHeight > 0 ? pref.screenHeight : prefs.screenHeight;
            return width <= 0 || height <= 0 || (width == Screen.width && height == Screen.height);
        }

        /// <summary>The one window was moved or resized through this section: the other two follow.</summary>
        private void NoteSectionRect()
        {
            if (!SharesSectionRect || Rect == null) return;
            _sectionLayout = SectionLayout.Of(Rect);
        }

        /// <summary>The one window takes this section's rectangle — when the layout is switched to one window.</summary>
        internal void GiveSectionRect()
        {
            if (Rect == null) return;
            _sectionLayout = SectionLayout.Of(Rect);
        }

        /// <summary>
        /// The cross of a section of the one window closes the window, and with it the choices
        /// the other sections hold: asked first (Intents.LeaveWindow). A section with choices of
        /// its own says what its cross does with them (Translation Tools, Mod Options).
        /// </summary>
        protected override void OnClosePanelClicked()
        {
            if (IsWindowSection) Intents.LeaveWindow(this, () => base.OnClosePanelClicked(), ownDiscarded: true);
            else base.OnClosePanelClicked();
        }

        /// <summary>
        /// The section's body arriving, the title bar left still: each block under the title
        /// grows in as a tab's content does (Appearances.Block — the same slight movement).
        /// </summary>
        private void ArriveUnderTitle()
        {
            if (ContentRoot == null) return;
            var root = ContentRoot.transform;
            for (int i = 0; i < root.childCount; i++)
            {
                var child = root.GetChild(i).gameObject;
                if (child == TitleBar || !child.activeSelf) continue;
                Components.Appearances.Block(child);
            }
        }

        /// <summary>The rectangle on screen this window occupies, for what is drawn beside it (the section bar).</summary>
        internal RectTransform WindowRect => Rect;

        /// <summary>Whether its showing plays the arrival movement (Appearances.Panel). The section bar's follows its section.</summary>
        protected virtual bool ArrivesOnItsOwn => true;

        /// <summary>How many of its choices wait for Apply — what the section bar writes after its name. None by default.</summary>
        public virtual int PendingChanges => 0;

        /// <summary>
        /// The scrollable body with its fixed footer — the skeleton every ordinary panel is built
        /// on: content scrolls if needed while the buttons stay at the bottom. Handed to the panel
        /// as hosts by <see cref="Layout"/>.
        /// </summary>
        private void BuildScrollableLayout(int cardWidth, out Host scrollContent, out Host buttonRow)
        {
            // Register panel root EARLY for hierarchy-based own UI detection
            // This must happen before any child components are created
            EnsurePanelRootRegistered();
            UIStyles.CreateScrollablePanelLayout(ContentRoot, out GameObject scroll, out GameObject footer, cardWidth);

            if (HasFlexibleContent)
            {
                ConfigureScrollContentForFlex(scroll);
            }

            scrollContent = new Host(scroll);
            buttonRow = new Host(footer);
        }

        /// <summary>
        /// The contextual help bar, pinned between the scroll area and the footer buttons. The
        /// zone translates its own label as it writes it (the code owns that Text), so there is
        /// nothing to register here.
        /// </summary>
        private Components.HelpZone BuildHelpZone(Host buttonRow, string defaultText)
        {
            var footer = buttonRow?.Object;
            var helpZone = new Components.HelpZone();
            var parent = footer != null ? footer.transform.parent.gameObject : ContentRoot;
            helpZone.CreateUI(parent, defaultText);

            // Pin the bar just above the footer buttons
            if (footer != null && helpZone.Root != null)
                helpZone.Root.transform.SetSiblingIndex(footer.transform.GetSiblingIndex());

            return helpZone;
        }

        /// <summary>
        /// A fixed (non-scrolling) header container pinned between the title bar and the scroll
        /// area — the top mirror of the HelpZone/footer pattern. As a direct child of ContentRoot
        /// it is automatically counted as chrome by MeasureChromeHeight.
        /// </summary>
        private Host BuildFixedHeader(string name)
        {
            var header = UIFactory.CreateVerticalGroup(ContentRoot, name, false, false, true, true,
                UIStyles.ElementSpacing, default, Color.clear);
            UIFactory.SetLayoutElement(header, flexibleWidth: 9999, flexibleHeight: 0);

            // Pin right above the scroll view
            var scroll = TransformFind.Path(ContentRoot.transform, "PanelScroll");
            if (scroll != null)
                header.transform.SetSiblingIndex(scroll.GetSiblingIndex());

            return new Host(header);
        }

        /// <summary>
        /// Wires the scroll content so its flexibleHeight children grow with the panel while
        /// the global panel scroll still kicks in when the content overflows.
        ///
        /// Default layout uses ContentSizeFitter in PreferredSize mode, which sets
        /// scrollContent.height = sum(children.preferredHeight) and IGNORES flexibleHeight.
        /// Result: enlarging the panel just adds empty space at the bottom — flexible
        /// children (TextEdit list, ConflictScroll, etc.) never see the extra room.
        ///
        /// Fix: attach a UniverseLib.UI.Widgets.FillViewportHeight component that pushes
        /// LayoutElement.preferredHeight = viewport.rect.height each frame, so
        /// LayoutUtility.GetPreferredHeight returns max(viewport_height, children_height):
        ///   - small content → preferredHeight = viewport → flex children expand
        ///   - large content → preferredHeight = children → global scroll still works
        ///
        /// Also enable childForceExpandHeight on the VLG so the extra room actually
        /// reaches the flexible child instead of staying in unused vertical space.
        /// </summary>
        private void ConfigureScrollContentForFlex(GameObject scrollContent)
        {
            if (scrollContent == null) return;

            UniverseLib.UI.UIFactory.AttachFillViewportHeight(scrollContent);

            var vlg = scrollContent.GetComponent<VerticalLayoutGroup>();
            if (vlg != null)
            {
                vlg.childForceExpandHeight = true;
                // Static elements stack from the top; the flexible child takes the trailing space.
                vlg.childAlignment = TextAnchor.UpperCenter;
            }
        }

        /// <summary>
        /// Ensures this panel's root is registered for hierarchy-based own UI detection.
        /// Call this before creating any child components if not using CreateScrollablePanelLayout.
        /// </summary>
        protected void EnsurePanelRootRegistered()
        {
            if (UIRoot != null && !_panelRootRegistered)
            {
                TranslatorCore.RegisterPanelRoot(UIRoot);
                _panelRootRegistered = true;
            }
        }

        private bool _panelRootRegistered = false;

        // ⚠ The measurement itself is the state. A companion flag recorded that it had been taken
        // and was never read by anything — the height being above zero says the same thing, and
        // said it correctly, so the flag was a second answer to a question already answered.
        private float _tallestTabContentHeight;

        /// <summary>
        /// Run work that spreads over frames — a scan that hands the frame back on a budget,
        /// rather than one that freezes the game until it is done.
        ///
        /// ⚠ **The one door a panel has to a coroutine.** A panel may not name UniverseLib
        /// (UiBoundaryChecks refuses a qualified name there); the base may, and does, which is
        /// why the passage belongs here rather than being worked around at the call site.
        /// </summary>
        protected static void RunOverFrames(System.Collections.IEnumerator work)
        {
            if (work == null) return;
            UniverseLib.RuntimeHelper.StartCoroutine(work);
        }

        /// <summary>The rendering half of <see cref="KeepPanelHeightAcrossTabs"/>: the wait is a coroutine.</summary>
        private void StartMeasuringTallestTab(TabBar tabBar)
        {
            // 🔴 **Not again when the section only replaces another** (2026-10-22, measured): the
            // measure switches every tab on and lays them all out — 100 ms frames on Translation
            // Tools, four frames into its arrival — to hold a height the window already holds.
            // Measured once, it is measured again at the window's real openings, as before.
            if (ShownInPlaceOfAnotherSection && _measuredTabBars.Contains(tabBar)) return;
            _measuredTabBars.Add(tabBar);
            UniverseLib.RuntimeHelper.StartCoroutine(MeasureTallestTab(tabBar));
        }

        /// <summary>The tab bars measured at least once (StartMeasuringTallestTab).</summary>
        private readonly HashSet<TabBar> _measuredTabBars = new HashSet<TabBar>();

        private System.Collections.IEnumerator MeasureTallestTab(TabBar tabBar)
        {
            // Layouts are not calculated until the panel has been visible for a few frames
            yield return null;
            yield return null;
            yield return null;

            if (tabBar == null || tabBar.ContentContainer == null) yield break;

            float tallest = tabBar.MeasureMaxContentHeight();
            if (tallest <= 0) yield break;

            // The LARGEST of everything measured so far, so a panel with nested tab bars — the
            // font settings sit behind their own row of tabs — is held by whichever of them
            // needs the most room. Switching any of them then leaves the window where it was.
            if (tallest <= _tallestTabContentHeight) yield break;

            _tallestTabContentHeight = tallest;
            RecalculateSize();
        }

        // Track if we've shown the backdrop for this panel
        private bool _backdropShown = false;

        // Track previous position/size for change detection
        private Vector2 _lastSavedPosition;
        private Vector2 _lastSavedSize;
        private bool _hasLastSavedValues;

        // Track if initial sizing is complete (don't save during construction)
        private bool _initialSizingComplete;

        // Track if we need to do sizing on first show (deferred from init to when panel is visible)
        private bool _needsFirstShowSizing = true;

        // Track the dynamically calculated size (to preserve across SetDefaultSizeAndPosition calls)
        private Vector2 _dynamicSize;
        private bool _hasDynamicSize;

        // Content measurement cache
        private float _measuredContentHeight;
        private bool _contentMeasured;

        // Flag to ignore OnPanelResized during programmatic resizes
        private bool _isProgrammaticResize;

        // True once the panel wears a size the USER picked (restored from preferences or set by
        // dragging). Dynamic sizing must not overwrite it. Cleared by ResetWindowPreferences.
        private bool _userChoseSize;

        // Every constructed panel, so "Reset Window Positions" can act on the
        // LIVE windows immediately instead of only clearing the saved config
        private static readonly List<TranslatorPanelBase> _livePanels = new List<TranslatorPanelBase>();

        /// <summary>
        /// Re-center and re-size every live panel to its defaults, right now.
        /// Called by the Options "Reset Window Positions" button after it
        /// clears the persisted preferences — the visible windows must move
        /// at runtime, not on the next game launch.
        /// </summary>
        public static void ResetAllLiveWindows()
        {
            _livePanels.RemoveAll(p => p == null || p.Rect == null);
            // The one window's rectangle goes too: its default is computed again (DefaultSectionSize).
            _sectionLayout = null;
            foreach (var panel in _livePanels)
            {
                try { panel.ResetWindowToDefaults(); }
                catch (Exception e) { TranslatorCore.LogWarning($"[Panels] Reset failed for {panel.Name}: {e.Message}"); }
            }
        }

        /// <summary>
        /// Back to the default placement: centered, user resize dropped
        /// (the dynamically computed size is content-driven, it is kept),
        /// tracking refreshed so the reset state is not re-saved as a move.
        /// </summary>
        private void ResetWindowToDefaults()
        {
            if (!UsesCenterAnchors) return;

            // One window: the section up takes the default rectangle again; a hidden one takes it
            // when it comes up.
            if (SharesSectionRect)
            {
                if (Enabled) TakeSectionRect();
                return;
            }

            // Hand the panel back to dynamic sizing, otherwise the reset would keep the very
            // size the user asked to drop.
            _userChoseSize = false;

            // And throw away the size that came WITH it. "Back to default" means the default is
            // computed again, not that an old measurement is replayed — and this button reaches
            // every window at once, including those never opened in this session, whose layouts
            // had no measurable size when they were last measured. Replaying that gave a window
            // squashed to nothing the next time it was opened.
            //
            // A hidden panel is not measured here: it has no size to measure while hidden.
            // Clearing the flags is enough — the show path measures it properly.
            _contentMeasured = false;
            if (UIRoot != null && UIRoot.activeInHierarchy)
            {
                CalculateAndApplyOptimalSize();
            }
            else
            {
                _hasDynamicSize = false;
            }

            // SetDefaultSizeAndPosition restores anchors/pivot (user resizes
            // shift anchors), re-applies the default or dynamic size, centers
            // the panel and clamps it back on screen
            SetDefaultSizeAndPosition();

            _lastSavedPosition = CentreOnCanvas;
            _lastSavedSize = new Vector2(Rect.rect.width, Rect.rect.height);
            _hasLastSavedValues = true;
        }

        /// <summary>
        /// Updates the dragger's resize cache without triggering the user resize save.
        /// Use this for programmatic size changes.
        /// </summary>
        private void UpdateDraggerCache()
        {
            // 🔴 Never while the grip is held: OnEndResize ENDS the resize in progress — the
            // cursor turned back to an arrow at the click and nothing was grabbed (2026-10-09).
            // The user's own release refreshes the cache.
            if (Dragger != null && !UserIsResizing)
            {
                // Scoped, not one-shot: OnEndResize raises OnFinishResize synchronously, so the
                // handler sees the flag while it runs. Clearing it here rather than in the handler
                // matters because this also runs BEFORE LateConstructUI subscribes — with nobody
                // listening the flag would stay armed and swallow the user's next real resize,
                // which then never got saved and reverted to the dynamic size on reopen.
                _isProgrammaticResize = true;
                try { Dragger.OnEndResize(); }
                finally { _isProgrammaticResize = false; }
            }
        }

        // Use center anchor
        public override Vector2 DefaultAnchorMin => new(0.5f, 0.5f);
        public override Vector2 DefaultAnchorMax => new(0.5f, 0.5f);
        public override bool CanDragAndResize => true;

        /// <summary>
        /// Maximum height for resize - based on content height.
        /// This is checked by UniverseLib during resize to prevent extending beyond content.
        /// For panels with HasFlexibleContent = true, we cap at screen height instead so
        /// the user can drag the bottom edge down to give the scroll list more visible rows.
        /// </summary>
        public override int MaxHeight
        {
            get
            {
                if (!UseDynamicSizing) return int.MaxValue;
                if (!_contentMeasured) MeasureContentHeight();
                int measured = Mathf.RoundToInt(_measuredContentHeight);
                if (HasFlexibleContent)
                {
                    // Allow the user to extend the panel up to the canvas height minus a small
                    // safety margin so the bottom resize handle stays grabbable.
                    int canvasCap = Mathf.Max(measured, Mathf.FloorToInt(CanvasSize.y) - 60);
                    return canvasCap;
                }
                return measured;
            }
        }

        /// <summary>
        /// Clamp the panel inside the screen so the title bar (top of the panel) can
        /// always be grabbed for dragging. Without this the UniverseLib default lets pos.y
        /// reach halfH, which with our (0.5, 0.5) pivot puts the title bar entirely above
        /// the screen edge and makes the panel impossible to move again.
        /// Non-centered panels (StatusOverlay) keep the original UniverseLib behavior.
        /// </summary>
        public override void EnsureValidPosition()
        {
            if (!UsesCenterAnchors)
            {
                base.EnsureValidPosition();
                return;
            }

            Vector3 pos = Rect.localPosition;
            // localPosition is in canvas-local pixels, not screen pixels — the CanvasScaler
            // (referenceResolution 1920x1080, Expand mode) means Screen.width/height differs
            // from the canvas logical size in fullscreen ≠ 1080p, in windowed mode, or on HiDPI.
            // The canvas root rect is the right source of truth for clamping localPosition.
            var rootRect = Owner.RootRect.rect;
            float halfW = rootRect.width * 0.5f;
            float halfH = rootRect.height * 0.5f;
            float halfPanelW = Rect.rect.width * 0.5f;
            float halfPanelH = Rect.rect.height * 0.5f;
            // Minimum reachable slice of the panel on the side/bottom edges —
            // overflowing there is allowed (and useful), as long as enough of
            // the panel stays grabbable
            const float GrabMargin = 50f;

            // X: leave at least GrabMargin px of the panel inside the screen on each side.
            // 🔴 One window: the section bar hangs off the left edge and is the only way to the other
            // sections, so the left edge is held like the top — the bar never leaves the screen
            // (user, 2026-10-15: « on bloque comme en haut ? »). It overlaps the window by a pixel.
            float barWidth = SharesSectionRect ? Intents.SectionBarWidth : 0f;
            float leftmost = barWidth > 0f ? -halfW + barWidth - 1f + halfPanelW : -halfW + GrabMargin - halfPanelW;
            pos.x = Mathf.Clamp(pos.x, leftmost, Mathf.Max(leftmost, halfW - GrabMargin + halfPanelW));

            // Y, top edge: the panel top may touch the screen edge exactly (no dead band)
            // but never pass above it — the title bar is the only way to move the panel.
            // Y, bottom edge: keep at least GrabMargin px of the panel's top (where the
            // title bar lives) above the bottom edge; the rest may overflow below.
            pos.y = Mathf.Clamp(pos.y, -halfH + GrabMargin - halfPanelH, halfH - halfPanelH);

            Rect.localPosition = pos;
        }

        protected TranslatorPanelBase(UIBase owner) : base(owner)
        {
            _livePanels.Add(this);
        }

        /// <summary>
        /// The window's width as laid out, or the declared one before any layout has run — what the
        /// title's scope strip reasons from when its own row cannot answer yet.
        /// </summary>
        private float WindowWidth()
        {
            return Rect != null && Rect.rect.width > 1f ? Rect.rect.width : PanelWidth;
        }

        /// <summary>
        /// The window's height as laid out, or zero before any layout has run.
        ///
        /// ⚠ Zero rather than the declared height, and that is the useful answer: a panel asking
        /// how much room it has before it has any should be told it does not know, not handed a
        /// figure that will be wrong. What reads this (ListShares) treats zero as "not measured"
        /// and falls back to giving each list its own content.
        ///
        /// ⚠ Here rather than in a panel because Rect is an engine type: a panel holds handles and
        /// numbers, never a RectTransform — see UiBoundaryChecks rule 1.
        /// </summary>
        protected float WindowHeight()
        {
            return Rect != null && Rect.rect.height > 1f ? Rect.rect.height : 0f;
        }

        /// <summary>
        /// Override ConstructUI to use construction mode.
        /// This ensures all text created during panel construction is skipped from translation,
        /// preventing race conditions where texts are queued before we can register them.
        /// </summary>
        public override void ConstructUI()
        {
            // Enter construction mode BEFORE any UI is created
            // This makes ShouldSkipTranslation return true for all components during construction
            TranslatorCore.EnterConstructionMode();

            try
            {
                // Call base which creates title bar, content root, etc.
                base.ConstructUI();

                // Title bar and close button text are created by base.ConstructUI()
                // Register them as excluded so they're never translated even after construction mode ends
                // Note: We iterate manually to avoid IL2CPP issues with generic GetComponentsInChildren<T>
                if (TitleBar != null)
                {
                    ExcludeAllTextComponents(TitleBar.transform);
                }
            }
            finally
            {
                // Always exit construction mode, even if an exception occurs
                TranslatorCore.ExitConstructionMode();
            }
        }

        /// <summary>
        /// Recursively excludes all Text components from translation.
        /// Uses manual iteration to avoid IL2CPP issues with generic GetComponentsInChildren.
        /// </summary>
        private void ExcludeAllTextComponents(Transform parent)
        {
            if (parent == null) return;

            // Check this object for Text component
            var text = parent.GetComponent<UnityEngine.UI.Text>();
            if (text != null)
                TranslatorCore.RegisterExcluded(text);

            // Recursively check all children
            for (int i = 0; i < parent.childCount; i++)
            {
                ExcludeAllTextComponents(parent.GetChild(i));
            }
        }

        public override void SetActive(bool active)
        {
            // Handle backdrop
            if (UseBackdrop)
            {
                if (active && !_backdropShown)
                {
                    UIStyles.ShowBackdrop(Owner);
                    _backdropShown = true;
                }
                else if (!active && _backdropShown)
                {
                    UIStyles.HideBackdrop();
                    _backdropShown = false;
                }
            }

            base.SetActive(active);

            // ⚠ A body cannot be measured while hidden, and a redraw may have happened meanwhile:
            // forgetting the last size makes the tick ask BodySized again on the first shown frame.
            if (active) _lastBodySize = Vector2.zero;

            // The same for the tremble watch: what it saw before the window was hidden says
            // nothing about the window shown now.
            if (active) _tremble.Reset();

            // One window: the section is drawn where the window is, at its size — the panel's own
            // sizing (first show, content) never runs there. Taken on the real change to shown
            // only: this also runs on every frame the window's edge is held (TakeSectionRect).
            if (active && SharesSectionRect)
            {
                _needsFirstShowSizing = false;
                _initialSizingComplete = true;
                if (!_reportedVisible) TakeSectionRect();
            }
            // Dynamic sizing on FIRST SHOW - this is when Unity's layout is actually calculated
            else if (active && _needsFirstShowSizing && UseDynamicSizing)
            {
                _needsFirstShowSizing = false;
                UniverseLib.RuntimeHelper.StartCoroutine(DelayedFirstShowSizing());
            }
            else if (active && _initialSizingComplete)
            {
                // Every reopen re-clamps: covers resolution changes that
                // happened while the panel was hidden
                EnsureValidPosition();
            }

            if (_reportedVisible != active)
            {
                _reportedVisible = active;

                // ⚠ Here and nowhere else: this is the one place that knows a panel really changed
                // state. SetActive(true) arrives on every frame the drag handle is held, and
                // playing the movement on each would hold the panel at 96% for the whole drag.
                // One window: a section in place of another is the same window, nothing arrives;
                // the section bar follows its section's movement (TickSectionBar), none of its own.
                if (active && ArrivesOnItsOwn && !ShownInPlaceOfAnotherSection) Components.Appearances.Panel(UIRoot);
                // A section in place of another: the window stays, its title bar and the section bar
                // with it; what is under the title arrives as a tab's content does (TabBar).
                else if (active && ShownInPlaceOfAnotherSection) ArriveUnderTitle();
                if (active && TranslatorCore.DebugMode)
                    TranslatorCore.LogDebug($"[Focus] frame {Time.frameCount}: {Name} shown ({(ShownInPlaceOfAnotherSection ? "in place of another section" : ArrivesOnItsOwn ? "arriving" : "placed")})");

                VisibilityChanged?.Invoke(this, active);
            }
        }

        /// <summary>
        /// Calculates and applies optimal size on first show, when Unity's layout is properly calculated.
        /// </summary>
        private System.Collections.IEnumerator DelayedFirstShowSizing()
        {
            // Wait for Unity's layout system to fully calculate (panel is now active)
            yield return null;
            yield return null;

            // Force layout rebuild now that panel is visible
            if (ContentRoot != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(ContentRoot.GetComponent<RectTransform>());
            }

            yield return null;

            // Now measure and apply optimal size
            _contentMeasured = false;
            CalculateAndApplyOptimalSize();
            EnsureValidPosition();

            // Update tracking values
            _lastSavedPosition = CentreOnCanvas;
            _lastSavedSize = new Vector2(Rect.rect.width, Rect.rect.height);
            _hasLastSavedValues = true;
            _initialSizingComplete = true;

            UpdateDraggerCache();
        }

        /// <summary>
        /// How tall the scrolling body is right now, in pixels — zero until the layout has run.
        ///
        /// 🔴 **The room, measured, and the only honest source for it.** A screen that has to divide
        /// its height between several lists cannot ask the engine to do it — uGUI has a minimum, a
        /// preferred and a flexible height and NO maximum, so a flexible child grows without bound
        /// and a preferred height holding the whole content makes this very scroll area grow to the
        /// sum of them: a scrollbar around the screen, on top of the one inside each list. It was
        /// reported exactly like that, twice. So such a screen works the heights out — from this,
        /// which is a measurement, never from a guess at what the room probably is.
        /// </summary>
        protected float BodyHeight
        {
            get
            {
                if (ContentRoot == null) return 0f;

                var scroll = TransformFind.Path(ContentRoot.transform, "PanelScroll");
                var rect = scroll != null ? scroll.GetComponent<ScrollRect>() : null;
                var viewport = rect != null ? rect.viewport : null;

                return viewport != null ? viewport.rect.height : 0f;
            }
        }

        /// <summary>
        /// What the body's content comes to on its own, in pixels — what it would need if nothing
        /// scrolled.
        ///
        /// ⚠ **The fill is neutralised for the length of the measurement.** A flexible panel carries
        /// a FillViewportHeight that writes the CURRENT viewport height into the content's preferred
        /// height every frame, so measuring with it live answers max(viewport, children): it can
        /// never come back smaller than the body, and therefore can never say how much room is going
        /// spare — which is the one thing it is asked. <c>MeasureContentHeight</c> neutralises it for
        /// the same reason, and had to learn it the same way.
        /// </summary>
        protected float BodyContentHeight
        {
            get
            {
                if (ContentRoot == null) return 0f;

                var fitter = ContentRoot.GetComponentInChildren<ContentSizeFitter>();
                if (fitter == null) return 0f;

                var rect = fitter.gameObject.GetComponent<RectTransform>();
                if (rect == null) return 0f;

                var element = fitter.gameObject.GetComponent<LayoutElement>();
                float saved = element != null ? element.preferredHeight : -1f;
                if (element != null) element.preferredHeight = -1f;

                try
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
                    return LayoutUtility.GetPreferredHeight(rect);
                }
                finally
                {
                    if (element != null) element.preferredHeight = saved;
                }
            }
        }

        /// <summary>
        /// Follows the body's size, frame by frame, and tells the panel when it moves.
        ///
        /// ⚠ **Every frame, and the economy is the early return**, exactly as
        /// <see cref="RefreshScopeStrip"/> does one line away in the same tick: a size that has
        /// not moved costs two reads and two compares. Gating this on "only while resizing" was
        /// tried for the strips and removed — a panel's size changes in ways no flag is raised for,
        /// and a screen that stops following at moments nobody can predict is worse than a
        /// comparison.
        ///
        /// 🔴 It was first wired to the END of a resize only, and that showed: the lists stopped
        /// following the handle, so stretching the window did nothing until it was let go.
        ///
        /// ⚠ **The width too, not the height alone** (2026-09-15). What a body's chrome comes to
        /// depends on the width — a sentence that wraps onto two lines at one width and one at
        /// another — so a screen dividing its height between lists has to be asked again when only
        /// the side edge was dragged, or it divides against a chrome that no longer holds and shows
        /// a band of card or a scrollbar until the next vertical resize.
        /// </summary>
        public void FollowBodySize()
        {
            var size = BodySize;
            if (size.y <= 1f) return;
            // A change of the window's font is a change of what every measured word takes: asked
            // again like a resize (TranslatorUIManager.WindowFontChanged).
            if (Math.Abs(size.y - _lastBodySize.y) < 0.5f && Math.Abs(size.x - _lastBodySize.x) < 0.5f
                && _lastFontEpoch == TranslatorUIManager.WindowFontEpoch) return;

            _lastBodySize = size;
            _lastFontEpoch = TranslatorUIManager.WindowFontEpoch;
            BodySized();
        }

        private Vector2 _lastBodySize;
        private int _lastFontEpoch;

        /// <summary>
        /// Watches the window for a tremble — a layout going back and forth between two states,
        /// one frame after the other — and says so in the log, once per episode (Engine/Oscillation).
        ///
        /// ⚠ **A detector, not a fix** (2026-09-30). A window's whole content was seen alternating
        /// « comme dédoublé » on the Tools tab, on a game nobody could name, and it would not come
        /// back. Suspects, none proven: a game animating what is selected or under the pointer (the
        /// selection one was closed in UniverseLib fa844e7, and it came back after), or the
        /// scrollbar hiding itself and the content filling the viewport answering each other. The
        /// line names the window, its tab, what moved between which values, and the sizes that
        /// decide between those suspects.
        ///
        /// ⚠ **Every frame, like FollowBodySize beside it**: ten reads and ten compares, no
        /// allocation while nothing trembles. Reset when the window is shown again.
        /// </summary>
        public void WatchForTrembling()
        {
            if (ContentRoot == null || Rect == null) return;

            // Found once, not every frame: a Find and a GetComponent cost more than everything
            // else here together — on IL2CPP GetComponent crosses the interop. Unity's null
            // answers true for a destroyed one, so a rebuilt body is found again.
            if (_trembleScroll == null)
            {
                var scroll = TransformFind.Path(ContentRoot.transform, "PanelScroll");
                _trembleScroll = scroll != null ? scroll.GetComponent<ScrollRect>() : null;
            }

            var scrollRect = _trembleScroll;
            var content = scrollRect != null ? scrollRect.content : null;
            var viewport = scrollRect != null ? scrollRect.viewport : null;

            if (_trembleValues == null) _trembleValues = new float[TrembleChannels.Length];
            _trembleValues[0] = Rect.anchoredPosition.x;
            _trembleValues[1] = Rect.anchoredPosition.y;
            _trembleValues[2] = Rect.rect.width;
            _trembleValues[3] = Rect.rect.height;
            _trembleValues[4] = Rect.localScale.x * 1000f;
            _trembleValues[5] = content != null ? content.anchoredPosition.y : 0f;
            _trembleValues[6] = content != null ? content.rect.height : 0f;
            _trembleValues[7] = content != null ? content.localScale.x * 1000f : 0f;
            _trembleValues[8] = viewport != null ? viewport.rect.width : 0f;
            _trembleValues[9] = viewport != null ? viewport.rect.height : 0f;

            NoteViewportWidth(content, viewport);

            var trembles = _tremble.Feed(_trembleValues);
            if (trembles.Count == 0) return;

            var which = new List<string>();
            foreach (var t in trembles) which.Add($"{t.Channel} {t.A:0.#} <-> {t.B:0.#}");

            string tab = ShownTab;
            TranslatorCore.LogWarning(
                $"[Tremble] {Name}{(string.IsNullOrEmpty(tab) ? "" : " / " + tab)}: {string.Join(", ", which.ToArray())} "
                + $"every frame | screen {Screen.width}x{Screen.height}, window {Rect.rect.width:0}x{Rect.rect.height:0}, "
                + $"content {(content != null ? content.rect.height : 0f):0}, viewport {(viewport != null ? viewport.rect.width : 0f):0}x{(viewport != null ? viewport.rect.height : 0f):0}, "
                + $"selected {DescribeSelected()}");
        }

        /// <summary>The body's visible width at the last frame, to say when it moved (NoteViewportWidth).</summary>
        private float _lastViewportWidth = -1f;

        /// <summary>
        /// Says, under debug logging, each time the body's visible width moves — what its scrollbar
        /// does when it appears (28 px taken on the right) or goes — with the heights that decided it.
        ///
        /// ⚠ **A measure, written to find a jump** (user, 2026-10-22: « les panels du mod ont tendance à
        /// sautiller sur leur droite quand on les ouvre / change d'onglet », Tools and Fonts at every
        /// switch). One line per move, which is the event looked for: two lines a switch when the
        /// content overshoots the window for a frame, none when it does not.
        /// </summary>
        private void NoteViewportWidth(RectTransform content, RectTransform viewport)
        {
            if (viewport == null) return;
            float width = viewport.rect.width;
            if (_lastViewportWidth >= 0f && Math.Abs(width - _lastViewportWidth) > 0.5f && TranslatorCore.DebugMode)
            {
                string tab = ShownTab;
                TranslatorCore.LogDebug(
                    $"[Layout] {Name}{(string.IsNullOrEmpty(tab) ? "" : " / " + tab)}: body width {_lastViewportWidth:0} -> {width:0} "
                    + $"at frame {Time.frameCount} | content {(content != null ? content.rect.height : 0f):0} high, "
                    + $"viewport {viewport.rect.height:0} high");
            }
            _lastViewportWidth = width;

            // The window's own edge too: a right edge that moves is the other way to read « sautiller ».
            float windowWidth = Rect.rect.width;
            if (_lastWindowWidth >= 0f && Math.Abs(windowWidth - _lastWindowWidth) > 0.5f && TranslatorCore.DebugMode)
            {
                string tab = ShownTab;
                TranslatorCore.LogDebug($"[Layout] {Name}{(string.IsNullOrEmpty(tab) ? "" : " / " + tab)}: window width "
                                        + $"{_lastWindowWidth:0} -> {windowWidth:0} at frame {Time.frameCount}");
            }
            _lastWindowWidth = windowWidth;

            // And what the body's content stands at — a section arriving that rearranges itself
            // over a few frames shows here, and nowhere in the widths (2026-10-22).
            float contentHeight = content != null ? content.rect.height : 0f;
            float contentTop = content != null ? content.anchoredPosition.y : 0f;
            if (_lastContentHeight >= 0f && (Math.Abs(contentHeight - _lastContentHeight) > 0.5f || Math.Abs(contentTop - _lastContentTop) > 0.5f)
                && TranslatorCore.DebugMode)
            {
                string tab = ShownTab;
                TranslatorCore.LogDebug($"[Layout] {Name}{(string.IsNullOrEmpty(tab) ? "" : " / " + tab)}: content {_lastContentHeight:0} high at {_lastContentTop:0} "
                                        + $"-> {contentHeight:0} high at {contentTop:0}, frame {Time.frameCount}");
            }
            _lastContentHeight = contentHeight;
            _lastContentTop = contentTop;
        }

        private float _lastWindowWidth = -1f;
        private float _lastContentHeight = -1f, _lastContentTop;

        /// <summary>The tab shown, for the tremble line — null for a window without tabs.</summary>
        protected virtual string ShownTab => null;

        /// <summary>
        /// What the game's EventSystem holds as selected — a game animating its selection is one of
        /// the suspects, so the line says whether it holds something, and whose.
        /// </summary>
        private string DescribeSelected()
        {
            var system = UnityEngine.EventSystems.EventSystem.current;
            var selected = system != null ? system.currentSelectedGameObject : null;
            if (selected == null) return "nothing";
            bool ours = UIRoot != null && selected.transform.IsChildOf(UIRoot.transform.root);
            return $"{selected.name} ({(ours ? "ours" : "the game's")})";
        }

        // ×1000 on the scales: the tolerance is half a unit, and a scale is a fraction.
        private static readonly string[] TrembleChannels =
        {
            "window x", "window y", "window width", "window height", "window scale x1000",
            "content y", "content height", "content scale x1000", "viewport width", "viewport height",
        };

        private readonly Engine.Oscillation _tremble = new Engine.Oscillation(TrembleChannels);
        private float[] _trembleValues;
        private ScrollRect _trembleScroll;

        /// <summary>How wide and tall the scrolling body is right now — see <see cref="BodyHeight"/>.</summary>
        private Vector2 BodySize
        {
            get
            {
                if (ContentRoot == null) return Vector2.zero;

                var scroll = TransformFind.Path(ContentRoot.transform, "PanelScroll");
                var rect = scroll != null ? scroll.GetComponent<ScrollRect>() : null;
                var viewport = rect != null ? rect.viewport : null;

                return viewport != null ? viewport.rect.size : Vector2.zero;
            }
        }

        /// <summary>
        /// The size of the canvas the windows are laid out in, in the units they are sized in. 🔴 Not
        /// the screen's pixels: the scaler (1920×1080, Expand) makes the canvas the screen over its
        /// scale, so on a 16:9 screen it is 1920×1080 at 1280×720 and at 3840×2160 alike. A ceiling
        /// taken from the screen was a window too small at 720p (640 of 1080) and taller than the
        /// canvas at 4K (2080 of 1080). The same source as <see cref="EnsureValidPosition"/>.
        /// </summary>
        protected Vector2 CanvasSize => Owner.RootRect.rect.size;

        /// <summary>
        /// The tallest a window may be on the canvas — the same bound the opening size respects,
        /// for a panel that works its own ceiling out from its content.
        /// </summary>
        protected int TallestOnCanvas => UIStyles.CalculateMaxPanelHeight(CanvasSize.y);

        /// <summary>
        /// Asked every tick while the panel is shown, for a screen that shows facts the engine
        /// changes on its own — a translation growing line by line. The economy is the panel's:
        /// compare, and redraw only on a change.
        /// </summary>
        public virtual void FollowFacts() { }

        /// <summary>
        /// The panel's body has a size that can be measured, and it has changed.
        ///
        /// ⚠ **What is posed here is a SIZE, never a rebuild.** Rebuilding a screen while the handle
        /// is held tears down the scroll areas UniverseLib's auto-hiding scrollbar holds on to — the
        /// bar vanished and left its lane painted black. Posing a layout height destroys nothing, so
        /// it can run on every frame of a drag.
        /// </summary>
        protected virtual void BodySized() { }

        /// <summary>
        /// Gives the window a height of the panel's own choosing — never the user's — and keeps it
        /// off the record: a size set here is not saved as a preference and does not make the
        /// panel stop sizing itself.
        ///
        /// 🔴 **For a window whose floor and ceiling are MEASURED and can move under it.** A size
        /// restored from a preference is clamped at construction against a floor declared in
        /// advance; the floor a screen of lists really has is known only once its lists are laid
        /// out, and the ceiling — everything shown, nothing left over — only then too. A window
        /// under its floor grows a scrollbar around its own content; one over its ceiling shows a
        /// band of nothing. Both were reported, and both are answered by putting the window back
        /// between the two the moment they are known.
        /// </summary>
        /// <summary>Whether somebody is dragging this window's edge right now.</summary>
        protected bool UserIsResizing => Dragger != null && Dragger.WasResizing;

        protected void ResizeTo(int height)
        {
            // What the canvas can hold bounds every height this panel gives itself.
            height = Math.Min(height, TallestOnCanvas);
            if (Rect == null || Math.Abs(Rect.rect.height - height) < 0.5f) return;
            // 🔴 The hand on the grip wins: the dragger already holds the window between MinHeight
            // and MaxHeight, and a size set under it made the grip jump and let go (2026-10-09).
            if (UserIsResizing) return;
            // One window: its size is the person's, shared by the sections — content never sets it.
            if (SharesSectionRect) return;

            _isProgrammaticResize = true;
            try
            {
                Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height);
                EnsureValidPosition();
                if (Dragger != null) Dragger.OnEndResize();
            }
            finally
            {
                _isProgrammaticResize = false;
            }
        }

        /// <summary>
        /// Make the window wider by what a zone beside the content needs, when the canvas holds it (the same ceiling every width has,
        /// <see cref="UIStyles.CalculateMaxPanelWidth"/>). Returns how much it was widened — 0 when there is no room, which is the caller's
        /// to answer (a screen too small for two zones shows ONE, with its way back). Said by the caller, never by a tick; kept off the
        /// record like <see cref="ResizeTo"/>: a width set here is not the person's and is not saved.
        /// </summary>
        protected float WidenBy(float extra)
        {
            if (Rect == null || extra <= 0f) return 0f;
            float room = UIStyles.CalculateMaxPanelWidth(CanvasSize.x) - Rect.rect.width;
            if (room < extra || SharesSectionRect) return 0f;
            _isProgrammaticResize = true;
            try
            {
                Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, Rect.rect.width + extra);
                EnsureValidPosition();
                if (Dragger != null) Dragger.OnEndResize();
            }
            finally { _isProgrammaticResize = false; }
            return extra;
        }

        /// <summary>Take back what <see cref="WidenBy"/> gave.</summary>
        protected void NarrowBy(float extra)
        {
            if (Rect == null || extra <= 0f) return;
            _isProgrammaticResize = true;
            try
            {
                Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, Math.Max(MinWidth, Rect.rect.width - extra));
                EnsureValidPosition();
                if (Dragger != null) Dragger.OnEndResize();
            }
            finally { _isProgrammaticResize = false; }
        }

        #region Dynamic Sizing

        /// <summary>
        /// Override to properly center the panel.
        /// Preserves dynamically calculated size if already set.
        /// </summary>
        public override void SetDefaultSizeAndPosition()
        {
            // Set anchors to center (for center-anchored panels)
            if (UsesCenterAnchors)
            {
                Rect.anchorMin = new Vector2(0.5f, 0.5f);
                Rect.anchorMax = new Vector2(0.5f, 0.5f);
                Rect.pivot = new Vector2(0.5f, 0.5f);
            }

            // Use dynamically calculated size if available, otherwise use declared size
            var canvasDim = CanvasSize;
            if (_hasDynamicSize)
            {
                // Preserve dynamic size (already calculated)
                Rect.sizeDelta = _dynamicSize;
            }
            else
            {
                // Initial size before dynamic sizing runs
                Rect.sizeDelta = new Vector2(
                    Mathf.Min(PanelWidth, UIStyles.CalculateMaxPanelWidth(canvasDim.x)),
                    Mathf.Min(PanelHeight, UIStyles.CalculateMaxPanelHeight(canvasDim.y))
                );
            }

            if (UsesCenterAnchors)
            {
                Rect.anchoredPosition = Vector2.zero;
            }

            EnsureValidPosition();

            UpdateDraggerCache();
        }

        protected override void LateConstructUI()
        {
            // Ensure panel root is registered (backup in case CreateScrollablePanelLayout wasn't used)
            EnsurePanelRootRegistered();

            // Apply anchors based on panel type
            if (UsesCenterAnchors)
            {
                // Center-anchored panels (most panels)
                Rect.anchorMin = new Vector2(0.5f, 0.5f);
                Rect.anchorMax = new Vector2(0.5f, 0.5f);
                Rect.pivot = new Vector2(0.5f, 0.5f);
            }
            // For non-center panels (e.g., StatusOverlay), keep the anchors set in SetDefaultSizeAndPosition()

            // Hook into dragger events for persistence
            if (Dragger != null)
            {
                Dragger.OnFinishResize += OnPanelResized;
                if (PersistWindowPreferences)
                {
                    Dragger.OnFinishDrag += OnPanelDragged;
                }
            }

            // For non-center-anchored panels, skip preference loading (they have fixed positions)
            if (!UsesCenterAnchors)
            {
                _needsFirstShowSizing = false; // Non-centered panels don't use dynamic sizing
                _initialSizingComplete = true;
                return;
            }

            if (GivesSectionDefaultSize) _sectionDefaultSize = new Vector2(PanelWidth, PanelHeight);

            ApplyWindowPreference();
        }

        /// <summary>
        /// One window became separate windows (Mod Options): a section that is not up becomes a
        /// window of its own again — its own saved place and size, else centred and sized to its
        /// content when it next comes up, as at a start in that layout. The section up stays where
        /// it is (TranslatorUIManager.ApplyWindowLayout).
        /// </summary>
        internal void BecomeOwnWindow()
        {
            if (Rect == null || !UsesCenterAnchors) return;
            Rect.anchorMin = Rect.anchorMax = Rect.pivot = new Vector2(0.5f, 0.5f);
            _userChoseSize = false;
            _hasDynamicSize = false;
            _contentMeasured = false;
            _needsFirstShowSizing = true;
            _initialSizingComplete = false;
            ApplyWindowPreference();
        }

        /// <summary>
        /// The window's saved place and size, read under its preference name — at construction,
        /// and when a section becomes a window of its own again (BecomeOwnWindow).
        /// </summary>
        private void ApplyWindowPreference()
        {
            // Try to load saved preferences
            // Position and size are now independent:
            // - Position is only applied if hasPosition is true (user moved the panel)
            // - Size is only applied if userResized is true (user resized the panel)
            WindowPreference pref = null;
            var prefs = TranslatorCore.Config.window_preferences;
            bool hasPreference = PersistWindowPreferences && prefs.panels.TryGetValue(PreferenceName, out pref);

            // 🔴 Saved on another screen: dropped, the window opens at its default (user, 2026-10-15:
            // « si on change de résolution réinitialisée pour pas se retrouver n'importe comment »).
            // Scaling a place and a size taken on another screen is what landed windows anywhere.
            if (hasPreference && !SavedOnThisScreen(pref, prefs)) hasPreference = false;
            var canvasDim = CanvasSize;   // a saved place is a place on the canvas, in its units

            // Handle position (independent of size). The restored SIZE matters
            // here: a user-resized panel is often taller/wider than the
            // declared defaults, and judging bounds with the default size let
            // saved positions land with the title bar above the screen.
            bool sizeRestored = hasPreference && pref.userResized && pref.width > 0 && pref.height > 0;
            if (hasPreference && pref.hasPosition)
            {
                float newX = pref.x;
                float newY = pref.y;
                float halfWidth = (sizeRestored ? pref.width : PanelWidth) / 2f;
                float halfHeight = (sizeRestored ? pref.height : PanelHeight) / 2f;

                // Check if saved position would be out of bounds
                bool positionOutOfBounds = Math.Abs(newX) + halfWidth > canvasDim.x / 2f ||
                                           Math.Abs(newY) + halfHeight > canvasDim.y / 2f;

                if (!positionOutOfBounds)
                {
                    Rect.anchoredPosition = new Vector2(newX, newY);
                }
                else
                {
                    // Position out of bounds - reset to center
                    Rect.anchoredPosition = Vector2.zero;
                }
            }
            else
            {
                // No saved position - use auto (center)
                Rect.anchoredPosition = Vector2.zero;
            }

            // Handle size (independent of position)
            if (sizeRestored)
            {
                // User manually resized - apply saved size and skip dynamic sizing
                //
                // 🔴 **Clamped to the panel's own minimum, and this is not a formality.** A size
                // saved once is restored for ever, so a panel that later needs more room — a
                // widened minimum, a longer label, a control added — would keep coming back too
                // small for everybody who had ever dragged its edge, with no way to find out
                // except by resizing it again by hand. The minimum is what the content requires;
                // a remembered preference cannot be allowed to go under it.
                //
                // 🔴 **And never taller than this screen** (2026-09-15). A window whose ceiling is
                // its content could be dragged past the bottom of the screen, and the height was
                // saved as dragged: restored, it opened with its lower half off the screen and
                // nothing to scroll, since everything was "shown". What the screen can hold is a
                // bound on any size, remembered or not.
                Rect.sizeDelta = new Vector2(
                    Math.Max(pref.width, MinWidth),
                    Math.Min(Math.Max(pref.height, MinPanelHeight), TallestOnCanvas));
                _userChoseSize = true;
                _needsFirstShowSizing = false;
                _initialSizingComplete = true;
                // Dynamic sizing (and its clamp) will NOT run for this panel:
                // enforce the reachable-title-bar guarantee here
                EnsureValidPosition();
                UpdateDraggerCache();
            }
            // Otherwise, keep _needsFirstShowSizing = true to calculate size dynamically

            // Initialize tracking values
            _lastSavedPosition = CentreOnCanvas;
            _lastSavedSize = new Vector2(Rect.rect.width, Rect.rect.height);
            _hasLastSavedValues = true;

            // For non-dynamic sizing panels, set the fixed size now
            if (!UseDynamicSizing)
            {
                Rect.sizeDelta = new Vector2(PanelWidth, PanelHeight);
                _needsFirstShowSizing = false;
                _initialSizingComplete = true;
                EnsureValidPosition();
                UpdateDraggerCache();
            }
        }

        /// <summary>
        /// Called when user finishes resizing the panel.
        /// Max/min are now enforced during resize by UniverseLib via MaxHeight property.
        /// This just invalidates content cache and saves preferences if size actually changed.
        /// </summary>
        private void OnPanelResized()
        {
            // Invalidate content measurement cache since size changed
            _contentMeasured = false;

            // Kept as a backstop although the tick already does this every frame: a panel that is
            // not registered as interactive is never ticked, and one float comparison is a cheaper
            // insurance than finding out later which panel that was.
            RefreshScopeStrip();

            // Ignore programmatic resizes (dynamic sizing, etc.) — the flag is cleared by the
            // scope that set it, never here (see UpdateDraggerCache).
            if (_isProgrammaticResize)
                return;

            // Growing a center-pivot panel pushes its top edge UP: a resize
            // can move the title bar above the screen — clamp it back
            EnsureValidPosition();

            // Don't save during initial construction - only after user interaction
            if (!_initialSizingComplete) return;

            // The size, and the place with it: an edge pulled moves the window's centre, so a size
            // saved alone came back around the old centre, shifted by half the pull (2026-10-15).
            NoteSectionRect();
            if (PersistWindowPreferences && HasSizeChanged())
            {
                _userChoseSize = true;
                SaveWindowPreference(savePosition: true, saveSize: true);
            }
        }

        /// <summary>
        /// Called when user finishes dragging the panel.
        /// Saves position only (not size) to preserve auto-sizing.
        /// </summary>
        private void OnPanelDragged()
        {
            // Clamp BEFORE saving: the persisted position must never be one
            // where the title bar cannot be grabbed back
            EnsureValidPosition();

            // Don't save during initial construction - only after user interaction
            if (!_initialSizingComplete) return;

            NoteSectionRect();
            if (HasPositionChanged())
            {
                SaveWindowPreference(savePosition: true, saveSize: false);
            }
        }

        /// <summary>
        /// Checks if the panel position has changed since last save.
        /// </summary>
        private bool HasPositionChanged()
        {
            if (!_hasLastSavedValues) return true;
            const float tolerance = 1f;
            var centre = CentreOnCanvas;
            return Math.Abs(centre.x - _lastSavedPosition.x) > tolerance ||
                   Math.Abs(centre.y - _lastSavedPosition.y) > tolerance;
        }

        /// <summary>
        /// Checks if the panel size has changed since last save.
        /// Uses Rect.rect (actual rendered size) because UniverseLib resizes via anchors, not sizeDelta.
        /// </summary>
        private bool HasSizeChanged()
        {
            if (!_hasLastSavedValues) return true;
            const float tolerance = 1f;
            // Use rect.width/height instead of sizeDelta because UniverseLib changes anchors when resizing
            return Math.Abs(Rect.rect.width - _lastSavedSize.x) > tolerance ||
                   Math.Abs(Rect.rect.height - _lastSavedSize.y) > tolerance;
        }

        /// <summary>
        /// Measures the preferred content height using layout system.
        /// Recursively measures child elements to handle nested layouts.
        /// </summary>
        protected float MeasureContentHeight()
        {
            if (ContentRoot == null)
            {
                return PanelHeight;
            }

            // Force complete layout rebuild first
            LayoutRebuilder.ForceRebuildLayoutImmediate(ContentRoot.GetComponent<RectTransform>());

            float contentHeight = 0;

            // Find the scrollContent (has ContentSizeFitter) - this is where our cards are
            var sizeFitter = ContentRoot.GetComponentInChildren<ContentSizeFitter>();
            if (sizeFitter != null)
            {
                var scrollContent = sizeFitter.gameObject;
                var scrollContentRect = scrollContent.GetComponent<RectTransform>();

                // FillViewportHeight (flex panels) writes the CURRENT viewport height
                // into the content's LayoutElement.preferredHeight. Measuring with it
                // active returns max(current viewport, children): the measure could
                // never go below the panel's current size, so flex panels never shrank
                // back and MaxHeight was inflated. Neutralize during the measure.
                var contentLayoutElement = scrollContent.GetComponent<LayoutElement>();
                float savedPreferredHeight = contentLayoutElement != null ? contentLayoutElement.preferredHeight : -1f;
                if (contentLayoutElement != null)
                    contentLayoutElement.preferredHeight = -1f;

                try
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(scrollContentRect);

                    // Method 1: Use Unity's preferred height (most accurate when layout is calculated)
                    float unityPreferredHeight = LayoutUtility.GetPreferredHeight(scrollContentRect);

                    // Method 2: Measure recursively (fallback when Unity returns 0)
                    float childrenHeight = MeasureChildrenRecursive(scrollContent.transform);

                    // Add spacing between direct children (from VerticalLayoutGroup)
                    var layoutGroup = scrollContent.GetComponent<VerticalLayoutGroup>();
                    if (layoutGroup != null)
                    {
                        // Use helper for IL2CPP compatibility (foreach on Transform doesn't work in IL2CPP)
                        int activeChildren = UIHelpers.CountActiveChildren(scrollContent.transform);
                        if (activeChildren > 1)
                        {
                            childrenHeight += layoutGroup.spacing * (activeChildren - 1);
                        }
                        // Add padding
                        childrenHeight += layoutGroup.padding.top + layoutGroup.padding.bottom;
                    }

                    // Use the MAXIMUM of both methods - Unity's calculation is more accurate when available
                    contentHeight = Mathf.Max(unityPreferredHeight, childrenHeight);

                    // A panel may want to stay big enough for something that is not on screen
                    // right now — a tabbed panel keeps the size of its tallest tab so switching
                    // tabs does not make the window jump. That floor belongs HERE, to the panel,
                    // and never to the tab container: forcing the container to the tallest tab
                    // makes every other tab inherit a height it does not need, which leaves dead
                    // space under its content and a scrollbar for something nobody can see.
                    contentHeight = Mathf.Max(contentHeight, ContentHeightFloor);
                }
                finally
                {
                    if (contentLayoutElement != null)
                        contentLayoutElement.preferredHeight = savedPreferredHeight;
                }
            }
            else
            {
                // Fallback: measure ContentRoot directly (for panels without scroll)
                contentHeight = LayoutUtility.GetPreferredHeight(ContentRoot.GetComponent<RectTransform>());
                if (contentHeight <= 0)
                {
                    contentHeight = MeasureChildrenRecursive(ContentRoot.transform);
                }
            }

            // Measure chrome dynamically instead of hardcoding
            float chromeHeight = MeasureChromeHeight();

            _measuredContentHeight = contentHeight + chromeHeight;
            _contentMeasured = true;

            return _measuredContentHeight;
        }

        /// <summary>
        /// Measures the chrome height: every fixed (non-scrolling) direct child of
        /// ContentRoot — title bar, footer buttons, help zone, any future bar — plus
        /// the layout group's padding and spacing. Children are discovered dynamically:
        /// the only one excluded is the scroll view itself, whose content is measured
        /// separately by MeasureContentHeight. Hardcoded chrome names here are exactly
        /// what caused the HelpZone regression (panels sized 45px too short → the
        /// auto-hide scrollbar correctly showed up in windows that "had room").
        /// </summary>
        private float MeasureChromeHeight()
        {
            if (ContentRoot == null)
            {
                return UIStyles.PanelPadding * 2;
            }

            float chromeHeight = 0;
            int activeChildren = 0;

            // Manual iteration for IL2CPP compatibility (foreach on Transform doesn't work)
            var root = ContentRoot.transform;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (!child.gameObject.activeSelf) continue;
                activeChildren++;

                // The scroll view is the elastic part, not chrome
                if (child.GetComponent<ScrollRect>() != null) continue;

                var childRect = child.GetComponent<RectTransform>();
                if (childRect == null) continue;

                LayoutRebuilder.ForceRebuildLayoutImmediate(childRect);
                float childHeight = LayoutUtility.GetPreferredHeight(childRect);
                if (childHeight <= 0)
                {
                    var layoutElement = child.GetComponent<LayoutElement>();
                    childHeight = layoutElement != null && layoutElement.minHeight > 0
                        ? layoutElement.minHeight
                        : childRect.rect.height;
                }
                if (childHeight > 0)
                    chromeHeight += childHeight;
            }

            // Layout group padding + spacing between direct children
            var contentVlg = ContentRoot.GetComponent<VerticalLayoutGroup>();
            if (contentVlg != null)
            {
                chromeHeight += contentVlg.padding.top + contentVlg.padding.bottom;
                if (activeChildren > 1)
                {
                    chromeHeight += contentVlg.spacing * (activeChildren - 1);
                }
            }
            else
            {
                // Fallback to UIStyles constants: padding + assume 2 gaps
                chromeHeight += UIStyles.PanelPadding * 2;
                chromeHeight += UIStyles.ElementSpacing * 2;
            }

            return chromeHeight;
        }

        /// <summary>
        /// Recursively measures children heights, going up to maxDepth levels deep.
        /// Uses manual iteration for IL2CPP compatibility (foreach on Transform doesn't work in IL2CPP).
        /// </summary>
        private float MeasureChildrenRecursive(Transform parent, int depth = 0, int maxDepth = 10)
        {
            if (depth > maxDepth) return 0;

            float totalHeight = 0;
            int childCount = 0;

            // Manual iteration for IL2CPP compatibility
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (!child.gameObject.activeSelf) continue;

                var childRect = child.GetComponent<RectTransform>();
                if (childRect == null) continue;

                LayoutRebuilder.ForceRebuildLayoutImmediate(childRect);

                // Try to get preferred height first
                float childHeight = LayoutUtility.GetPreferredHeight(childRect);

                // If preferred is 0, check LayoutElement.minHeight
                if (childHeight <= 0)
                {
                    var layoutElement = child.GetComponent<LayoutElement>();
                    if (layoutElement != null && layoutElement.minHeight > 0)
                    {
                        childHeight = layoutElement.minHeight;
                    }
                }

                // If still 0, try rect height
                if (childHeight <= 0)
                {
                    childHeight = childRect.rect.height;
                }

                // If still 0 and has children, measure children recursively
                if (childHeight <= 0 && child.childCount > 0)
                {
                    childHeight = MeasureChildrenRecursive(child, depth + 1, maxDepth);

                    // Add layout group padding/spacing if present
                    var vlg = child.GetComponent<VerticalLayoutGroup>();
                    if (vlg != null)
                    {
                        childHeight += vlg.padding.top + vlg.padding.bottom;
                    }
                }

                if (childHeight > 0)
                {
                    totalHeight += childHeight;
                    childCount++;
                }
            }

            // Add spacing between children
            var parentVlg = parent.GetComponent<VerticalLayoutGroup>();
            if (parentVlg != null && childCount > 1)
            {
                totalHeight += parentVlg.spacing * (childCount - 1);
            }

            return totalHeight;
        }

        /// <summary>
        /// Gets the current maximum content height (what the panel could expand to).
        /// Used to enforce resize limits.
        /// </summary>
        protected float GetMaxContentHeight()
        {
            if (!_contentMeasured)
                MeasureContentHeight();
            return _measuredContentHeight;
        }

        /// <summary>
        /// Call this when panel content changes dynamically to recalculate size.
        /// Waits for layout to update before measuring.
        /// </summary>
        protected void RecalculateSize()
        {
            if (!UseDynamicSizing || SharesSectionRect) return;
            UniverseLib.RuntimeHelper.StartCoroutine(DelayedRecalculateSize());
        }

        private System.Collections.IEnumerator DelayedRecalculateSize()
        {
            // Force immediate layout rebuild on ContentRoot
            if (ContentRoot != null)
            {
                var contentRect = ContentRoot.GetComponent<RectTransform>();
                if (contentRect != null)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(contentRect);
                }
            }

            // Wait 2 frames for Unity to fully recalculate layouts after SetActive changes
            yield return null;
            yield return null;

            // Force rebuild again after frames have passed
            if (ContentRoot != null)
            {
                var contentRect = ContentRoot.GetComponent<RectTransform>();
                if (contentRect != null)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(contentRect);
                }
            }

            _contentMeasured = false; // Force re-measurement
            CalculateAndApplyOptimalSize();
        }

        /// <summary>
        /// Calculates and applies optimal panel size based on content and screen.
        /// </summary>
        protected void CalculateAndApplyOptimalSize()
        {
            // The hand on the grip wins — see ResizeTo. Its release decides the size.
            if (UserIsResizing) return;
            if (SharesSectionRect) { UpdateDraggerCache(); return; }

            if (!UseDynamicSizing)
            {
                Rect.sizeDelta = new Vector2(PanelWidth, PanelHeight);
                UpdateDraggerCache();
                return;
            }

            // A size the user set by hand wins over any later recalculation. Content changes
            // (opening a tab, a list filling in) call RecalculateSize, and this method always
            // resets the width back to the declared PanelWidth — so a hand-widened window
            // silently snapped back as soon as the content moved. Overflow is not lost: the
            // panel body scrolls.
            if (_userChoseSize)
            {
                UpdateDraggerCache();
                return;
            }

            var canvasDim = CanvasSize;

            // Measure content
            float contentHeight = MeasureContentHeight();

            // Calculate optimal height: min(content, canvas-bounded)
            int optimalHeight = UIStyles.CalculateOptimalPanelHeight(
                contentHeight,
                canvasDim.y,
                MinPanelHeight
            );

            // Width stays at declared PanelWidth (or canvas-bounded if too wide)
            int optimalWidth = Mathf.Min(PanelWidth, UIStyles.CalculateMaxPanelWidth(canvasDim.x));

            // Store and apply dynamic size
            _dynamicSize = new Vector2(optimalWidth, optimalHeight);
            _hasDynamicSize = true;
            Rect.sizeDelta = _dynamicSize;

            // Update resize cache so cursor appears correctly
            UpdateDraggerCache();
        }

        #endregion

        #region Window Preference Persistence

        /// <summary>
        /// Saves window preferences to config.
        /// Position and size are saved independently.
        /// </summary>
        /// <param name="savePosition">If true, saves current position and sets hasPosition flag</param>
        /// <param name="saveSize">If true, saves current size and sets userResized flag</param>
        protected void SaveWindowPreference(bool savePosition, bool saveSize)
        {
            if (!PersistWindowPreferences) return;
            if (!savePosition && !saveSize) return;

            var screenDim = new Vector2(Screen.width, Screen.height);
            var prefs = TranslatorCore.Config.window_preferences;

            // Get or create preference
            if (!prefs.panels.TryGetValue(PreferenceName, out var pref))
            {
                pref = new WindowPreference();
            }

            // Save position if requested
            if (savePosition)
            {
                var centre = CentreOnCanvas;
                pref.x = centre.x;
                pref.y = centre.y;
                pref.hasPosition = true;
                _lastSavedPosition = centre;
            }

            // Save size if requested
            if (saveSize)
            {
                pref.width = Rect.rect.width;
                pref.height = Rect.rect.height;
                pref.userResized = true;
                _lastSavedSize = new Vector2(Rect.rect.width, Rect.rect.height);
            }

            // The screen it was saved on, with it: read back on another, it is dropped
            // (SavedOnThisScreen) — the global pair below says only which screen saved LAST.
            pref.screenWidth = Mathf.RoundToInt(screenDim.x);
            pref.screenHeight = Mathf.RoundToInt(screenDim.y);

            prefs.panels[PreferenceName] = pref;

            // Update global screen dimensions
            prefs.screenWidth = Mathf.RoundToInt(screenDim.x);
            prefs.screenHeight = Mathf.RoundToInt(screenDim.y);

            _hasLastSavedValues = true;

            // Save config (debounced by TranslatorCore)
            TranslatorCore.SaveConfig();
        }

        #endregion
    }
}
