using System;
using UnityEngine;
using UnityEngine.UI;
using UniverseLib.UI;
using UniverseLib.UI.Models;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.UI.Components
{
    // ═══════════════════════════════════════════════════════════════════════════════════════
    // 🔴 THE FRONTIER. Everything a panel may hold is one of the handles below, and nothing else.
    //
    // Written 2026-09-07, after an inventory showed the mod's fifteen panels calling UniverseLib
    // 735 times against 1 384 calls to the vocabulary — and eleven components out of thirteen
    // returning a GameObject, a Text or a ButtonRef, so that a panel could write `.color =` on
    // what a component gave it without ever naming UniverseLib. That is what kept every screen
    // welded to one engine: not the widgets, the TYPES that leaked out of them.
    //
    // A handle says what a thing IS on screen — a label, a button, a place to put children — and
    // what a panel may do with it: show or hide it, write its words, enable it, describe it. What
    // draws it is `internal`, reachable by the components and by nothing outside this folder,
    // which is what makes a screen describable in data one day: a description cannot contain a
    // GameObject, and a panel that holds only handles cannot want one.
    //
    // ⚠ No UnityEngine type in a PUBLIC member of this folder, ever — not GameObject, not Text,
    // not Color, not even TextAnchor (that enum lives in a module the IL2CPP rewriter cannot
    // resolve from a public signature; see UIStyles.CreateHint). The check in Core.Checks reads
    // these files as text and fails on the first one.
    // ═══════════════════════════════════════════════════════════════════════════════════════

    /// <summary>What colour a piece of text speaks in. The names are roles, never hues.</summary>
    public enum Tone
    {
        /// <summary>Ordinary text.</summary>
        Plain,
        /// <summary>Text that supports the ordinary text.</summary>
        Secondary,
        /// <summary>Text that stays out of the way: hints, captions.</summary>
        Muted,
        /// <summary>The product's accent.</summary>
        Accent,
        Success,
        Warning,
        Error,
        Info,
        /// <summary>Neither good nor bad: pending, not yet known.</summary>
        Neutral,
    }

    /// <summary>What a label is on the screen — its size, weight and default tone follow.</summary>
    public enum TextRole
    {
        /// <summary>The panel's own title, centred.</summary>
        Title,
        /// <summary>A section's title.</summary>
        SectionTitle,
        /// <summary>Ordinary text.</summary>
        Body,
        /// <summary>A sentence explaining a screen, centred, secondary.</summary>
        Description,
        /// <summary>A line of information beside a control, secondary.</summary>
        Info,
        /// <summary>A small caption, muted.</summary>
        Small,
        /// <summary>A hint in italics, muted.</summary>
        Hint,
        /// <summary>
        /// A caption: hint-sized, upright, muted — a note beside a title, a line under a row.
        /// ⚠ Sixteen labels of the mod are this and not <see cref="Hint"/>; without this role a
        /// migration had to choose between an italic it never had and a size it never had.
        /// </summary>
        Caption,
        /// <summary>A status line the code writes, centred.</summary>
        Status,
        /// <summary>A code to read off the screen and type elsewhere — large, bold, accent, centred.</summary>
        Code,
    }

    /// <summary>
    /// How a label's words reach the translator — the policy every label carries.
    ///
    /// ⚠ Two writers on one label is the defect this exists to prevent: a label the pipeline
    /// translates AND the code rewrites ends up stuck on whichever wrote last.
    /// </summary>
    public enum TextPolicy
    {
        /// <summary>Written once at construction; the translation pipeline may translate it.</summary>
        UiText,
        /// <summary>Never translated: a name, a code, a language, the product's own terms.</summary>
        Excluded,
        /// <summary>Written by the code, translated at the moment it is written (<see cref="LabelHandle.Say"/>).</summary>
        Dynamic,
    }

    /// <summary>Where a control sits inside its row or stack. Nine positions, the same nine everywhere.</summary>
    public enum Placement
    {
        TopLeft, TopCenter, TopRight,
        MiddleLeft, MiddleCenter, MiddleRight,
        BottomLeft, BottomCenter, BottomRight,
    }

    /// <summary>How much of the row a control takes.</summary>
    public enum Fill
    {
        /// <summary>As wide as what it holds.</summary>
        Content,
        /// <summary>The rest of the row.</summary>
        Stretch,
    }

    /// <summary>What a button is for, which decides its colour.</summary>
    public enum ButtonTone { Primary, Secondary, Success, Warning, Danger, Link }

    /// <summary>A button's height: the ordinary one, the one that fits a dense row, or the one that sits beside a field.</summary>
    public enum ButtonSize { Normal, Compact, Field }

    /// <summary>Room between an edge and what sits inside it.</summary>
    public readonly struct Pad
    {
        public readonly int Left, Right, Top, Bottom;

        public Pad(int left, int right, int top, int bottom)
        {
            Left = left; Right = right; Top = top; Bottom = bottom;
        }

        public static Pad None => new Pad(0, 0, 0, 0);
        public static Pad All(int value) => new Pad(value, value, value, value);
        public static Pad Of(int horizontal, int vertical) => new Pad(horizontal, horizontal, vertical, vertical);

        public bool IsNone => Left == 0 && Right == 0 && Top == 0 && Bottom == 0;
    }

    /// <summary>
    /// Something on screen a panel may hold. Visible or not, describable, trackable — and that
    /// is all a panel knows about it.
    /// </summary>
    public abstract class Handle
    {
        /// <summary>What draws it. For the components, never for a panel.</summary>
        internal abstract GameObject Object { get; }

        /// <summary>
        /// Shown, and the pointer over it now — asked from the tick, as the help zone asks
        /// (HelpZone.PollHover): pointer events never reach the mod's controls on IL2CPP.
        /// </summary>
        public bool UnderPointer
        {
            get
            {
                var go = Object;
                if (go == null || !go.activeInHierarchy) return false;
                // Hidden but holding its room (ReservesRoom): not there for the pointer either.
                if (ReservesRoom && !Visible) return false;
                var rect = go.GetComponent<RectTransform>();
                if (rect == null) return false;
                var canvas = rect.GetComponentInParent<Canvas>();
                Vector3 mp = UniverseLib.Input.InputManager.MousePosition;
                return UIHelpers.ContainsScreenPoint(rect, canvas != null ? canvas.rootCanvas : null, new Vector2(mp.x, mp.y));
            }
        }

        /// <summary>
        /// Shown or hidden. Hidden takes no room.
        ///
        /// 🔴 **Appearing is a movement, and this is the one place that sees every one of them.**
        /// Every piece of the vocabulary is shown through this setter, so a block arriving grows
        /// into place from here — the boxes of the overlay, the cards, the rows, and anything
        /// written afterwards. Reported as "everything is too raw": a program whose blocks blink in
        /// reads as unfinished however good each screen is. The alternative was a call at each of
        /// the hundreds of sites that show something, which is a rule forgotten the day after it is
        /// written.
        ///
        /// ⚠ Only on a REAL change. Refreshing a screen sets Visible on things already visible, and
        /// replaying the movement then would make a panel shimmer every time anything in it moved.
        ///
        /// ⚠ Hiding is immediate and stays so: hidden takes no room, so fading a block out would
        /// mean holding a gap open for something already gone. An arrival nobody notices costs a
        /// reading; a departure nobody watches costs nothing.
        /// </summary>
        /// <summary>
        /// The movement a block makes as it appears, for one already shown that has just taken
        /// another place — two rules changing places, say (user, 2026-10-22: « là ça saute de l'une
        /// à l'autre des positions […] aucun retour visuel »). The same gesture as <see cref="Visible"/>.
        /// </summary>
        public void Arrive()
        {
            if (Object != null && Object.activeInHierarchy) Appearances.Block(Object);
        }

        public bool Visible
        {
            get => Object != null && Object.activeSelf && (_veil == null || _veil.alpha > 0f);
            set
            {
                if (Object == null) return;

                bool was = Visible;
                if (ReservesRoom)
                {
                    // Kept in the layout, only not drawn and not reachable (the document's
                    // "reserve"): its neighbours do not move when it comes and goes.
                    if (!Object.activeSelf) Object.SetActive(true);
                    if (_veil == null)
                        _veil = UIHelpers.GetComponentSafe<CanvasGroup>(Object) ?? Object.AddComponent<CanvasGroup>();
                    _veil.alpha = value ? 1f : 0f;
                    _veil.interactable = value;
                    _veil.blocksRaycasts = value;
                }
                else
                    Object.SetActive(value);

                if (value && !was) Appearances.Block(Object);
            }
        }

        /// <summary>
        /// Hidden keeps its room — set by the builder from the document's <c>reserve</c>.
        ///
        /// 🔴 **For a control that comes and goes beside another one the pointer is ON** (2026-10-09):
        /// the Undo and 100% buttons beside a Size slider appeared at the first touch, the slider
        /// shrank under the pointer, and a click meant for 100% landed on 150%. Hidden takes no
        /// room everywhere else, and must: a reserved gap is only right where a neighbour would
        /// otherwise move while being used.
        /// </summary>
        internal bool ReservesRoom;

        private CanvasGroup _veil;

        /// <summary>Its name in the hierarchy — the name it was created with.</summary>
        public string Name => Object != null ? Object.name : "";

        /// <summary>How wide it is on the screen now, in the canvas's units; 0 when it has no room yet (its layout has not run).</summary>
        public float Width
        {
            get
            {
                // GetComponent, never a cast of the transform (IL2CPP answers null for a RectTransform: see Host.WantedHeight)
                var rect = Object != null ? Object.GetComponent<RectTransform>() : null;
                return rect != null ? rect.rect.width : 0f;
            }
        }

        /// <summary>The same thing on screen, or not. Reference identity of what draws it.</summary>
        public bool IsSameAs(Handle other) => other != null && ReferenceEquals(Object, other.Object);
    }

    /// <summary>
    /// A place children go: a stack, a row, a card, a tab's content. What a panel builds INTO.
    /// </summary>
    public sealed class Host : Handle
    {
        private readonly GameObject _object;

        internal Host(GameObject obj) { _object = obj; }

        internal override GameObject Object => _object;

        /// <summary>Whether anything active sits inside.</summary>
        public bool HasActiveChildren => _object != null && UIHelpers.CountActiveChildren(_object.transform) > 0;

        /// <summary>
        /// Hide when nothing active sits inside, show otherwise. A row whose buttons were all
        /// hidden keeps its height and shows as an empty band — this is the answer.
        /// </summary>
        public void HideIfEmpty() { Visible = HasActiveChildren; }

        /// <summary>
        /// Ask for exactly this width, no more and no less: its own width is the layout's to give, and a piece beside it keeps what it needs.
        /// Said by the screen that shares its width between two zones — never by a tick.
        /// </summary>
        public void SetWidth(float width)
        {
            if (_object == null) return;
            int whole = Mathf.CeilToInt(width);
            UIFactory.SetLayoutElement(_object, minWidth: whole, preferredWidth: whole, flexibleWidth: 0);
        }

        /// <summary>Remove everything inside, before rebuilding it.</summary>
        public void Clear() { UIHelpers.DestroyChildren(_object); }

        /// <summary>How many children it holds, active or not.</summary>
        public int ChildCount => _object != null ? _object.transform.childCount : 0;

        /// <summary>
        /// How tall this box wants to be, in pixels, for everything it currently holds.
        ///
        /// 🔴 **A number, never an engine type** — the frontier stands. What crosses it is a
        /// height, which is what a caller sizing a window needs; the layout that produces it stays
        /// on this side.
        ///
        /// ⚠ **Why it exists.** The notification overlay has added a fixed pixel count per visible
        /// box since 2025-12-27 — 60 for one, 60 for another, 50 for a third. That held while every
        /// box was one headline and a row of buttons. It stopped holding the day one of them gained
        /// a line of explanation that wraps: the box needs about ninety and is given sixty, so its
        /// last line is cut across the middle and whatever comes next is placed over it.
        ///
        /// ⚠ **The layout is settled first, and that is not an optimisation.** A group answers with
        /// what it worked out on its last pass, so a box asked in the same breath as its content
        /// changed answers for the content it had BEFORE. The caller that sizes a window from it
        /// would then be one refresh behind — half a second, on the overlay, of a box drawn at the
        /// previous size. It costs one pass over a handful of rows.
        ///
        /// ⚠ Zero when there is nothing to measure, so a caller can fall back on what it knows.
        /// </summary>
        private static bool _rebuildComplained;

        /// <summary>
        /// Work out this handle's layout, and everything under it, right now.
        ///
        /// 🔴 **Called on the PARENT, before reading the children.** A layout is settled outside in:
        /// a box learns its width from the stack holding it, and only then can a line of text say
        /// how many lines it takes. Settling each box on its own instead measures it at whatever
        /// width it happens to have — nothing, on the frame it appears — and a wrapping label then
        /// asks for one line per character.
        ///
        /// ⚠ It costs one pass over the subtree, so it belongs where something is about to be
        /// measured, not on every frame.
        /// </summary>
        public void SettleLayout()
        {
            if (Object == null) return;
            var rect = Object.GetComponent<RectTransform>();
            if (rect == null) return;

            try
            {
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
            }
            catch (System.Exception e)
            {
                if (_rebuildComplained) return;
                _rebuildComplained = true;
                TranslatorCore.LogWarning($"[Layout] Cannot settle '{Object.name}': "
                                          + $"{e.GetType().Name}: {e.Message}");
            }
        }

        public float WantedHeight
        {
            get
            {
                if (_object == null) return 0f;

                // 🔴 **GetComponent, never `transform as RectTransform`.** On IL2CPP that cast is a
                // MANAGED type check against a proxy whose declared type is Transform — so it
                // answers null for an object that is a RectTransform natively, and it does so
                // INTERMITTENTLY, depending on which proxy happens to be cached. Written that way
                // on 2026-09-08, it made every measurement here return 0 while looking correct,
                // and three rounds of fixes above it chased a layout that was never asked.
                // Everything else in this layer already uses GetComponent; this did not.
                var rect = _object.GetComponent<RectTransform>();
                if (rect == null) return 0f;

                // ⚠ **Reads, never rebuilds.** Settling one box on its own computes its height
                // against the width it has AT THAT MOMENT — which, on the frame it is first shown,
                // is nothing: a line of text then wraps at every character and the box asks for
                // 1541 pixels where it wants 99. Whoever reads several of these settles their
                // common parent first, once, so the widths are there before any height is asked
                // (see SettleLayout).
                return UnityEngine.UI.LayoutUtility.GetPreferredHeight(rect);
            }
        }

        /// <summary>
        /// Answer a press anywhere on this box that no control of its own takes — a list row chosen
        /// by a click on its words. The box becomes a button whose face is its own surface, so it
        /// lights on hover and dips on press like every control; Retint and Highlight go on painting
        /// it, through the ColorBlock a control is painted with.
        ///
        /// ⚠ Its own controls keep their clicks: the event system hands a press to the nearest
        /// handler up from what was hit, so a tick box or a vote arrow inside takes its own and this
        /// takes the rest — the words, the bar, the empty room.
        /// </summary>
        public void Pressed(Action act)
        {
            if (_object == null || act == null) return;
            var image = _object.GetComponent<Image>();
            var button = _object.GetComponent<Button>() ?? _object.AddComponent<Button>();
            button.targetGraphic = image;
            // The colour the surface was painted with moves into the ColorBlock the button now
            // paints it through, and the shape the row had stays its shape.
            if (image != null) UIStyles.SetBackground(_object, image.color, image.sprite);
            UIHelpers.AddButtonListener(button, act);
        }

        /// <summary>Put this host last among its siblings — drawn on top, laid out last.</summary>
        public void ToBack() { _object?.transform.SetAsLastSibling(); }

        /// <summary>Put this host first among its siblings.</summary>
        public void ToFront() { _object?.transform.SetAsFirstSibling(); }

        /// <summary>Place this host just before another sibling.</summary>
        public void PlaceBefore(Handle sibling)
        {
            if (_object == null || sibling?.Object == null) return;
            _object.transform.SetSiblingIndex(sibling.Object.transform.GetSiblingIndex());
        }
    }

    /// <summary>A piece of text, with the one way to write it that its policy allows.</summary>
    public sealed class LabelHandle : Handle
    {
        internal readonly Text Text;
        private readonly TextPolicy _policy;

        internal LabelHandle(Text text, TextPolicy policy)
        {
            Text = text;
            _policy = policy;
        }

        internal override GameObject Object => Text != null ? Text.gameObject : null;

        /// <summary>The policy this label was created with.</summary>
        public TextPolicy Policy => _policy;

        /// <summary>Made the first time this line reports a wait, and never for any other.</summary>
        private Spinner _waitMark;

        /// <summary>
        /// Whether the turning mark sits beside this line — for the lines that report something IN
        /// FLIGHT: a scan running, a search asking the site, a file coming down.
        ///
        /// 🔴 **Here rather than in each screen**, because a line that waits is the same thing
        /// whichever screen it is on — the status piece, the Tools window's own lines, the
        /// community list. One mark, one meaning (see Spinners), and one place to change it.
        ///
        /// ⚠ **Whoever turns it on owns turning it off**, on every way out — the answer, a
        /// failure, and the cancel. A mark left turning says the work continues after it stopped,
        /// which is worse than never having shown one.
        /// </summary>
        public bool Waiting
        {
            get => _waitMark != null && _waitMark.Turning;
            set
            {
                if (!value)
                {
                    if (_waitMark != null) _waitMark.Turning = false;
                    return;
                }

                if (_waitMark == null) _waitMark = Spinners.Mark(this);
                if (_waitMark != null) _waitMark.Turning = true;
            }
        }

        /// <summary>What it says right now.</summary>
        public string Value => Text != null ? Text.text : "";

        /// <summary>
        /// Write an English sentence, translated at this moment (when the interface is being
        /// translated at all). Numbers inside stay as placeholders in the cache, so "Apply (1)"
        /// and "Apply (7)" share one entry; any OTHER data — a name, a language — must be kept out
        /// and concatenated by the caller through <see cref="Show"/>.
        ///
        /// ⚠ For a <see cref="TextPolicy.Dynamic"/> label. Saying something into a UiText label
        /// puts two writers on it; this refuses loudly rather than leaving the label to fight.
        /// </summary>
        public void Say(string english)
        {
            if (Text == null) return;
            if (_policy == TextPolicy.UiText)
                throw new InvalidOperationException($"'{Name}' is a UiText label: the pipeline writes it. Create it Dynamic to write it from code.");

            Text.text = TranslatorCore.TranslateOwnUIDynamic(english ?? "", Text);
            Remeasure();
        }

        /// <summary>
        /// Write text that is already what it should be — composed by the caller from translated
        /// fragments and data, or a name, a code, a number.
        /// </summary>
        public void Show(string text)
        {
            if (Text == null) return;
            Text.text = text ?? "";
            Remeasure();
        }

        /// <summary>Recolour, by role.</summary>
        public Tone Tone
        {
            set { if (Text != null) Text.color = Tones.Colour(value); }
        }

        /// <summary>Italic on or off — a status that is provisional, a name that is absent.</summary>
        public bool Italic
        {
            set
            {
                if (Text == null) return;
                bool bold = Text.fontStyle == FontStyle.Bold || Text.fontStyle == FontStyle.BoldAndItalic;
                Text.fontStyle = value ? (bold ? FontStyle.BoldAndItalic : FontStyle.Italic)
                                       : (bold ? FontStyle.Bold : FontStyle.Normal);
            }
        }

        /// <summary>
        /// Keep the room its words take right now, so a row handing out its width cannot crush
        /// this label to nothing — a Text given no width does not clip, it wraps, one syllable per
        /// line. For a word or a count drawn among chips; measured once, when the words are set.
        /// </summary>
        public void FitWords()
        {
            if (Text == null) return;
            UIFactory.SetLayoutElement(Text.gameObject, minWidth: Mathf.CeilToInt(Text.preferredWidth));
        }

        /// <summary>Bold on or off.</summary>
        public bool Bold
        {
            set
            {
                if (Text == null) return;
                bool italic = Text.fontStyle == FontStyle.Italic || Text.fontStyle == FontStyle.BoldAndItalic;
                Text.fontStyle = value ? (italic ? FontStyle.BoldAndItalic : FontStyle.Bold)
                                       : (italic ? FontStyle.Italic : FontStyle.Normal);
            }
        }

        /// <summary>
        /// The button holding this label, if any, is told its width may have changed: a count
        /// added at refresh time arrives long after the button was built.
        /// </summary>
        private void Remeasure()
        {
            var parent = Text.transform.parent;
            if (parent != null) ScopeMarks.Fit(parent.gameObject);
        }
    }

    /// <summary>
    /// A button: a verb, enabled or not, and what happens when it is pressed.
    ///
    /// ⚠ <see cref="Enabled"/> greys the button AND its marks and label in one act. Setting
    /// `interactable` alone is how a dead control kept the brightest mark on the card.
    /// </summary>
    public sealed class ButtonHandle : Handle
    {
        internal readonly ButtonRef Ref;
        private Action _clicked;
        private bool _wired;

        internal ButtonHandle(ButtonRef button) { Ref = button; }

        internal override GameObject Object => Ref?.Component != null ? Ref.Component.gameObject : null;

        /// <summary>The label inside, for a hint or a mark on it.</summary>
        public LabelHandle Text => Ref?.ButtonText != null ? new LabelHandle(Ref.ButtonText, TextPolicy.Dynamic) : null;

        /// <summary>Whether it can be pressed. Greys the label and the scope marks with it.</summary>
        public bool Enabled
        {
            get => Ref?.Component != null && Ref.Component.interactable;
            set
            {
                if (Ref?.Component == null) return;
                Ref.Component.interactable = value;
                ScopeMarks.Tint(Ref, value);
            }
        }

        /// <summary>The verb on it, translated as it is written.</summary>
        public string Label
        {
            set { Text?.Say(value); }
        }

        /// <summary>Recolour for another purpose — a confirm that turns dangerous.</summary>
        /// <summary>
        /// Whether what this button opens is on screen right now.
        ///
        /// 🔴 **A button that opens a window has to say the window is already there.** Left
        /// looking exactly as it did before, it invites a second click on something that has
        /// already happened — and a second click used to do nothing at all, which reads as the
        /// button being broken.
        ///
        /// ⚠ **Lit, not greyed, and that is a decision.** Greying says "not now, later"; here the
        /// act is available, it has simply already been done — and the way out is the same button.
        /// Greying it would also strand somebody whose window is behind another one, with nothing
        /// left to bring it forward. Pressing it again closes: the shape this project already uses
        /// for `Edit in browser` / `Stop browser session` and for `Compare` / `Stop comparison`.
        ///
        /// ⚠ **The look is the active TAB's**, not a new one: same background, same bold. A player
        /// meets that picture on every tabbed panel in this mod, and it already means "this is the
        /// one you are on".
        /// </summary>
        public bool Showing
        {
            set
            {
                if (Ref?.Component == null || _showing == value) return;
                _showing = value;

                if (value)
                {
                    if (_resting == null) _resting = Ref.Component.colors;

                    var lit = Ref.Component.colors;
                    lit.normalColor = UIStyles.TabActiveBackground;
                    lit.highlightedColor = UIStyles.TabActiveBackground;
                    lit.pressedColor = UIStyles.TabActiveBackground;
                    Ref.Component.colors = lit;

                    if (Ref.ButtonText != null) Ref.ButtonText.fontStyle = FontStyle.Bold;
                }
                else
                {
                    if (_resting.HasValue) Ref.Component.colors = _resting.Value;
                    if (Ref.ButtonText != null) Ref.ButtonText.fontStyle = FontStyle.Normal;
                }
            }
        }

        // What it looked like before it was lit — read once, so restoring cannot drift from the
        // tone the button was built with.
        private UnityEngine.UI.ColorBlock? _resting;
        private bool _showing;

        public ButtonTone Tone
        {
            set { if (Object != null) UIStyles.SetBackground(Object, Tones.ButtonFill(value)); }
        }

        /// <summary>Pressed. Every subscriber runs, in order.</summary>
        public event Action Clicked
        {
            add
            {
                _clicked += value;
                if (_wired || Ref == null) return;
                _wired = true;
                // ButtonRef's own listener, compiled inside UniverseLib for both runtimes — the
                // only place a UnityEvent may be subscribed from the Core (see CLAUDE.md).
                Ref.OnClick += () => _clicked?.Invoke();
            }
            remove { _clicked -= value; }
        }

        /// <summary>
        /// Busy: disabled under a label that says what is happening ("Fetching…"), until
        /// <see cref="Enabled"/> and <see cref="Label"/> are set again.
        /// </summary>
        public void Busy(string english)
        {
            Label = english;
            Enabled = false;
        }

        /// <summary>Which copy this button aims at, when it changes after construction.</summary>
        public void Retarget(EditSide side) { ScopeMarks.Retarget(Ref, side); }
    }

    /// <summary>A text field: its text, whether it may be typed into, and when it changed.</summary>
    public sealed class FieldHandle : Handle
    {
        internal readonly InputFieldRef Ref;

        /// <summary>
        /// The field as an area a body divides its height between — only a field that scrolls
        /// (<c>scroll: true</c>) has one; a growing field takes what its text asks for and is
        /// nobody's to divide.
        /// </summary>
        public ISharedArea Area { get; internal set; }

        internal FieldHandle(InputFieldRef field) { Ref = field; }

        internal override GameObject Object => Ref?.Component != null ? Ref.Component.gameObject : null;

        public string Text
        {
            get => Ref?.Text ?? "";
            set { if (Ref != null) Ref.Text = value ?? ""; }
        }

        public bool Enabled
        {
            get => Ref?.Component != null && Ref.Component.interactable;
            set { if (Ref?.Component != null) Ref.Component.interactable = value; }
        }

        /// <summary>
        /// How wide the words typed in it are, on one line, in the canvas's units (what the field would need not to cut them; its own inset is not
        /// counted). ⚠ Measured by the text component, which wraps nothing here: a field of one line.
        /// </summary>
        public float ContentWidth
        {
            get
            {
                var text = Ref?.Component?.textComponent;
                return text != null ? text.preferredWidth : 0f;
            }
        }

        /// <summary>The caret is in it: somebody is typing here.</summary>
        public bool Focused => Ref?.Component != null && Ref.Component.isFocused;

        /// <summary>Typed into. InputFieldRef's own C# event — never a UnityEvent from the Core.</summary>
        public event Action<string> Changed
        {
            add { if (Ref != null) Ref.OnValueChanged += value; }
            remove { if (Ref != null) Ref.OnValueChanged -= value; }
        }

        /// <summary>
        /// Enter was pressed in this field.
        ///
        /// ⚠ **Wire it to the same act as the button beside it, never to a second copy of it.** A
        /// field with a Save button has one action and two ways to reach it; two implementations
        /// is how one of them comes to lack the other's conditions.
        ///
        /// ⚠ Not "the edit ended": losing focus is not submitting, and a field that saved on focus
        /// loss would save when somebody clicked Cancel. See UIHelpers.AddSubmitListener.
        /// </summary>
        public void Submitted(Action<string> act)
        {
            if (Ref?.Component == null || act == null) return;
            UIHelpers.AddSubmitListener(Ref.Component, act);
        }
    }

    /// <summary>A box that is on or off.</summary>
    public sealed class ToggleHandle : Handle
    {
        internal readonly Toggle Toggle;
        internal readonly GameObject Row;
        private readonly LabelHandle _label;

        internal ToggleHandle(GameObject row, Toggle toggle, LabelHandle label)
        {
            Row = row;
            Toggle = toggle;
            _label = label;
        }

        internal override GameObject Object => Row;

        /// <summary>The words beside the box.</summary>
        public LabelHandle Text => _label;

        public bool IsOn
        {
            get => Toggle != null && Toggle.isOn;
            set { if (Toggle != null) Toggle.isOn = value; }
        }

        public bool Enabled
        {
            get => Toggle != null && Toggle.interactable;
            set
            {
                if (Toggle == null) return;
                Toggle.interactable = value;
                if (_label != null) _label.Tone = value ? Tone.Plain : Tone.Muted;
            }
        }

        /// <summary>Flipped by the person. Through UIHelpers: the Il2Cpp delegate conversion lives there.</summary>
        public void OnChanged(Action<bool> handler) { UIHelpers.AddToggleListener(Toggle, handler); }

        private GameObject _mixed;

        /// <summary>
        /// The box shows a dash: SOME of what it stands for is ticked, not all, not none — a section's box over its lines. Written by the
        /// code, as a chip's letter is: the document says a box, the code says its state. The dash is drawn OVER an unticked box (the code
        /// unticks it first, as it sets any state), takes no click, and goes when the code says so; a click on the box is the person's, the
        /// code decides what a click on « some » means (the web's: tick all).
        ///
        /// 🔴 A bar of its own (an `Image`), never a glyph: no font is asked for a dash, so no game's font can lack it.
        /// </summary>
        public bool Mixed
        {
            get => _mixed != null && _mixed.activeSelf;
            set
            {
                if (Row == null) return;
                if (value && _mixed == null) _mixed = MakeMixed();
                if (_mixed != null) _mixed.SetActive(value);
            }
        }

        private GameObject MakeMixed()
        {
            var box = TransformFind.Path(Row.transform, "Background");   // never Transform.Find: the engine's own string lookup is stripped or reshaped on some IL2CPP builds (TransformFind)
            if (box == null) return null;
            var bar = UniverseLib.UI.UIFactory.CreateUIObject("Mixed", box.gameObject);
            var image = bar.AddComponent<Image>();
            image.color = UIStyles.TextAccent;
            image.raycastTarget = false;
            // The box lays its children out to fill it; the dash is placed by hand, centred, and out of that layout.
            bar.AddComponent<LayoutElement>().ignoreLayout = true;
            var rect = bar.GetComponent<RectTransform>();
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
            rect.anchoredPosition = Vector2.zero;
            rect.sizeDelta = new Vector2(10f, 2f);
            return bar;
        }
    }

    /// <summary>
    /// The colours behind the tones — one table, read by every component.
    ///
    /// ⚠ Every member `internal`, not merely the class: the frontier check reads `public` as a
    /// word, and a public member of an internal class is the kind of thing that becomes public
    /// the day somebody changes the class.
    /// </summary>
    internal static class Tones
    {
        internal static Color Colour(Tone tone)
        {
            switch (tone)
            {
                case Tone.Secondary: return UIStyles.TextSecondary;
                case Tone.Muted: return UIStyles.TextMuted;
                case Tone.Accent: return UIStyles.TextAccent;
                case Tone.Success: return UIStyles.StatusSuccess;
                case Tone.Warning: return UIStyles.StatusWarning;
                case Tone.Error: return UIStyles.StatusError;
                case Tone.Info: return UIStyles.StatusInfo;
                case Tone.Neutral: return UIStyles.StatusNeutral;
                default: return UIStyles.TextPrimary;
            }
        }

        internal static Color ButtonFill(ButtonTone tone)
        {
            switch (tone)
            {
                case ButtonTone.Primary: return UIStyles.ButtonPrimary;
                case ButtonTone.Success: return UIStyles.ButtonSuccess;
                case ButtonTone.Warning: return UIStyles.ButtonWarning;
                case ButtonTone.Danger: return UIStyles.ButtonDanger;
                case ButtonTone.Link: return UIStyles.ButtonLink;
                default: return UIStyles.ButtonSecondary;
            }
        }

        internal static TextAnchor Anchor(Placement placement)
        {
            switch (placement)
            {
                case Placement.TopLeft: return TextAnchor.UpperLeft;
                case Placement.TopCenter: return TextAnchor.UpperCenter;
                case Placement.TopRight: return TextAnchor.UpperRight;
                case Placement.MiddleCenter: return TextAnchor.MiddleCenter;
                case Placement.MiddleRight: return TextAnchor.MiddleRight;
                case Placement.BottomLeft: return TextAnchor.LowerLeft;
                case Placement.BottomCenter: return TextAnchor.LowerCenter;
                case Placement.BottomRight: return TextAnchor.LowerRight;
                default: return TextAnchor.MiddleLeft;
            }
        }
    }
}
