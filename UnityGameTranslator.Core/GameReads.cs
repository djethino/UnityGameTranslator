using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.Engine;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The game reads the text of its own component — to compare it with its line and move a dialogue
    /// on, to know a reveal has ended. It finds our translation, the comparison never holds, and the
    /// game waits for ever. With « Return original text to the game » on, it reads its own text; the
    /// screen keeps the translation.
    ///
    /// ⚠ Off by default, per game, kept in the translation file: a game that MEASURES what it reads
    /// (a tooltip that wraps past N characters) is right to read the translation.
    /// ⚠ The hooks are placed the first time the setting is on, and only then: a game that does not
    /// need it pays nothing, and its getters are left as they are.
    /// </summary>
    internal static class GameReads
    {
        private static readonly GameTextPairs _pairs =
            ForgetByNumber.Tracked(new GameTextPairs(), (pairs, id) => pairs.Forget(id));

        private static Action<MethodInfo, MethodInfo, MethodInfo> _patcher;
        private static bool _placed;

        // The mod's own reads want what the component HOLDS, and so does Unity while it draws.
        [ThreadStatic] private static int _ownRead;
        [ThreadStatic] private static int _ownWrite;
        private static bool _drawing;

        /// <summary>Why this game cannot be given its text back, or null when it can.</summary>
        internal static string Refusal { get; private set; }

        /// <summary>
        /// The patcher every other hook went through, kept for the day the setting is turned on.
        /// </summary>
        internal static void Ready(Action<MethodInfo, MethodInfo, MethodInfo> patcher)
        {
            _patcher = patcher;
            Refusal = TmpGetter() == null && UiTextGetter() == null
                ? "Not available in this game: its text components do not allow it." : null;
            Follow();
        }

        /// <summary>The setting moved (or was read from a file): the hooks it needs.</summary>
        internal static void Follow()
        {
            if (!TranslatorCore.ReturnOriginalText || _placed || _patcher == null) return;
            if (Refusal != null)
            {
                if (DiagnosticOnce.First("GameReads.refused", ""))
                    TranslatorCore.LogWarning($"[GameReads] Return original text to the game: {Refusal}");
                return;
            }
            _placed = true;

            var postfix = typeof(GameReads).GetMethod(nameof(GetText_Postfix), BindingFlags.Static | BindingFlags.Public);
            Place(TmpGetter(), null, postfix, "TextMeshPro");

            // UI.Text draws from its own getter: Unity's drawing pass must be told apart first.
            var uiText = UiTextGetter();
            if (uiText != null && Place(DrawingPass(),
                    typeof(GameReads).GetMethod(nameof(Drawing_Prefix), BindingFlags.Static | BindingFlags.Public),
                    typeof(GameReads).GetMethod(nameof(Drawing_Postfix), BindingFlags.Static | BindingFlags.Public), "the drawing pass"))
                Place(uiText, null, postfix, "UI.Text");
        }

        private static bool Place(MethodInfo target, MethodInfo prefix, MethodInfo postfix, string what)
        {
            if (target == null) return false;
            // One hook the runtime refuses costs that kind of text, never the game.
            try { _patcher(target, prefix, postfix); }
            catch (Exception ex) { Faults.Say("GameReads.Place", ex, what); return false; }
            TranslatorCore.LogInfo($"[GameReads] The game reads its original text back: {what}");
            return true;
        }

        /// <summary>
        /// TMP's text getter, when it can be hooked. 🔴 On IL2CPP a getter that only returns a field
        /// has no code of its own (see TranslatorPatches.FieldGettersPatchable) and hooking it kills
        /// the game. TMP's has a body of its own from the version that tests its backing array first:
        /// that member is the proof (eleven games read, 2026-12-22: alone in the ten that have it,
        /// shared by eight methods in the one that does not). TMP draws from its field, not from here.
        /// </summary>
        private static MethodInfo TmpGetter()
        {
            var getter = TypeHelper.TMP_TextProp?.GetMethod;
            if (getter == null || !IsIl2Cpp) return getter;
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            return Members.FieldOrProperty(TypeHelper.TMP_TextType, "m_IsTextBackingStringDirty", any) != null ? getter : null;
        }

        /// <summary>UI.Text's getter only returns its field: Mono only, and only where the drawing pass is known.</summary>
        private static MethodInfo UiTextGetter() =>
            IsIl2Cpp || DrawingPass() == null ? null : TypeHelper.UI_TextProp?.GetMethod;

        private static MethodInfo DrawingPass() =>
            TypeHelper.UI_TextType?.Assembly.GetType("UnityEngine.UI.CanvasUpdateRegistry")
                ?.GetMethod("PerformUpdate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

        private static bool IsIl2Cpp => TranslatorCore.Adapter?.IsIL2CPP == true;

        public static void Drawing_Prefix() => _drawing = true;
        public static void Drawing_Postfix() => _drawing = false;

        public static void GetText_Postfix(object __instance, ref string __result)
        {
            if (_ownRead > 0 || _drawing || !TranslatorCore.ReturnOriginalText || string.IsNullOrEmpty(__result)) return;
            // Off the main thread an object's number cannot be asked for: the game reads what is held.
            if (_pairs.Count == 0 || !TranslatorCore.IsMainThread) return;
            try { __result = _pairs.ForGame(TypeHelper.GetInstanceID(__instance), __result); }
            // Inside the game's own read: it then gets what the component holds, and it is said.
            catch (Exception ex) { Faults.Say("GameReads.GetText", ex, __instance?.GetType().Name); }
        }

        /// <summary>The mod reads a component: what it holds, never the original.</summary>
        internal static void BeginOwnRead() => _ownRead++;
        internal static void EndOwnRead() => _ownRead--;

        /// <summary>
        /// A write went through a text setter's hook. Kept whether or not the setting is on: it is
        /// turned on by somebody whose dialogue is stuck, and the line already on screen must follow.
        /// </summary>
        internal static void NoteGameWrite(object instance, string game, string shown)
        {
            if (_ownWrite > 0 || Refusal != null || instance == null || !TranslatorCore.IsMainThread) return;
            bool same = string.Equals(game, shown, StringComparison.Ordinal);
            if (same && _pairs.Count == 0) return;
            if (!same && instance is Component c && TranslatorCore.IsOwnUI(c)) return;
            _pairs.GameWrote(TypeHelper.GetInstanceID(instance), game, shown);
        }

        /// <summary>The mod writes a component itself: <paramref name="write"/>, and what it stood for is kept.</summary>
        internal static bool OwnWrite(object component, Func<bool> write)
        {
            bool follow = Refusal == null && TranslatorCore.IsMainThread
                          && !(component is Component c && TranslatorCore.IsOwnUI(c));
            string before = follow ? TypeHelper.GetText(component) : null;
            bool written;
            _ownWrite++;
            try { written = write(); }
            finally { _ownWrite--; }
            if (follow && written)
                _pairs.ModWrote(TypeHelper.GetInstanceID(component), before, TypeHelper.GetText(component));
            return written;
        }
    }
}
