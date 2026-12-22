using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Centralized type resolution for Unity/TMPro types via reflection.
    /// Avoids direct compile-time references to TMPro/UI types that crash on IL2CPP
    /// when the standard assemblies aren't compatible with IL2CPP proxy types.
    ///
    /// Pattern inspired by CustomFontLoader.InitializeTypes() — resolve once, cache forever.
    /// </summary>
    public static class TypeHelper
    {
        private static bool _initialized = false;

        #region Resolved Types

        /// <summary>TMPro.TMP_Text or TMProOld.TMP_Text</summary>
        public static Type TMP_TextType { get; private set; }

        /// <summary>UnityEngine.UI.Text</summary>
        public static Type UI_TextType { get; private set; }

        /// <summary>UnityEngine.TextMesh</summary>
        public static Type TextMeshType { get; private set; }

        /// <summary>TMPro.TMP_FontAsset or TMProOld.TMP_FontAsset</summary>
        public static Type TMP_FontAssetType { get; private set; }

        /// <summary>TMPro.TMP_InputField or TMProOld.TMP_InputField</summary>
        public static Type TMP_InputFieldType { get; private set; }

        /// <summary>UnityEngine.UI.InputField</summary>
        public static Type UI_InputFieldType { get; private set; }

        /// <summary>
        /// NGUI's UIInput, when the game has it. Its one label shows what was typed — or, while
        /// nothing is, the field's hint (defaultText), which is the game's own text and translated like
        /// any. So it is an input for the typed-text mirror (<see cref="GetInputFieldText"/>), never a
        /// textComponent excluded whole (<see cref="GetInputFieldTextComponent"/> answers null for it).
        /// </summary>
        public static Type NGUI_InputType { get; private set; }
        /// <summary>The type of UIInput's label (NGUI's UILabel).</summary>
        public static Type NGUI_LabelType { get; private set; }
        private static PropertyInfo NGUI_Input_ValueProp;
        private static FieldInfo NGUI_Input_LabelField;
        private static PropertyInfo NGUI_Input_LabelProp;
        private static MemberInfo NGUI_Input_Selection;

        /// <summary>UnityEngine.Font</summary>
        public static Type FontType { get; private set; }

        /// <summary>Whether we're using TMProOld namespace instead of TMPro</summary>
        public static bool UseAlternateTMP { get; private set; }

        #endregion

        #region Cached PropertyInfo / MethodInfo

        // TMP_Text properties
        public static PropertyInfo TMP_TextProp { get; private set; }      // .text
        public static PropertyInfo TMP_FontProp { get; private set; }      // .font
        public static PropertyInfo TMP_FontSizeProp { get; private set; }  // .fontSize

        // UI.Text properties
        public static PropertyInfo UI_TextProp { get; private set; }       // .text
        public static PropertyInfo UI_FontProp { get; private set; }       // .font
        public static PropertyInfo UI_FontSizeProp { get; private set; }   // .fontSize

        // TextMesh properties
        public static PropertyInfo TextMesh_TextProp { get; private set; }  // .text
        public static PropertyInfo TextMesh_FontProp { get; private set; }  // .font

        // TMP_InputField.textComponent
        public static PropertyInfo TMP_InputField_TextComponentProp { get; private set; }

        // UI InputField.textComponent
        public static PropertyInfo UI_InputField_TextComponentProp { get; private set; }

        // TMP_InputField.text / UI InputField.text (current typed value)
        public static PropertyInfo TMP_InputField_TextProp { get; private set; }
        public static PropertyInfo UI_InputField_TextProp { get; private set; }

        // TMP_Text.ForceMeshUpdate()
        public static MethodInfo TMP_ForceMeshUpdateMethod { get; private set; }

        #endregion

        /// <summary>
        /// Initialize all type references via reflection.
        /// Must be called early in mod initialization (before patches or scanning).
        /// Safe to call multiple times — only initializes once.
        /// </summary>
        public static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                ResolveTypes();
                ResolveProperties();
                LogResults();
            }
            catch (Exception ex)
            {
                TranslatorCore.LogError($"[TypeHelper] Initialization error: {ex.Message}");
            }
        }

        /// <summary>
        /// Re-attempt type resolution for types that weren't found on first pass.
        /// On IL2CPP, assemblies may be loaded lazily after initial init.
        /// Call this before patches or scanning if TMP types are still null.
        /// </summary>
        public static void TryResolveIfNeeded()
        {
            if (TMP_TextType != null) return; // Already resolved

            try
            {
                TranslatorCore.LogInfo("[TypeHelper] Re-attempting TMP type resolution (late-loaded assemblies)...");
                ResolveTypes();
                if (TMP_TextType != null)
                {
                    ResolveProperties();
                    LogResults();
                }
                else
                {
                    TranslatorCore.LogWarning("[TypeHelper] TMP types still not found after re-scan");
                }
            }
            catch (Exception ex)
            {
                TranslatorCore.LogError($"[TypeHelper] Re-resolve error: {ex.Message}");
            }
        }

        private static void ResolveTypes()
        {
            // UI.Text and InputField - standard Unity types
            if (UI_TextType == null)
                UI_TextType = FindType("UnityEngine.UI.Text");
            if (UI_InputFieldType == null)
                UI_InputFieldType = FindType("UnityEngine.UI.InputField");
            if (NGUI_InputType == null)
                NGUI_InputType = FindNguiInput();

            // TextMesh - legacy 3D text
            if (TextMeshType == null)
                TextMeshType = typeof(TextMesh);

            // Font
            if (FontType == null)
                FontType = typeof(Font);

            // TMP types - already resolved?
            if (TMP_TextType != null) return;

            // Prefer TMProOld (alternate TMP), fallback to TMPro
            Type tmpOldText = FindType("TMProOld.TMP_Text");
            Type tmpOldFontAsset = FindType("TMProOld.TMP_FontAsset");
            Type tmpOldInputField = FindType("TMProOld.TMP_InputField");

            if (tmpOldText != null)
            {
                TMP_TextType = tmpOldText;
                TMP_FontAssetType = tmpOldFontAsset;
                TMP_InputFieldType = tmpOldInputField;
                UseAlternateTMP = true;
                TranslatorCore.LogInfo("[TypeHelper] Using TMProOld types");
                return;
            }

            // Standard TMPro namespace
            TMP_TextType = FindType("TMPro.TMP_Text");
            if (TMP_TextType != null)
            {
                TMP_FontAssetType = FindType("TMPro.TMP_FontAsset");
                TMP_InputFieldType = FindType("TMPro.TMP_InputField");
                UseAlternateTMP = false;
                return;
            }

            // IL2CPP: types may be in Il2Cpp-prefixed assemblies but keep their original namespace.
            // Or they may have Il2Cpp-prefixed type names. Try common IL2CPP patterns.
            // On MelonLoader IL2CPP, the type might be in assembly "Il2CppTMPro" but namespace is still "TMPro"
            // FindType already scans all assemblies, so if the namespace is "TMPro" it would have been found above.
            // The issue is the assemblies may not be loaded yet at init time.
            // Log all loaded assemblies containing "TMP" for diagnostics.
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string asmName = asm.GetName().Name;
                if (asmName.IndexOf("TMP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    asmName.IndexOf("TextMesh", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    TranslatorCore.LogInfo($"[TypeHelper] Found TMP-related assembly: {asmName}");
                    // The types that load (AssemblyTypes: GetTypes refuses a whole assembly for one —
                    // and a TMP assembly refused whole is TMP never found, without a word).
                    foreach (var type in AssemblyTypes.Of(asm))
                    {
                        if (type.Name == "TMP_Text" && TMP_TextType == null)
                        {
                            TMP_TextType = type;
                            TranslatorCore.LogInfo($"[TypeHelper] Found TMP_Text: {type.FullName} in {asmName}");
                        }
                        else if (type.Name == "TMP_FontAsset" && TMP_FontAssetType == null)
                        {
                            TMP_FontAssetType = type;
                        }
                        else if (type.Name == "TMP_InputField" && TMP_InputFieldType == null)
                        {
                            TMP_InputFieldType = type;
                        }
                    }
                }
            }

            UseAlternateTMP = false;
        }

        private static void ResolveProperties()
        {
            var pubInst = BindingFlags.Public | BindingFlags.Instance;

            // TMP_Text
            if (TMP_TextType != null)
            {
                TMP_TextProp = TMP_TextType.GetProperty("text", pubInst);
                TMP_FontProp = TMP_TextType.GetProperty("font", pubInst);
                TMP_FontSizeProp = TMP_TextType.GetProperty("fontSize", pubInst);
                TMP_ForceMeshUpdateMethod = TMP_TextType.GetMethod("ForceMeshUpdate", pubInst, null, Type.EmptyTypes, null);
            }

            // UI.Text
            if (UI_TextType != null)
            {
                UI_TextProp = UI_TextType.GetProperty("text", pubInst);
                UI_FontProp = UI_TextType.GetProperty("font", pubInst);
                UI_FontSizeProp = UI_TextType.GetProperty("fontSize", pubInst);
            }

            // TextMesh
            if (TextMeshType != null)
            {
                TextMesh_TextProp = TextMeshType.GetProperty("text", pubInst);
                TextMesh_FontProp = TextMeshType.GetProperty("font", pubInst);
            }

            // TMP_InputField.textComponent + .text
            if (TMP_InputFieldType != null)
            {
                TMP_InputField_TextComponentProp = TMP_InputFieldType.GetProperty("textComponent", pubInst);
                TMP_InputField_TextProp = TMP_InputFieldType.GetProperty("text", pubInst);
            }

            // UI InputField.textComponent + .text
            if (UI_InputFieldType != null)
            {
                UI_InputField_TextComponentProp = UI_InputFieldType.GetProperty("textComponent", pubInst);
                UI_InputField_TextProp = UI_InputFieldType.GetProperty("text", pubInst);
            }

            // NGUI UIInput.value (what was typed) + UIInput.selection (the field being typed in)
            if (NGUI_InputType != null)
            {
                NGUI_Input_ValueProp = NGUI_InputType.GetProperty("value", pubInst);
                NGUI_Input_LabelField = NGUI_InputType.GetField("label", pubInst);
                if (NGUI_Input_LabelField == null) NGUI_Input_LabelProp = NGUI_InputType.GetProperty("label", pubInst);
                NGUI_LabelType = NGUI_Input_LabelField?.FieldType ?? NGUI_Input_LabelProp?.PropertyType;
                var pubStatic = BindingFlags.Public | BindingFlags.Static;
                NGUI_Input_Selection = (MemberInfo)NGUI_InputType.GetField("selection", pubStatic)
                                       ?? NGUI_InputType.GetProperty("selection", pubStatic);
            }
        }

        /// <summary>
        /// NGUI's UIInput, recognised by what it is rather than by its name alone — "UIInput" is a
        /// name any game may give a class of its own: a component whose <c>label</c> is a UILabel and
        /// whose <c>value</c> is a string. IL2CPP interop puts it under the Il2Cpp namespace.
        /// </summary>
        private static Type FindNguiInput()
        {
            foreach (string name in new[] { "UIInput", "Il2Cpp.UIInput" })
            {
                var type = AssemblyTypes.Find(name);
                if (type == null || !typeof(Component).IsAssignableFrom(type)) continue;
                var pubInst = BindingFlags.Public | BindingFlags.Instance;
                Type labelType = type.GetField("label", pubInst)?.FieldType ?? type.GetProperty("label", pubInst)?.PropertyType;
                if (labelType == null || labelType.Name != "UILabel") continue;
                if (type.GetProperty("value", pubInst)?.PropertyType != typeof(string)) continue;
                return type;
            }
            return null;
        }

        /// <summary>An NGUI field's label (UIInput.label), or null.</summary>
        public static object NguiInputLabel(object input)
        {
            if (NGUI_InputType == null || input == null || !NGUI_InputType.IsInstanceOfType(input)) return null;
            try
            {
                return NGUI_Input_LabelField != null ? NGUI_Input_LabelField.GetValue(input)
                     : NGUI_Input_LabelProp?.GetValue(input, null);
            }
            // NGUI's own member, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.NguiInputLabel", ex); return null; }
        }

        /// <summary>
        /// Whether <paramref name="label"/> is the label of NGUI field <paramref name="input"/> showing
        /// what was typed: NGUI shows the typed text whenever there is some, the hint (the game's
        /// own text) only when there is none — structural, whatever slice of it is in view.
        /// </summary>
        public static bool IsTypedNguiLabel(object input, object label)
        {
            var own = NguiInputLabel(input);
            if (own == null || label == null) return false;
            int a = GetInstanceID(own), b = GetInstanceID(label);
            return a != -1 && a == b && !string.IsNullOrEmpty(GetInputFieldText(input));
        }

        /// <summary>The NGUI field being typed in (UIInput.selection), or null.</summary>
        public static object NguiSelectedInput()
        {
            if (NGUI_Input_Selection == null) return null;
            try
            {
                object selected = NGUI_Input_Selection is FieldInfo field ? field.GetValue(null)
                                : ((PropertyInfo)NGUI_Input_Selection).GetValue(null, null);
                return selected != null && IsUnityObjectAlive(selected) ? selected : null;
            }
            // NGUI's own static, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.NguiSelectedInput", ex); return null; }
        }

        private static void LogResults()
        {
            TranslatorCore.LogInfo($"[TypeHelper] Types resolved: TMP_Text={TMP_TextType != null}, UI.Text={UI_TextType != null}, TextMesh={TextMeshType != null}");
            TranslatorCore.LogInfo($"[TypeHelper] TMP_FontAsset={TMP_FontAssetType != null}, TMP_InputField={TMP_InputFieldType != null}, UI.InputField={UI_InputFieldType != null}, NGUI UIInput={NGUI_InputType != null}");
        }

        #region Type Helper Methods

        /// <summary>
        /// Find a type by full name across all loaded assemblies.
        /// </summary>
        private static Type FindType(string fullName) => AssemblyTypes.Find(fullName);

        /// <summary>
        /// Returns the component type category: "TMP", "Unity", "TextMesh", or null.
        /// </summary>
        public static string GetComponentType(object component)
        {
            if (component == null) return null;
            var type = component.GetType();

            if (TMP_TextType != null && TMP_TextType.IsAssignableFrom(type))
                return "TMP";
            if (UI_TextType != null && UI_TextType.IsAssignableFrom(type))
                return "Unity";
            if (TextMeshType != null && TextMeshType.IsAssignableFrom(type))
                return "TextMesh";

            return null;
        }

        #endregion

        #region Property Accessors

        /// <summary>
        /// Get the font name from a text component (TMP, UI.Text, or TextMesh).
        /// Returns null if component is null or font is not accessible.
        /// </summary>
        public static string GetFontName(object component)
        {
            if (component == null) return null;

            // GetFont says its own failures; a font destroyed since is recognised, not caught.
            object font = GetFont(component);
            if (font is UnityEngine.Object unityObj && unityObj != null)
                return unityObj.name;

            return null;
        }

        /// <summary>
        /// Get the font object from a text component.
        /// Returns TMP_FontAsset for TMP, Font for UI.Text/TextMesh.
        /// Uses cached PropertyInfo first, falls back to instance type reflection.
        /// </summary>
        public static object GetFont(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return null;

            try
            {
                // Try cached PropertyInfo first (fast path)
                var type = component.GetType();

                if (TMP_TextType != null && TMP_TextType.IsAssignableFrom(type) && TMP_FontProp != null)
                    return TMP_FontProp.GetValue(component, null);

                if (UI_TextType != null && UI_TextType.IsAssignableFrom(type) && UI_FontProp != null)
                    return UI_FontProp.GetValue(component, null);

                if (TextMeshType != null && TextMeshType.IsAssignableFrom(type) && TextMesh_FontProp != null)
                    return TextMesh_FontProp.GetValue(component, null);

                // Fallback: look up "font" property on the actual instance type
                // Handles cases where TypeHelper resolved a different type (e.g. TMProOld vs TMPro)
                var fontProp = type.GetProperty("font", BindingFlags.Public | BindingFlags.Instance);
                if (fontProp != null)
                    return fontProp.GetValue(component, null);
            }
            // The component's own font getter: its code, which may throw. Said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetFont", ex, component.GetType().Name); }

            return null;
        }

        /// <summary>
        /// Set the font on a text component.
        /// </summary>
        /// <param name="by">Filled in by the compiler: which code put the font, for the text trace.</param>
        public static void SetFont(object component, object font, [CallerMemberName] string by = null)
        {
            if (component == null || font == null) return;

            try
            {
                var type = component.GetType();
                PropertyInfo prop = null;

                // Find the right font property
                if (TMP_TextType != null && TMP_TextType.IsAssignableFrom(type) && TMP_FontProp != null && TMP_FontProp.CanWrite)
                    prop = TMP_FontProp;
                else if (UI_TextType != null && UI_TextType.IsAssignableFrom(type) && UI_FontProp != null && UI_FontProp.CanWrite)
                    prop = UI_FontProp;
                else if (TextMeshType != null && TextMeshType.IsAssignableFrom(type) && TextMesh_FontProp != null && TextMesh_FontProp.CanWrite)
                    prop = TextMesh_FontProp;

                // Fallback: look up "font" property on actual instance type
                if (prop == null)
                    prop = type.GetProperty("font", BindingFlags.Public | BindingFlags.Instance);

                if (prop == null || !prop.CanWrite)
                {
                    TranslatorCore.LogWarning($"[TypeHelper] SetFont failed: no writable font property on {type.Name} (asked by {by})");
                    return;
                }

                // On IL2CPP, the font object must be cast to the exact property type
                // using TryCast<T>(). Direct assignment of UnityEngine.Object to
                // Il2CppTMPro.TMP_FontAsset fails without proper IL2CPP casting.
                var expectedType = prop.PropertyType;
                var castedFont = Il2CppCast(font, expectedType);
                string from = TextTrace.On && prop.GetValue(component, null) is UnityEngine.Object was && was != null ? was.name : null;
                prop.SetValue(component, castedFont, null);
                if (TextTrace.On)
                    TextTrace.Font(GetInstanceID(component), type.Name,
                        component is Component c && c != null ? c.gameObject.name : "",
                        from, font is UnityEngine.Object now && now != null ? now.name : null, by);
            }
            catch (Exception ex)
            {
                // Log only once per error type to avoid spam
                if (!_setFontErrorLogged)
                {
                    _setFontErrorLogged = true;
                    TranslatorCore.LogWarning($"[TypeHelper] SetFont error on {component.GetType().Name}: {ex.Message}");
                }
            }
        }

        private static bool _setFontErrorLogged = false;

        /// <summary>
        /// Get fontSize from a text component (TMP_Text or UI.Text).
        /// Returns -1 if not accessible.
        /// </summary>
        public static float GetFontSize(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return -1f;

            try
            {
                var prop = FontSizePropOf(component.GetType());
                if (prop != null)
                {
                    var val = prop.GetValue(component, null);
                    return Convert.ToSingle(val);
                }
            }
            // The component's own fontSize getter: its code, which may throw. Said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetFontSize", ex, component.GetType().Name); }

            return -1f;
        }

        /// <summary>
        /// What a type has just taught us about its fontSize setter: how many times in a row it
        /// threw, and until when we leave it alone.
        /// </summary>
        private sealed class FontSizeRoute
        {
            public int ConsecutiveFailures;
        }

        /// <summary>
        /// The types whose fontSize setter is throwing on this runtime, and the pause we give them.
        ///
        /// 🔴 **Keyed by the TYPE, never globally and never by instance** (2026-09-18). Whether a
        /// property setter works is decided by the type and the runtime, not by the object: it
        /// threw 1 660 times in a single font refresh on one game, each throw caught, logged and
        /// immediately retried on the next component — a frame of seven seconds. A game using
        /// several text families has several routes, and each keeps its own first attempt.
        ///
        /// 🔴 **It lasts one PASS, and nothing about it is a clock.** A permanent refusal answers
        /// the burst and creates a worse bug: three failures during a scene teardown, and a
        /// component of that type spawned later never gets its size, silently, for the rest of the
        /// session. A cooldown in seconds answers it no better — the number would be invented, and
        /// nothing about this failure has anything to do with elapsed time.
        ///
        /// What the failure actually belongs to is the **pass**. The setter throws while a font is
        /// being swapped underneath it, so every component in that sweep throws the same way, and
        /// the next sweep starts in another state. So the count is cleared when a caller opens a
        /// run (<see cref="BeginFontSizeRun"/>), and within one run a type that has thrown three
        /// times running is left alone until the run ends. Worst case, three throws per type per
        /// pass instead of one per component; and a component created at any moment is served by
        /// the next pass, which begins with a clean slate.
        ///
        /// ⚠ Consecutive, counted on the type: a success resets it, so a destroyed object throwing
        /// here and there never adds up to a route being set aside.
        /// </summary>
        private static readonly ConcurrentDictionary<Type, FontSizeRoute> _fontSizeRoutes =
            new ConcurrentDictionary<Type, FontSizeRoute>();

        /// <summary>Failures in a row on one type before it is set aside for the rest of the run.</summary>
        private const int FontSizeGiveUpAfter = 3;

        /// <summary>
        /// A caller is about to set the size on many components: what the last run learnt does not
        /// apply to this one, so everything is asked again.
        /// </summary>
        public static void BeginFontSizeRun() => _fontSizeRoutes.Clear();

        /// <summary>
        /// Set fontSize on a text component (TMP_Text or UI.Text).
        /// </summary>
        // The fontSize property of a text type: TMP's (float), uGUI's (int), or whatever the type
        // itself calls fontSize.
        private static PropertyInfo FontSizePropOf(Type type)
        {
            if (TMP_TextType != null && TMP_TextType.IsAssignableFrom(type)) return TMP_FontSizeProp ?? type.GetProperty("fontSize", BindingFlags.Public | BindingFlags.Instance);
            if (UI_TextType != null && UI_TextType.IsAssignableFrom(type)) return UI_FontSizeProp ?? type.GetProperty("fontSize", BindingFlags.Public | BindingFlags.Instance);
            return type.GetProperty("fontSize", BindingFlags.Public | BindingFlags.Instance);
        }

        /// <summary>
        /// The size a component will actually hold once <paramref name="size"/> is written to it:
        /// rounded when its fontSize is a whole number (uGUI Text).
        ///
        /// 🔴 Compare against THIS, never the raw scaled size. A scaled 14.3 written to uGUI Text
        /// is held as 14, and 14 always differs from 14.3: the size was rewritten on every pass,
        /// forever, each write dirtying the text's layout (measured: tens of thousands of writes in
        /// a few minutes of one game).
        /// </summary>
        public static float HeldFontSize(object component, float size)
        {
            if (component == null) return size;
            var prop = FontSizePropOf(component.GetType());
            return prop != null && prop.PropertyType == typeof(int) ? (float)Math.Round(size) : size;
        }

        public static void SetFontSize(object component, float size)
        {
            if (component == null) return;

            var refusedType = component.GetType();
            var route = _fontSizeRoutes.GetOrAdd(refusedType, _ => new FontSizeRoute());

            if (route.ConsecutiveFailures >= FontSizeGiveUpAfter) return;

            try
            {
                var prop = FontSizePropOf(component.GetType());
                if (prop != null && prop.CanWrite)
                {
                    // Set with the correct type (float for TMP, int for UI.Text)
                    var propType = prop.PropertyType;
                    if (propType == typeof(int))
                        prop.SetValue(component, (int)Math.Round(size), null);
                    else
                        prop.SetValue(component, size, null);

                    // ⚠ CONSECUTIVE, which is what makes three the right number: a success clears
                    // the count, so a destroyed object throwing here and there never adds up to a
                    // route being abandoned. Only a type that fails three times running is one
                    // this runtime cannot set a size on.
                    if (route.ConsecutiveFailures != 0) route.ConsecutiveFailures = 0;
                    return;
                }
            }
            catch (Exception ex)
            {
                // The inner one, because the wrapper always says the same thing — "exception has
                // been thrown by the target of an invocation" names the mechanism and never the
                // cause. Said once per type, on the failure that settles it.
                route.ConsecutiveFailures++;
                if (route.ConsecutiveFailures == FontSizeGiveUpAfter)
                {
                    // Once per type and per run, and the INNER exception: the wrapper always says
                    // the same thing — "exception has been thrown by the target of an invocation"
                    // names the mechanism and never the cause.
                    var cause = ex.InnerException ?? ex;
                    TranslatorCore.LogWarning(
                        $"[TypeHelper] fontSize threw three times running on {refusedType.Name} "
                        + $"({cause.GetType().Name}: {cause.Message}) — left alone until the next pass.");
                }
            }
        }

        /// <summary>
        /// Get the text color from a TMP or UI.Text component.
        /// </summary>
        public static Color GetTextColor(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return Color.white;
            try
            {
                var type = component.GetType();
                var colorProp = type.GetProperty("color", BindingFlags.Public | BindingFlags.Instance);
                if (colorProp != null && colorProp.CanRead)
                {
                    var val = colorProp.GetValue(component, null);
                    if (val is Color c) return c;
                }
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetTextColor", ex, component.GetType().Name); }
            return Color.white;
        }

        /// <summary>
        /// Set the text color on a TMP or UI.Text component.
        /// </summary>
        public static void SetTextColor(object component, Color color)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return;
            try
            {
                var type = component.GetType();
                var colorProp = type.GetProperty("color", BindingFlags.Public | BindingFlags.Instance);
                if (colorProp != null && colorProp.CanWrite)
                {
                    colorProp.SetValue(component, color, null);
                }
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.SetTextColor", ex, component.GetType().Name); }
        }

        private static MethodInfo _methodInfoField;
        private static bool _methodInfoFieldSought;

        /// <summary>
        /// The machine code an IL2CPP method runs — the first field of its Il2CppMethodInfo, reached
        /// through the interop's NativeMethodInfoPtr field for it — or zero when this is not an
        /// IL2CPP interop method. Two methods with the same code are ONE function in the game: the
        /// linker folds identical bodies (TranslatorPatches, the hooks).
        /// </summary>
        public static IntPtr Il2CppNativeCode(MethodBase method)
        {
            if (!_methodInfoFieldSought)
            {
                _methodInfoFieldSought = true;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var utils = asm.GetType("Il2CppInterop.Common.Il2CppInteropUtils");
                    _methodInfoField = utils?.GetMethod("GetIl2CppMethodInfoPointerFieldForGeneratedMethod", BindingFlags.Public | BindingFlags.Static);
                    if (_methodInfoField != null) break;
                }
            }
            if (_methodInfoField == null || method == null) return IntPtr.Zero;
            var field = _methodInfoField.Invoke(null, new object[] { method }) as FieldInfo;
            if (field == null || field.FieldType != typeof(IntPtr)) return IntPtr.Zero;
            var info = (IntPtr)field.GetValue(null);
            return info == IntPtr.Zero ? IntPtr.Zero : System.Runtime.InteropServices.Marshal.ReadIntPtr(info);
        }

        /// <summary>
        /// A Font made from a font FILE — what Unity's Font(string path) does (Internal_CreateFontFromPath):
        /// the font's own data, not an OS font found by name. Null when this runtime can do neither.
        ///
        /// 🔴 Reflection only, never <c>new Font(path)</c> in the Core: an IL2CPP game's interop
        /// carries no Font(string) when the game never used it (Pixel Starships, Unity 6000.0), and a
        /// method NAMING it fails to compile there (pieges-projet §9). The engine's icall is always
        /// there: the interop exposes it as a static, and a bare object to give it is what the
        /// stripped constructor would have made (il2cpp_object_new, then the pointer constructor).
        /// Why a file and not CreateDynamicFontFromOSFont: that one is stripped on the same games,
        /// and was answered by pointing the game font's fontNames at ours — which a font with its own
        /// glyphs draws only for what it lacks (2026-10-02: a fallback changed nothing on screen).
        /// </summary>
        internal static Font NewFontFromFile(string path)
        {
            // Every way out that makes no font is said, once per file and reason: a replacement that
            // silently fell back to the fontNames trick looked like it had worked (2026-10-02).
            Font Refused(string why)
            {
                if (DiagnosticOnce.First("TypeHelper.NewFontFromFile", (path ?? "") + "\u0001" + why))
                    TranslatorCore.LogWarning($"[TypeHelper] no font made from file '{(path == null ? "(none)" : System.IO.Path.GetFileName(path))}': {why}");
                return null;
            }
            if (string.IsNullOrEmpty(path)) return Refused("no file found for it");
            if (!System.IO.File.Exists(path)) return Refused("the file is not there");
            var fontType = typeof(Font);
            try
            {
                var byPath = fontType.GetConstructor(new[] { typeof(string) });
                if (byPath != null) return byPath.Invoke(new object[] { path }) as Font ?? Refused("Font(path) gave nothing");

                var make = FontFromPathCall(fontType);
                if (make == null) return Refused("no Font(path) and no Internal_CreateFontFromPath on this runtime");
                var font = BareFont(out string noShell);
                if (ReferenceEquals(font, null)) return Refused(noShell);
                make(font, path);
                return font != null ? font : Refused("Internal_CreateFontFromPath made no font of it");
            }
            catch (Exception ex)
            {
                Faults.Say("TypeHelper.NewFontFromFile", ex, System.IO.Path.GetFileName(path));
                return null;
            }
        }

        /// <summary>Whether this runtime has the two engine calls <see cref="NewDynamicFont"/> is made of.</summary>
        internal static bool CanMakeDynamicFonts =>
            typeof(Font).GetMethod("Internal_CreateDynamicFont", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) != null
            && (typeof(Font).GetConstructor(new[] { typeof(IntPtr) }) == null || Il2CppFontClass(out _, out _));

        /// <summary>
        /// A Font with NO native side yet, for one engine call to make it — what Unity's own
        /// constructors are: Font(string[], int) calls Internal_CreateDynamicFont and nothing else,
        /// Font(path) Internal_CreateFontFromPath. Never <c>new Font()</c>: its constructor makes a
        /// native font first (Internal_CreateFont), and a dynamic font made over it is destroyed by the
        /// next Resources.UnloadUnusedAssets, DontUnloadUnusedAsset and the texts wearing it
        /// notwithstanding — measured, Mono and IL2CPP, 6000.3 (bench -probeMode fontunload), seen in
        /// a game as squares in place of letters after every unload (2026-10-03).
        /// Mono: an uninitialized object (a UnityEngine.Object's managed constructor does nothing).
        /// IL2CPP: il2cpp_object_new, then the interop's pointer constructor.
        /// </summary>
        private static Font BareFont(out string whyNot)
        {
            whyNot = null;
            var fontType = typeof(Font);
            var fromPointer = fontType.GetConstructor(new[] { typeof(IntPtr) });
            if (fromPointer == null)
                return (Font)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(fontType);
            if (!Il2CppFontClass(out IntPtr cls, out MethodInfo objectNew))
            {
                whyNot = objectNew == null ? "no il2cpp_object_new found" : "no IL2CPP class pointer for Font";
                return null;
            }
            // 🔴 ReferenceEquals, never `font == null` before the engine call: UnityEngine.Object's ==
            // calls a managed object with no native side null, and a bare Font has none until the
            // call makes it — every Font was refused here (2026-10-02).
            var font = fromPointer.Invoke(new object[] { (IntPtr)objectNew.Invoke(null, new object[] { cls }) }) as Font;
            if (ReferenceEquals(font, null)) whyNot = "the bare Font could not be made";
            return font;
        }

        /// <summary>IL2CPP's class pointer for Font and its object allocator; false when either is missing.</summary>
        private static bool Il2CppFontClass(out IntPtr cls, out MethodInfo objectNew)
        {
            cls = IntPtr.Zero;
            if (_classPointerStore == null)
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    _classPointerStore = asm.GetType("Il2CppInterop.Runtime.Il2CppClassPointerStore`1");
                    if (_classPointerStore != null) break;
                }
            Type il2cpp = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                if ((il2cpp = asm.GetType("Il2CppInterop.Runtime.IL2CPP")) != null) break;
            objectNew = il2cpp?.GetMethod("il2cpp_object_new", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(IntPtr) }, null);
            var classPtr = _classPointerStore?.MakeGenericType(typeof(Font)).GetField("NativeClassPtr", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (classPtr is IntPtr found) cls = found;
            return objectNew != null && cls != IntPtr.Zero;
        }

        /// <summary>
        /// An OS font by family names, made as Unity's own CreateDynamicFontFromOSFont makes it —
        /// a bare Font (<see cref="BareFont"/>), then the engine's <c>Internal_CreateDynamicFont</c> —
        /// for a runtime whose build stripped that shortcut but kept the engine call. A real dynamic font, drawn by legacy
        /// text like the shortcut's: a font made from a FILE is not one (new Font(path) is not dynamic,
        /// has no material, answers no character: it only feeds an SDF asset — bench, 2026-10-02).
        /// Null when the runtime has neither.
        /// </summary>
        internal static Font NewDynamicFont(string[] names, int size)
        {
            if (names == null || names.Length == 0) return null;
            string key = string.Join(", ", names);
            Font Refused(string why)
            {
                if (DiagnosticOnce.First("TypeHelper.NewDynamicFont", key + "\u0001" + why))
                    TranslatorCore.LogWarning($"[TypeHelper] no font made by name [{key}]: {why}");
                return null;
            }
            var fontType = typeof(Font);
            try
            {
                var make = fontType.GetMethod("Internal_CreateDynamicFont", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (make == null) return Refused("no Internal_CreateDynamicFont on this runtime");

                // The names as the engine's parameter takes them: string[] on Mono, the interop's
                // string array on IL2CPP (made from ours).
                var arrayType = make.GetParameters()[1].ParameterType;
                object array = arrayType.IsInstanceOfType(names) ? names
                    : arrayType.GetConstructor(new[] { typeof(string[]) })?.Invoke(new object[] { names });
                if (array == null) return Refused($"no way to hand the names as {arrayType.Name}");

                var font = BareFont(out string noShell);
                if (ReferenceEquals(font, null)) return Refused(noShell);
                make.Invoke(null, new object[] { font, array, size });
                return font != null ? font : Refused("Internal_CreateDynamicFont made no font of it");
            }
            catch (Exception ex)
            {
                Faults.Say("TypeHelper.NewDynamicFont", ex, key);
                return null;
            }
        }

        /// <summary>
        /// Font.Internal_CreateFontFromPath as this runtime can call it: on Unity 2023.1+ under IL2CPP
        /// its native entry with the path in a wrapper (SpanWrappers — the interop's own body throws
        /// MissingMethodException there, 2026-10-02), else the method itself. Null when neither exists.
        /// </summary>
        private static Action<Font, string> FontFromPathCall(Type fontType)
        {
            foreach (var method in fontType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (method.Name != "Internal_CreateFontFromPath_Injected") continue;
                var p = method.GetParameters();
                if (p.Length != 2 || p[0].ParameterType != fontType) continue;
                var shape = SpanWrappers.Of(method, 1);
                if (shape == null) continue;
                return (font, path) => SpanWrappers.WithText(shape, path, wrapper => method.Invoke(null, new object[] { font, wrapper }));
            }
            var plain = fontType.GetMethod("Internal_CreateFontFromPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null, new[] { fontType, typeof(string) }, null);
            return plain == null ? null : (Action<Font, string>)((font, path) => plain.Invoke(null, new object[] { font, path }));
        }

        private static Type _classPointerStore;
        private static readonly Dictionary<Type, bool> _absentFromGame = new Dictionary<Type, bool>();

        /// <summary><see cref="Il2CppClassAbsent"/>, asked once per type: lookups ask it every pass.</summary>
        private static bool AbsentFromGame(Type type)
        {
            if (!_absentFromGame.TryGetValue(type, out bool absent))
                _absentFromGame[type] = absent = Il2CppClassAbsent(type);
            return absent;
        }

        /// <summary>
        /// The interop knows the type but the game's IL2CPP build has no class for it: the
        /// interop's class pointer for it is zero (Il2CppClassPointerStore&lt;T&gt;.NativeClassPtr).
        /// No instance of it can exist, and no hook on it can be placed. False whenever that cannot be read — the type is then scanned as before.
        /// </summary>
        public static bool Il2CppClassAbsent(Type type)
        {
            if (_classPointerStore == null)
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    _classPointerStore = asm.GetType("Il2CppInterop.Runtime.Il2CppClassPointerStore`1");
                    if (_classPointerStore != null) break;
                }
            var field = _classPointerStore?.MakeGenericType(type).GetField("NativeClassPtr", BindingFlags.Public | BindingFlags.Static);
            if (field == null) return false;
            // Reading the field runs the interop type's static constructor, which can throw (a type
            // the game half-has): said, and the type is treated as before this check existed — the
            // callers' own routes (Il2CppType.Of, the Mono lookup) answer for it, inside their catches.
            try { return (IntPtr)field.GetValue(null) == IntPtr.Zero; }
            catch (Exception ex) when (ex is TypeInitializationException || ex is TargetInvocationException)
            {
                Faults.Say("TypeHelper.Il2CppClassAbsent", ex, type.Name);
                return false;
            }
        }

        /// <summary>
        /// Get the text value from a component.
        /// </summary>
        public static string GetText(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return null;

            // What it holds, whatever a game reading it is given (GameReads).
            GameReads.BeginOwnRead();
            try
            {
                var type = component.GetType();

                if (TMP_TextType != null && TMP_TextType.IsAssignableFrom(type) && TMP_TextProp != null)
                    return TMP_TextProp.GetValue(component, null) as string;

                if (UI_TextType != null && UI_TextType.IsAssignableFrom(type) && UI_TextProp != null)
                    return UI_TextProp.GetValue(component, null) as string;

                if (TextMeshType != null && TextMeshType.IsAssignableFrom(type) && TextMesh_TextProp != null)
                    return TextMesh_TextProp.GetValue(component, null) as string;

                // Fallback: look up "text" property on actual instance type
                var textProp = type.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                if (textProp != null)
                    return textProp.GetValue(component, null) as string;
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetText", ex, component.GetType().Name); }
            finally { GameReads.EndOwnRead(); }

            return null;
        }

        /// <summary>
        /// Set the text value on a component. False when the write threw (said) — a setter IL2CPP
        /// stripped, which the interop could not restore, throws at every call.
        /// </summary>
        public static bool SetText(object component, string text)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return true;
            return GameReads.OwnWrite(component, () => WriteText(component, text));
        }

        private static bool WriteText(object component, string text)
        {
            try
            {
                var type = component.GetType();

                if (TMP_TextType != null && TMP_TextType.IsAssignableFrom(type) && TMP_TextProp != null && TMP_TextProp.CanWrite)
                {
                    var setter = TMP_TextProp.SetMethod ?? TMP_TextProp.GetSetMethod();
                    if (setter != null)
                        setter.Invoke(component, new object[] { text });
                    else
                        TMP_TextProp.SetValue(component, text, null);
                    return true;
                }

                if (UI_TextType != null && UI_TextType.IsAssignableFrom(type) && UI_TextProp != null && UI_TextProp.CanWrite)
                {
                    // Use SetMethod.Invoke instead of SetValue to trigger Harmony patches on IL2CPP.
                    // PropertyInfo.SetValue can bypass IL2CPP managed wrappers → Harmony prefix not called.
                    var setter = UI_TextProp.SetMethod ?? UI_TextProp.GetSetMethod();
                    if (setter != null)
                        setter.Invoke(component, new object[] { text });
                    else
                        UI_TextProp.SetValue(component, text, null);
                    return true;
                }

                if (TextMeshType != null && TextMeshType.IsAssignableFrom(type) && TextMesh_TextProp != null && TextMesh_TextProp.CanWrite)
                {
                    var setter = TextMesh_TextProp.SetMethod ?? TextMesh_TextProp.GetSetMethod();
                    if (setter != null)
                        setter.Invoke(component, new object[] { text });
                    else
                        TextMesh_TextProp.SetValue(component, text, null);
                    return true;
                }

                // Fallback
                var textProp = type.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                if (textProp != null && textProp.CanWrite)
                {
                    textProp.SetValue(component, text, null);
                    return true;
                }
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.SetText", ex, component.GetType().Name); return false; }
            return true;
        }

        /// <summary>
        /// Check if a text component is the textComponent of an InputField (should not
        /// be translated). Works for both TMP_InputField and UI.InputField. The parent
        /// lookup walks the transform chain manually (GetComponentInParent skips
        /// inactive hierarchies — the first set_text often fires while a menu is still
        /// being built inactive, and a cached miss there was permanent).
        /// </summary>
        public static bool IsInputFieldTextComponent(object textComponent)
        {
            var comp = textComponent as Component;
            if (comp == null) return false;

            var input = FindParentInputField(comp);
            if (input == null) return false;

            return IsTextComponentOfInputField(input, textComponent);
        }

        /// <summary>
        /// Identity check "is this the input's wired textComponent", by InstanceID:
        /// on IL2CPP two interop wrappers for the same native object fail ReferenceEquals.
        /// </summary>
        public static bool IsTextComponentOfInputField(object inputField, object textComponent)
        {
            // GetInputFieldTextComponent says its own failures; GetInstanceID does not throw.
            var wired = GetInputFieldTextComponent(inputField);
            if (wired == null) return false;
            int a = GetInstanceID(wired);
            int b = GetInstanceID(textComponent);
            return a != -1 && a == b;
        }

        /// <summary>
        /// Find an InputField, TMP_InputField or NGUI UIInput on this component's GameObject or any
        /// parent. Manual transform walk, works on inactive hierarchies.
        /// </summary>
        public static object FindParentInputField(Component component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (component == null) return null;

            try
            {
                var t = component.transform;
                while (t != null)
                {
                    if (TMP_InputFieldType != null)
                    {
                        var field = GetComponentOfType(t, TMP_InputFieldType);
                        if (field != null && IsUnityObjectAlive(field)) return field;
                    }
                    if (UI_InputFieldType != null)
                    {
                        var field = GetComponentOfType(t, UI_InputFieldType);
                        if (field != null && IsUnityObjectAlive(field)) return field;
                    }
                    if (NGUI_InputType != null)
                    {
                        var field = GetComponentOfType(t, NGUI_InputType);
                        if (field != null && IsUnityObjectAlive(field)) return field;
                    }
                    t = t.parent;
                }
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.FindParentInputField", ex, component.GetType().Name); }

            return null;
        }

        /// <summary>Current typed value of an InputField / TMP_InputField (null if unavailable).</summary>
        public static string GetInputFieldText(object inputField)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(inputField)) return null;

            try
            {
                var type = inputField.GetType();
                PropertyInfo prop = null;
                if (TMP_InputFieldType != null && TMP_InputFieldType.IsAssignableFrom(type))
                    prop = TMP_InputField_TextProp;
                else if (UI_InputFieldType != null && UI_InputFieldType.IsAssignableFrom(type))
                    prop = UI_InputField_TextProp;
                else if (NGUI_InputType != null && NGUI_InputType.IsAssignableFrom(type))
                    prop = NGUI_Input_ValueProp;
                if (prop == null)
                    prop = type.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);

                return prop != null ? prop.GetValue(inputField, null) as string : null;
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetInputFieldText", ex, inputField.GetType().Name); }

            return null;
        }

        /// <summary>The textComponent wired on an InputField / TMP_InputField.</summary>
        public static object GetInputFieldTextComponent(object inputField)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(inputField)) return null;

            try
            {
                var type = inputField.GetType();
                // NGUI's label is the typed text only while something is typed; empty, it shows the
                // hint, which is translated. The mirror check (GetInputFieldText) is what keeps the
                // typed text untranslated there — see NGUI_InputType.
                if (NGUI_InputType != null && NGUI_InputType.IsAssignableFrom(type)) return null;
                PropertyInfo prop = null;
                if (TMP_InputFieldType != null && TMP_InputFieldType.IsAssignableFrom(type))
                    prop = TMP_InputField_TextComponentProp;
                else if (UI_InputFieldType != null && UI_InputFieldType.IsAssignableFrom(type))
                    prop = UI_InputField_TextComponentProp;
                if (prop == null)
                    prop = type.GetProperty("textComponent", BindingFlags.Public | BindingFlags.Instance);

                return prop != null ? prop.GetValue(inputField, null) : null;
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetInputFieldTextComponent", ex, inputField.GetType().Name); }

            return null;
        }

        // Cached GetComponent lookups: Mono exposes GetComponent(Type); IL2CPP proxies
        // only expose the generic version, closed via reflection and cached per type.
        private static MethodInfo _getComponentTypeMethod;
        private static bool _getComponentTypeMethodResolved;
        private static MethodInfo _getComponentGenericDef;
        private static readonly Dictionary<Type, MethodInfo> _getComponentClosedCache = new Dictionary<Type, MethodInfo>();

        /// <summary>GetComponent(searchType) working on both Mono and IL2CPP.</summary>
        public static object GetComponentOfType(Component target, Type searchType)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (target == null || searchType == null) return null;

            try
            {
                if (!_getComponentTypeMethodResolved)
                {
                    _getComponentTypeMethodResolved = true;
                    _getComponentTypeMethod = typeof(Component).GetMethod("GetComponent",
                        BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(Type) }, null);
                }
                if (_getComponentTypeMethod != null)
                    return _getComponentTypeMethod.Invoke(target, new object[] { searchType });

                if (!_getComponentClosedCache.TryGetValue(searchType, out var closed))
                {
                    if (_getComponentGenericDef == null)
                    {
                        foreach (var m in typeof(Component).GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        {
                            if (m.Name == "GetComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                            {
                                _getComponentGenericDef = m;
                                break;
                            }
                        }
                    }
                    closed = _getComponentGenericDef != null ? _getComponentGenericDef.MakeGenericMethod(searchType) : null;
                    _getComponentClosedCache[searchType] = closed;
                }
                if (closed != null)
                    return closed.Invoke(target, null);
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetComponentOfType", ex, searchType.Name); }

            return null;
        }

        /// <summary>
        /// Call ForceMeshUpdate() on a TMP component via reflection.
        /// </summary>
        /// <summary>
        /// A no-argument method of a type, found once and kept — including when the answer is
        /// "this type has none", which is an answer worth keeping too.
        ///
        /// 🔴 **Measured, not supposed** (2026-09-18): the refresh pass spent 1 948 ms of a
        /// 1 969 ms frame in <see cref="ForceMeshUpdate"/> and <see cref="SetAllDirty"/> over
        /// 1 095 components, while the property write beside them cost 6 ms. It was never the
        /// mesh rebuild: it was two uncached reflection searches per component, redone every
        /// second, and the one that returns null for a type without the method was redone most
        /// of all.
        ///
        /// ⚠ Keyed by type, so a type met later is looked up on its own merits.
        /// </summary>
        private static MethodInfo NoArgMethodOf(ConcurrentDictionary<Type, MethodInfo> memo, Type type, string name)
        {
            if (type == null) return null;

            MethodInfo method;
            if (memo.TryGetValue(type, out method)) return method;

            method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            memo[type] = method;
            return method;
        }

        private static readonly ConcurrentDictionary<Type, MethodInfo> _forceMeshUpdateByType = new ConcurrentDictionary<Type, MethodInfo>();
        private static readonly ConcurrentDictionary<Type, MethodInfo> _setAllDirtyByType = new ConcurrentDictionary<Type, MethodInfo>();

        public static void ForceMeshUpdate(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return;

            try
            {
                // TMP's method only on a TMP text: the restore path is shared with UI.Text and
                // TextMesh, and invoked on those it threw "Object does not match target type".
                if (TMP_ForceMeshUpdateMethod != null && TMP_TextType != null && TMP_TextType.IsInstanceOfType(component))
                {
                    TMP_ForceMeshUpdateMethod.Invoke(component, null);
                    return;
                }

                // Fallback: try by type
                NoArgMethodOf(_forceMeshUpdateByType, component.GetType(), "ForceMeshUpdate")
                    ?.Invoke(component, null);
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.ForceMeshUpdate", ex, component.GetType().Name); }
        }

        /// <summary>
        /// Force a FULL TMP re-generation with text reparsing via ForceMeshUpdate(ignoreActiveState,
        /// forceTextReparsing). Unlike the parameterless overload (which reuses the cached parse and
        /// auto-size result), forceTextReparsing=true makes TMP re-run auto-sizing — needed after we
        /// change fontSizeMax/Min so the component re-fits within the new bounds (issue #21: runtime
        /// font toggle left auto-sized text at its old settled size). Falls back to the plain call.
        /// </summary>
        public static void ForceMeshUpdateReparse(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return;
            try
            {
                var type = component.GetType();
                var m2 = type.GetMethod("ForceMeshUpdate",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { typeof(bool), typeof(bool) }, null);
                if (m2 != null)
                {
                    // ignoreActiveState = false, forceTextReparsing = true
                    m2.Invoke(component, new object[] { false, true });
                    return;
                }
            }
            // The component's own code, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.ForceMeshUpdateReparse", ex, component.GetType().Name); }
            ForceMeshUpdate(component);
        }

        /// <summary>
        /// Get the InstanceID from a component (any Unity Object).
        /// Returns -1 if not a Unity Object.
        /// </summary>
        /// <summary>The number the mod files an engine object under (ObjectNumbers: the one place that asks); -1 for anything else.</summary>
        public static int GetInstanceID(object component)
        {
            if (component is UnityEngine.Object unityObj)
                return ObjectNumbers.Of(unityObj);
            return -1;
        }

        /// <summary>
        /// IL2CPP-safe liveness check for Unity objects. A managed wrapper can outlive
        /// its native object (destroyed or unloaded by the game): any member access on
        /// the dead wrapper (e.g. <c>.name</c>) then throws. Unity's overloaded
        /// <c>==</c> operator detects the destroyed native side on both Mono and
        /// IL2CPP interop, without touching the object's members.
        /// Non-Unity objects are considered alive if non-null.
        /// </summary>
        /// <summary>
        /// A font's name, or null when it is no live Unity object — a replacement the game destroyed
        /// under the component that wears it, whose name IL2CPP refuses to read (2026-10-02).
        /// </summary>
        public static string FontNameOf(object font) =>
            IsUnityObjectAlive(font) && font is UnityEngine.Object o ? o.name : null;

        public static bool IsUnityObjectAlive(object obj)
        {
            if (obj == null) return false;
            if (obj is UnityEngine.Object unityObj)
            {
                // Unity's own equality asks the native side; on an IL2CPP proxy whose native object
                // is gone it can throw. Read as dead, and said.
                try { return unityObj != null; }
                catch (Exception ex) { Faults.Say("TypeHelper.IsUnityObjectAlive", ex, obj.GetType().Name); return false; }
            }
            return true;
        }

        /// <summary>
        /// Check if an object is of a given type (null-safe).
        /// </summary>
        public static bool IsOfType(object obj, Type type)
        {
            if (obj == null || type == null) return false;
            return type.IsInstanceOfType(obj);
        }

        /// <summary>
        /// Toggle enabled state on a Component (for forcing visual refresh).
        /// </summary>
        public static void ToggleEnabled(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return;

            try
            {
                var type = component.GetType();
                var enabledProp = type.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                if (enabledProp != null && enabledProp.CanWrite && enabledProp.CanRead)
                {
                    bool current = (bool)enabledProp.GetValue(component, null);
                    enabledProp.SetValue(component, !current, null);
                    enabledProp.SetValue(component, current, null);
                }
            }
            // The component's own mesh and properties, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.ToggleEnabled", ex, component.GetType().Name); }
        }

        /// <summary>
        /// UNIVERSAL RENDER-HEALTH detector (issue #21). Reads per-glyph vertex alpha from
        /// textInfo.meshInfo (one quad = 4 verts per RENDERED glyph) and counts:
        ///   visible = rendered glyphs, hidden = glyphs whose alpha is ~0 (invisible).
        /// A game typewriter reveal that stalls on our async text change leaves glyphs
        /// stuck at alpha 0 → hidden &gt; 0 once the animation settles. Game- and
        /// language-agnostic: it only looks at what the mesh actually draws. (Quad HEIGHT
        /// varies naturally between glyphs — 'e' vs 'H' — so it is NOT used as a signal.)
        /// Returns false when meshInfo is unavailable.
        /// </summary>
        public static bool GetRenderHealth(object component, out int visible, out int hidden)
        {
            visible = 0; hidden = 0;
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return false;
            try
            {
                var ti = component.GetType().GetProperty("textInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(component, null);
                var mi = ti?.GetType().GetProperty("meshInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null);
                if (mi == null) return false;
                var miLenP = mi.GetType().GetProperty("Length") ?? mi.GetType().GetProperty("Count");
                int miLen = miLenP != null ? Convert.ToInt32(miLenP.GetValue(mi, null)) : 0;
                var miItem = mi.GetType().GetProperty("Item");
                if (miItem == null || miLen <= 0) return false;

                for (int m = 0; m < miLen; m++)
                {
                    var info = miItem.GetValue(mi, new object[] { m });
                    if (info == null) continue;
                    var colors = info.GetType().GetProperty("colors32", BindingFlags.Public | BindingFlags.Instance)?.GetValue(info, null);
                    if (colors == null) continue;
                    // vertexCount = USED verts (TMP over-allocates the buffer; the padding
                    // would otherwise be counted as hidden glyphs).
                    var vcP = info.GetType().GetProperty("vertexCount", BindingFlags.Public | BindingFlags.Instance);
                    int n = vcP != null ? Convert.ToInt32(vcP.GetValue(info, null)) : 0;
                    var cItem = colors.GetType().GetProperty("Item");
                    if (cItem == null || n <= 0) continue;

                    for (int q = 0; q + 3 < n; q += 4)
                    {
                        int aSum = 0;
                        for (int k = 0; k < 4; k++)
                        {
                            var col = cItem.GetValue(colors, new object[] { q + k });
                            aSum += Convert.ToInt32(col.GetType().GetField("a").GetValue(col));
                        }
                        if (aSum / 4 < 51) hidden++;
                        visible++;
                    }
                }
                return visible > 0;
            }
            // The component's own mesh and properties, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetRenderHealth", ex, component.GetType().Name); return false; }
        }

        private static MethodInfo _updateVertexDataMethod;
        private static bool _updateVertexDataResolved;

        /// <summary>
        /// DIAGNOSTIC (issue #21): compare the max glyph quad HEIGHT as laid out in
        /// characterInfo (TMP's reference) vs as drawn in meshInfo. If characterInfo is a
        /// clean full-scale reference, layoutMaxH &gt; meshMaxH on a scale-broken text; if
        /// the game corrupts characterInfo too, they match (both small) → no usable
        /// reference to restore scale from.
        /// </summary>
        public static void GetLayoutMeshHeights(object component, out float layoutMaxH, out float meshMaxH)
        {
            layoutMaxH = -1f; meshMaxH = -1f;
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return;
            try
            {
                var ti = component.GetType().GetProperty("textInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(component, null);
                if (ti == null) return;
                var mi = ti.GetType().GetProperty("meshInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null);
                var ci = ti.GetType().GetProperty("characterInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null);
                int charCount = Convert.ToInt32(ti.GetType().GetProperty("characterCount", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null) ?? 0);
                if (mi == null || ci == null || charCount <= 0) return;
                var ciItem = ci.GetType().GetProperty("Item");
                var miItem = mi.GetType().GetProperty("Item");
                if (ciItem == null || miItem == null) return;

                float lMax = 0f, mMax = 0f;
                for (int i = 0; i < charCount; i++)
                {
                    var cinfo = ciItem.GetValue(ci, new object[] { i });
                    if (cinfo == null) continue;
                    var cit = cinfo.GetType();
                    var visF = cit.GetField("isVisible");
                    if (visF != null && !Convert.ToBoolean(visF.GetValue(cinfo))) continue;

                    var bl = cit.GetField("vertex_BL")?.GetValue(cinfo);
                    var tl = cit.GetField("vertex_TL")?.GetValue(cinfo);
                    var blP = bl?.GetType().GetField("position")?.GetValue(bl);
                    var tlP = tl?.GetType().GetField("position")?.GetValue(tl);
                    if (blP != null && tlP != null)
                    {
                        float h = Convert.ToSingle(tlP.GetType().GetField("y").GetValue(tlP)) - Convert.ToSingle(blP.GetType().GetField("y").GetValue(blP));
                        if (h > lMax) lMax = h;
                    }

                    int matRef = Convert.ToInt32((cit.GetField("materialReferenceIndex")?.GetValue(cinfo)) ?? 0);
                    int vIndex = Convert.ToInt32((cit.GetField("vertexIndex")?.GetValue(cinfo)) ?? -1);
                    if (vIndex < 0) continue;
                    var info = miItem.GetValue(mi, new object[] { matRef });
                    var verts = info?.GetType().GetProperty("vertices", BindingFlags.Public | BindingFlags.Instance)?.GetValue(info, null);
                    var vItem = verts?.GetType().GetProperty("Item");
                    if (vItem == null) continue;
                    var v0 = vItem.GetValue(verts, new object[] { vIndex });      // BL
                    var v1 = vItem.GetValue(verts, new object[] { vIndex + 1 });  // TL
                    float mh = Convert.ToSingle(v1.GetType().GetField("y").GetValue(v1)) - Convert.ToSingle(v0.GetType().GetField("y").GetValue(v0));
                    if (mh > mMax) mMax = mh;
                }
                layoutMaxH = lMax; meshMaxH = mMax;
            }
            // The component's own mesh and properties, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetLayoutMeshHeights", ex, component.GetType().Name); }
        }

        /// <summary>
        /// UNIVERSAL RENDER REPAIR (issue #21). Force every rendered glyph opaque by
        /// writing alpha=255 into textInfo.meshInfo colours and pushing them with
        /// UpdateVertexData() — which uploads the mesh WITHOUT regenerating it, so it does
        /// NOT fire TMP's text-changed event and therefore does NOT re-trigger a game
        /// typewriter that re-applies its stalled reveal (unlike ForceMeshUpdate, which
        /// does regenerate and loses the race). Use only when GetRenderHealth reports a
        /// settled hidden&gt;0. Returns true when it wrote and pushed.
        /// </summary>
        public static bool ForceVertexAlphaOpaque(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return false;
            try
            {
                var ti = component.GetType().GetProperty("textInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(component, null);
                var mi = ti?.GetType().GetProperty("meshInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null);
                if (mi == null) return false;
                var miLenP = mi.GetType().GetProperty("Length") ?? mi.GetType().GetProperty("Count");
                int miLen = miLenP != null ? Convert.ToInt32(miLenP.GetValue(mi, null)) : 0;
                var miItem = mi.GetType().GetProperty("Item");
                if (miItem == null || miLen <= 0) return false;

                bool wrote = false;
                for (int m = 0; m < miLen; m++)
                {
                    var info = miItem.GetValue(mi, new object[] { m });
                    if (info == null) continue;
                    var colors = info.GetType().GetProperty("colors32", BindingFlags.Public | BindingFlags.Instance)?.GetValue(info, null);
                    if (colors == null) continue;
                    var vcP = info.GetType().GetProperty("vertexCount", BindingFlags.Public | BindingFlags.Instance);
                    int n = vcP != null ? Convert.ToInt32(vcP.GetValue(info, null)) : 0;
                    var cItem = colors.GetType().GetProperty("Item");
                    if (cItem == null || n <= 0) continue;
                    var aField = (FieldInfo)null;
                    for (int v = 0; v < n; v++)
                    {
                        var col = cItem.GetValue(colors, new object[] { v });
                        if (aField == null) aField = col.GetType().GetField("a");
                        if (aField == null) break;
                        if (Convert.ToInt32(aField.GetValue(col)) >= 255) continue;
                        aField.SetValue(col, (byte)255);         // mutate boxed Color32 copy
                        cItem.SetValue(colors, col, new object[] { v }); // write it back
                        wrote = true;
                    }
                }
                if (!wrote) return false;

                if (!_updateVertexDataResolved)
                {
                    _updateVertexDataResolved = true;
                    _updateVertexDataMethod = component.GetType().GetMethod("UpdateVertexData",
                        BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }
                if (_updateVertexDataMethod != null)
                    _updateVertexDataMethod.Invoke(component, null);
                return true;
            }
            // The component's own mesh and properties, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.ForceVertexAlphaOpaque", ex, component.GetType().Name); return false; }
        }

        /// <summary>
        /// UNIVERSAL RENDER REPAIR — full version (issue #21). Restores BOTH alpha AND
        /// POSITION (scale) of every visible glyph from textInfo.characterInfo, which holds
        /// TMP's own full-scale layout (a game vertex effect modifies meshInfo, not this
        /// layout reference). Copies each character's 4 layout vertices into meshInfo and
        /// forces alpha opaque, then UpdateVertexData (no regeneration → no game re-trigger).
        /// Fixes the "garbled" case (some glyphs frozen at reduced scale) that the
        /// alpha-only repair leaves behind. Falls back to alpha-only when characterInfo
        /// can't be read on this runtime. Returns true when it wrote and pushed.
        /// </summary>
        public static bool ForceVertexFullRender(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return false;
            try
            {
                var ti = component.GetType().GetProperty("textInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(component, null);
                if (ti == null) return ForceVertexAlphaOpaque(component);
                var mi = ti.GetType().GetProperty("meshInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null);
                var ci = ti.GetType().GetProperty("characterInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null);
                int charCount = Convert.ToInt32(ti.GetType().GetProperty("characterCount", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null) ?? 0);
                if (mi == null || ci == null || charCount <= 0) return ForceVertexAlphaOpaque(component);

                var miItem = mi.GetType().GetProperty("Item");
                var ciItem = ci.GetType().GetProperty("Item");
                if (miItem == null || ciItem == null) return ForceVertexAlphaOpaque(component);

                bool wrote = false;
                for (int i = 0; i < charCount; i++)
                {
                    var cinfo = ciItem.GetValue(ci, new object[] { i });
                    if (cinfo == null) continue;
                    var cit = cinfo.GetType();

                    // isVisible: skip non-rendered (space/newline). If the field can't be
                    // read, assume visible (the vertex indices below still guard us).
                    var visF = cit.GetField("isVisible");
                    if (visF != null && !Convert.ToBoolean(visF.GetValue(cinfo))) continue;

                    int matRef = Convert.ToInt32((cit.GetField("materialReferenceIndex")?.GetValue(cinfo)) ?? 0);
                    int vIndex = Convert.ToInt32((cit.GetField("vertexIndex")?.GetValue(cinfo)) ?? -1);
                    if (vIndex < 0) return ForceVertexAlphaOpaque(component); // layout not readable → fallback

                    var info = miItem.GetValue(mi, new object[] { matRef });
                    var verts = info?.GetType().GetProperty("vertices", BindingFlags.Public | BindingFlags.Instance)?.GetValue(info, null);
                    var colors = info?.GetType().GetProperty("colors32", BindingFlags.Public | BindingFlags.Instance)?.GetValue(info, null);
                    if (verts == null || colors == null) continue;
                    var vItem = verts.GetType().GetProperty("Item");
                    var cItem = colors.GetType().GetProperty("Item");
                    var vLenP = verts.GetType().GetProperty("Length") ?? verts.GetType().GetProperty("Count");
                    int vLen = vLenP != null ? Convert.ToInt32(vLenP.GetValue(verts, null)) : 0;
                    if (vItem == null || cItem == null || vIndex + 3 >= vLen) continue;

                    // layout positions: vertex_BL/TL/TR/BR (TMP_Vertex.position), in the same
                    // BL,TL,TR,BR order TMP writes into the mesh quad.
                    string[] corners = { "vertex_BL", "vertex_TL", "vertex_TR", "vertex_BR" };
                    var posObjs = new object[4];
                    float qLo = float.MaxValue, qHi = float.MinValue;
                    bool posReadable = true;
                    for (int k = 0; k < 4; k++)
                    {
                        var vtx = cit.GetField(corners[k])?.GetValue(cinfo);
                        var pos = vtx?.GetType().GetField("position")?.GetValue(vtx);
                        posObjs[k] = pos;
                        if (pos == null) { posReadable = false; break; }
                        float y = Convert.ToSingle(pos.GetType().GetField("y").GetValue(pos));
                        if (y < qLo) qLo = y; if (y > qHi) qHi = y;
                    }

                    // SAFETY: only trust the layout positions when the reference quad has a
                    // sane height. A degenerate quad (~0) means the read failed or the
                    // layout itself is collapsed — writing it would make the glyph vanish
                    // (the earlier regression). In that case leave positions untouched and
                    // only fix alpha for this glyph.
                    bool writePos = posReadable && (qHi - qLo) > 1f;

                    for (int k = 0; k < 4; k++)
                    {
                        if (writePos) vItem.SetValue(verts, posObjs[k], new object[] { vIndex + k });
                        var col = cItem.GetValue(colors, new object[] { vIndex + k });
                        var aF = col.GetType().GetField("a");
                        if (aF != null) { aF.SetValue(col, (byte)255); cItem.SetValue(colors, col, new object[] { vIndex + k }); }
                    }
                    wrote = true;
                }
                if (!wrote) return false;

                if (!_updateVertexDataResolved)
                {
                    _updateVertexDataResolved = true;
                    _updateVertexDataMethod = component.GetType().GetMethod("UpdateVertexData",
                        BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }
                if (_updateVertexDataMethod != null)
                    _updateVertexDataMethod.Invoke(component, null);
                return true;
            }
            // The layout could not be read on this runtime: the alpha-only repair is used instead,
            // and that is said — otherwise the full repair failing everywhere would never show.
            catch (Exception ex)
            {
                Faults.Say("TypeHelper.ForceVertexFullRender", ex, $"{component.GetType().Name}: alpha-only repair used");
                return ForceVertexAlphaOpaque(component);
            }
        }

        /// <summary>
        /// DIAGNOSTIC: vertical span (maxY - minY) of a TMP component's vertices. A
        /// per-character SCALE reveal shrinks glyph quads → span smaller than the
        /// fully-revealed baseline. Returns -1 when unavailable.
        /// </summary>
        public static float GetVertexYSpan(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return -1f;
            try
            {
                var ti = component.GetType().GetProperty("textInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(component, null);
                var mi = ti?.GetType().GetProperty("meshInfo", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ti, null);
                if (mi == null) return -1f;
                var lenP = mi.GetType().GetProperty("Length") ?? mi.GetType().GetProperty("Count");
                int len = lenP != null ? Convert.ToInt32(lenP.GetValue(mi, null)) : 0;
                var indexer = mi.GetType().GetProperty("Item");
                float lo = float.MaxValue, hi = float.MinValue;
                for (int m = 0; m < len; m++)
                {
                    var info = indexer.GetValue(mi, new object[] { m });
                    var verts = info?.GetType().GetProperty("vertices", BindingFlags.Public | BindingFlags.Instance)?.GetValue(info, null);
                    if (verts == null) continue;
                    var vlp = verts.GetType().GetProperty("Length") ?? verts.GetType().GetProperty("Count");
                    int vlen = vlp != null ? Convert.ToInt32(vlp.GetValue(verts, null)) : 0;
                    var vItem = verts.GetType().GetProperty("Item");
                    for (int v = 0; v < vlen; v++)
                    {
                        var vec = vItem.GetValue(verts, new object[] { v });
                        float y = Convert.ToSingle(vec.GetType().GetField("y").GetValue(vec));
                        if (y < lo) lo = y;
                        if (y > hi) hi = y;
                    }
                }
                if (hi > float.MinValue) return hi - lo;
            }
            // The component's own mesh and properties, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetVertexYSpan", ex, component.GetType().Name); }
            return -1f;
        }

        private static Type _canvasGroupType;
        private static MethodInfo _getComponentMethod;
        private static bool _getComponentResolved;

        /// <summary>
        /// DIAGNOSTIC: nearest CanvasGroup alpha up the parent hierarchy (the "transparent"
        /// hypothesis — a container fade the game freezes at 0 would render invisible while
        /// the TMP component's own alpha stays 1). Returns -1 when none found or unavailable.
        /// Uses reflection (never a direct GetComponent(Type) call, which is stripped on
        /// IL2CPP and would throw MissingMethodException at JIT time).
        /// </summary>
        public static float GetHierarchyCanvasGroupAlpha(object component)
        {
            try
            {
                if (_canvasGroupType == null)
                    _canvasGroupType = AssemblyTypes.Find("UnityEngine.CanvasGroup");
                if (_canvasGroupType == null) return -1f;

                if (!_getComponentResolved)
                {
                    _getComponentResolved = true;
                    _getComponentMethod = typeof(GameObject).GetMethod("GetComponent",
                        BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Type) }, null);
                }
                if (_getComponentMethod == null) return -1f;

                var comp = component as Component;
                var t = comp?.transform;
                int guard = 0;
                while (t != null && guard++ < 64)
                {
                    object cg = null;
                    try { cg = _getComponentMethod.Invoke(t.gameObject, new object[] { _canvasGroupType }); }
                    catch (Exception ex) { Faults.Say("TypeHelper.GetHierarchyCanvasGroupAlpha GetComponent", ex); return -1f; }
                    var cgCast = Il2CppCast(cg, _canvasGroupType) ?? cg;
                    if (cgCast != null)
                    {
                        var aProp = _canvasGroupType.GetProperty("alpha", BindingFlags.Public | BindingFlags.Instance);
                        if (aProp != null) return Convert.ToSingle(aProp.GetValue(cgCast, null));
                    }
                    t = t.parent;
                }
            }
            // A diagnostic walking the game's hierarchy through reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.GetHierarchyCanvasGroupAlpha", ex); }
            return -1f;
        }

        /// <summary>
        /// Call SetAllDirty() on a UI component for forcing visual refresh.
        /// </summary>
        public static void SetAllDirty(object component)
        {
            // Destroyed: its properties would throw. Recognised, not caught.
            if (!IsUnityObjectAlive(component)) return;

            try
            {
                // Looked up once per type — see NoArgMethodOf.
                NoArgMethodOf(_setAllDirtyByType, component.GetType(), "SetAllDirty")
                    ?.Invoke(component, null);
            }
            // The component's own mesh and properties, reached by reflection: said.
            catch (Exception ex) { Faults.Say("TypeHelper.SetAllDirty", ex, component.GetType().Name); }
        }

        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<Type, MethodInfo>> _noArgByName =
            new ConcurrentDictionary<string, ConcurrentDictionary<Type, MethodInfo>>(StringComparer.Ordinal);

        /// <summary>
        /// Call a component's public no-argument method by name when its type has one (NGUI's
        /// MarkAsChanged after its font changed) — looked up once per type, like SetAllDirty.
        /// </summary>
        public static void InvokeNoArg(object component, string methodName)
        {
            if (!IsUnityObjectAlive(component)) return;
            try
            {
                var memo = _noArgByName.GetOrAdd(methodName, _ => new ConcurrentDictionary<Type, MethodInfo>());
                NoArgMethodOf(memo, component.GetType(), methodName)?.Invoke(component, null);
            }
            catch (Exception ex) { Faults.Say("TypeHelper.InvokeNoArg", ex, component.GetType().Name + "." + methodName); }
        }

        // Canvas.ForceUpdateCanvases() — static, resolved once.
        private static MethodInfo _forceUpdateCanvasesMethod;
        private static bool _forceUpdateCanvasesResolved;

        /// <summary>
        /// Synchronously flush all pending Canvas layout/rebuilds (UnityEngine.Canvas.ForceUpdateCanvases).
        /// Settles RectTransform sizes NOW so a subsequent TMP auto-size fit measures the final container
        /// instead of a transient one (issue #21: auto-sized text that fits BELOW its max briefly rendered
        /// at the max ceiling before re-fitting a frame later — the "grow then settle" flash). Global and
        /// not cheap; call only on discrete toggles, right before forcing the fit.
        /// </summary>
        public static void ForceUpdateCanvases()
        {
            if (!_forceUpdateCanvasesResolved)
            {
                _forceUpdateCanvasesResolved = true;
                // GetMethod answers null when it is not there; it does not throw.
                _forceUpdateCanvasesMethod = AssemblyTypes.Find("UnityEngine.Canvas")?.GetMethod("ForceUpdateCanvases",
                    BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            }
            // Unity's own layout rebuild of every canvas: said if it throws.
            try { _forceUpdateCanvasesMethod?.Invoke(null, null); }
            catch (Exception ex) { Faults.Say("TypeHelper.ForceUpdateCanvases", ex); }
        }

        #endregion

        #region IL2CPP Helpers

        // Cached IL2CPP methods (populated by TranslatorScanner.InitializeIL2CPP or on first use)
        private static MethodInfo _il2cppTypeOfMethod;
        private static MethodInfo _il2cppResourcesFindAllMethod;
        private static MethodInfo _il2cppTryCastMethod; // Il2CppObjectBase.TryCast<T>() or IL2CPP.TryCast<T>()
        private static bool _il2cppTryCastIsStatic;
        private static bool _il2cppHelpersInitialized;

        /// <summary>
        /// Types this runtime cannot reach through Il2CppType, learnt the first time it refuses.
        ///
        /// ⚠ A permanent fact, not a transient failure: the proxy for a type is either in the
        /// game's dumped assemblies or it is not, and nothing that happens while the game runs
        /// changes that. Asking again costs a reflection call and a warning, every lookup.
        /// </summary>
        private static readonly HashSet<Type> _il2cppLookupRefused = new HashSet<Type>();

        /// <summary>
        /// Initialize IL2CPP helper methods. Call from InitializeIL2CPP after methods are found.
        /// </summary>
        public static void SetIL2CPPMethods(MethodInfo il2cppTypeOfMethod, MethodInfo resourcesFindAllMethod,
            MethodInfo tryCastMethod = null, bool tryCastIsStatic = false)
        {
            _il2cppTypeOfMethod = il2cppTypeOfMethod;
            _il2cppResourcesFindAllMethod = resourcesFindAllMethod;
            _il2cppTryCastMethod = tryCastMethod;
            _il2cppTryCastIsStatic = tryCastIsStatic;
            _il2cppHelpersInitialized = true;
        }

        /// <summary>
        /// Cast an IL2CPP object to a specific type using TryCast&lt;T&gt;().
        /// Per MelonLoader docs, IL2CPP objects must be cast with TryCast/Cast, not C# casts.
        /// Returns the casted object, or the original if casting isn't needed/available.
        /// </summary>
        private static readonly Dictionary<Type, MethodInfo> _tryCastByType = new Dictionary<Type, MethodInfo>();

        public static object Il2CppCast(object obj, Type targetType)
        {
            if (obj == null || targetType == null) return obj;

            // Already the right type?
            if (targetType.IsInstanceOfType(obj)) return obj;

            // Try IL2CPP TryCast<T>()
            if (_il2cppTryCastMethod != null)
            {
                try
                {
                    // One generic method per target type, made once: asked for every graphic the
                    // game enables (Graphic.OnEnable postfix), not only now and then.
                    MethodInfo typedMethod;
                    lock (_tryCastByType)
                        if (!_tryCastByType.TryGetValue(targetType, out typedMethod))
                            _tryCastByType[targetType] = typedMethod = _il2cppTryCastMethod.MakeGenericMethod(targetType);
                    object result;
                    if (_il2cppTryCastIsStatic)
                        result = typedMethod.Invoke(null, new[] { obj });
                    else
                        result = typedMethod.Invoke(obj, null);

                    // 🔴 **Null from TryCast IS the answer: the object is not of that type.** Going
                    // on to Cast<T> below asked the same question of a method that answers it by
                    // throwing — measured on an IL2CPP game, 11 748 exceptions in a few minutes,
                    // one per TMP text asked whether its TMP font was a UI.Text font. Returned as
                    // it came, which every caller reads as "not that type".
                    return result ?? obj;
                }
                // TryCast throws only when the runtime refuses the call. Said, and the instance
                // Cast below is tried.
                catch (Exception ex) { Faults.Say("TypeHelper.Il2CppCast TryCast", ex, targetType.Name); }
            }

            // Try instance Cast<T>() method on the object itself (GetMethods does not throw)
            var objType = obj.GetType();
            foreach (var method in objType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if ((method.Name == "Cast" || method.Name == "TryCast") &&
                    method.IsGenericMethodDefinition && method.GetParameters().Length == 0)
                {
                    try
                    {
                        var typedMethod = method.MakeGenericMethod(targetType);
                        var result = typedMethod.Invoke(obj, null);
                        if (result != null) return result;
                    }
                    // Cast<T> throws on an object of another type — an answer, not a fault: the next
                    // one is tried, and a debug line keeps it visible. It arrives wrapped by Invoke;
                    // anything else (MakeGenericMethod refusing the type) is not that answer, and
                    // reaches the caller.
                    catch (TargetInvocationException ex) { TranslatorCore.LogDebug($"[TypeHelper] {method.Name}<{targetType.Name}> refused on {objType.Name}: {ex.InnerException?.GetType().Name}"); }
                }
            }

            return obj; // Return original if cast not possible
        }

        /// <summary>
        /// Find all objects of a type, compatible with both Mono and IL2CPP.
        /// On IL2CPP, uses Il2CppType.Of&lt;T&gt;() + Resources.FindObjectsOfTypeAll(Il2CppType)
        /// which is the correct pattern per MelonLoader documentation.
        /// </summary>
        /// <summary>
        /// Whether <see cref="FindAllObjectsOfType"/> asks the ENGINE for every instance of this type
        /// — subclasses and inactive objects included — so that an empty answer means there is none.
        /// True on Mono (FindObjectsOfType/ByType) and on IL2CPP through Il2CppType; false on IL2CPP
        /// once that route has refused the type, where the lookup falls back on calls the runtime may
        /// not carry.
        /// </summary>
        public static bool AsksEngineForAll(Type type)
        {
            if (TranslatorCore.Adapter?.IsIL2CPP != true) return true;
            return _il2cppHelpersInitialized && _il2cppTypeOfMethod != null && _il2cppResourcesFindAllMethod != null
                   && !_il2cppLookupRefused.Contains(type);
        }

        /// <param name="by">Filled in by the compiler: which code asked, for the perf report.</param>
        public static UnityEngine.Object[] FindAllObjectsOfType(Type type, [CallerMemberName] string by = null)
        {
            if (type == null) return new UnityEngine.Object[0];
            long t = Perf.Start();
            UnityEngine.Object[] found = null;
            try { return found = FindAllObjectsOfTypeUntimed(type); }
            finally { Perf.StopFind(t, by, type, found?.Length ?? 0); }
        }

        private static UnityEngine.Object[] FindAllObjectsOfTypeUntimed(Type type)
        {
            // 🔴 A type the game's IL2CPP build has no class for has no instance — and the Mono
            // route below, asked about it, was the suspect when a game with no TextMesh died on its
            // first level once TextMesh was scanned (2026-10-01, no log: the process just ended).
            // Answered here, for every caller, before either route is tried.
            if (_il2cppHelpersInitialized && AbsentFromGame(type)) return new UnityEngine.Object[0];

            // IL2CPP path: use Il2CppType.Of<T>() pattern
            if (_il2cppHelpersInitialized && _il2cppTypeOfMethod != null && _il2cppResourcesFindAllMethod != null
                && !_il2cppLookupRefused.Contains(type))
            {
                try
                {
                    var il2cppType = _il2cppTypeOfMethod.MakeGenericMethod(type).Invoke(null, null);
                    if (il2cppType != null)
                    {
                        var result = _il2cppResourcesFindAllMethod.Invoke(null, new[] { il2cppType });
                        if (result is UnityEngine.Object[] array)
                            return array;

                        // IL2CPP may return Il2CppReferenceArray — convert
                        if (result is System.Collections.IEnumerable enumerable)
                        {
                            var list = new List<UnityEngine.Object>();
                            foreach (var item in enumerable)
                            {
                                if (item is UnityEngine.Object uobj)
                                    list.Add(uobj);
                            }
                            return list.ToArray();
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 🔴 **Said once per type, and then never tried again.** Whether this runtime
                    // can reach a given type through Il2CppType is settled the first time: the
                    // proxy is either in the game's dumped assemblies or it is not, and nothing
                    // that happens later changes it. Repeating the attempt cost a reflection call
                    // and a warning on every lookup — nine identical lines in one short session,
                    // for a condition that will hold for the life of the process — and a log with
                    // nine copies of one harmless line is a log where a real warning is missed.
                    //
                    // ⚠ Not an error either way: the Mono path below answers for these types, and
                    // it is what answered before this branch existed.
                    if (_il2cppLookupRefused.Add(type))
                        TranslatorCore.LogWarning($"[TypeHelper] This runtime cannot look {type.Name} up through Il2CppType ({ex.Message}) - using the other route from now on");
                }
            }

            // Mono path: use reflection ONLY to avoid MissingMethodException at JIT time on IL2CPP
            // Direct calls to UnityEngine.Object.FindObjectsOfType(Type) crash on IL2CPP
            // because the method doesn't exist and JIT resolves references before try/catch
            return FindAllObjectsOfTypeMono(type);
        }

        private static MethodInfo _resourcesLoadTyped;
        private static bool _resourcesLoadResolved;

        /// <summary>
        /// <c>Resources.Load(path, type)</c> — the overload <c>Resources.Load&lt;T&gt;</c> calls, so the
        /// one a game keeps when it loads anything by path (TMP's &lt;font&gt; tags do). Never the
        /// one-argument <c>Load(path)</c>: an IL2CPP build that never calls it has none, and the
        /// call threw out of the text setter's prefix. By reflection on both runtimes, with the
        /// type as the runtime takes it (Il2CppType.Of on IL2CPP). Null when not found, and a
        /// refusal of the runtime is said, once per path.
        /// </summary>
        public static UnityEngine.Object LoadResource(string path, Type type)
        {
            if (string.IsNullOrEmpty(path) || type == null) return null;
            if (!_resourcesLoadResolved)
            {
                _resourcesLoadResolved = true;
                foreach (var method in typeof(Resources).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (method.Name != "Load" || method.IsGenericMethodDefinition) continue;
                    var ps = method.GetParameters();
                    if (ps.Length != 2 || ps[0].ParameterType != typeof(string)) continue;
                    bool il2cppType = ps[1].ParameterType.FullName?.Contains("Il2Cpp") == true;
                    if (il2cppType == _il2cppHelpersInitialized) { _resourcesLoadTyped = method; break; }
                }
                if (_resourcesLoadTyped == null)
                    TranslatorCore.LogWarning("[TypeHelper] No Resources.Load(path, type) in this runtime — nothing is loaded by path");
            }
            if (_resourcesLoadTyped == null) return null;
            try
            {
                object typeArg = type;
                if (_il2cppHelpersInitialized)
                {
                    if (_il2cppTypeOfMethod == null || _il2cppLookupRefused.Contains(type)) return null;
                    typeArg = _il2cppTypeOfMethod.MakeGenericMethod(type).Invoke(null, null);
                }
                return _resourcesLoadTyped.Invoke(null, new[] { path, typeArg }) as UnityEngine.Object;
            }
            catch (Exception ex)
            {
                Faults.Say("TypeHelper.LoadResource", ex.InnerException ?? ex, path);
                return null;
            }
        }

        // Instance id → whether that object lives in a loaded scene. An object never changes side:
        // an asset stays an asset. A number may stand for another object later (Unity 6.4+ gives a
        // destroyed object's number to the next one): forgotten then (ObjectNumbers). Emptied when a
        // scene unloads (ForgetSceneMembership) so it does not grow with every scene.
        private static readonly Dictionary<int, bool> _inScene = ForgetByNumber.Tracked(new Dictionary<int, bool>());
        private static bool _sceneMembershipRefused;

        /// <summary>
        /// Whether a text component is one the game shows — in a loaded scene — rather than a prefab
        /// or other asset. What is not a Unity object (a component of another engine's UI) is shown.
        ///
        /// 🔴 **Why.** On IL2CPP (and the last Mono fallback) <see cref="FindAllObjectsOfType"/> is
        /// <c>Resources.FindObjectsOfTypeAll</c>, which also returns a game's PREFABS. The mod scaled
        /// a template's font size; every copy the game made of it afterwards started from the scaled
        /// size, which the mod read as the copy's own and scaled again — text shrank on the second
        /// load of a save and stayed small until the game restarted. So the scanner, the font
        /// replacement and the size code each leave a template alone.
        ///
        /// ⚠ **Asked per component, inside the walks, never on a lookup's whole result.** Filtering
        /// the result inside the lookup put a per-object question in the one part of a pass that
        /// cannot be split across frames: measured on an IL2CPP game, 30-45 ms per lookup in steady
        /// play and 225-348 ms on a scene change. Asked here, it is spent from each walk's frame
        /// budget like the rest of the work on that component.
        /// </summary>
        public static bool IsInScene(object instance)
        {
            if (!(instance is UnityEngine.Object obj)) return true;
            return obj == null || InScene(obj) || _sceneMembershipRefused;
        }

        // The verdict for one live object, read once per object. The engine may not expose a
        // GameObject's scene on this runtime: said once, and every object is then treated as shown,
        // as before this check existed.
        private static bool InScene(UnityEngine.Object obj)
        {
            if (_sceneMembershipRefused) return true;
            int id = ObjectNumbers.Of(obj);
            if (_inScene.TryGetValue(id, out bool inScene)) return inScene;
            long t = Perf.Start();
            try { inScene = ReadInScene(obj); }
            catch (Exception ex)
            {
                _sceneMembershipRefused = true;
                Faults.Say("TypeHelper.InScene", ex, "scene membership cannot be read here: prefabs are treated as shown");
                return true;
            }
            finally { Perf.Stop(Perf.SceneRead, t); }
            _inScene[id] = inScene;
            return inScene;
        }

        /// <summary>
        /// Whether that object sits in a loaded scene — including the DontDestroyOnLoad one. A prefab
        /// or any other asset belongs to none: its scene is not valid.
        ///
        /// ⚠ Asked through <c>Scene.IsValid()</c>, not <c>Scene.handle</c>: recent Unity 6 changed the
        /// type of <c>handle</c>, and a mod built against the int getter met a MissingMethodException
        /// on 6000.6 — every prefab then counted as shown (found by the probe bench, 2026-09-30).
        ///
        /// ⚠ A method of its own, guarded by its caller: IL2CPP resolves a member the game lacks when
        /// it compiles the method that NAMES it, so a guard written inside would never run.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadInScene(UnityEngine.Object obj)
        {
            var go = obj as GameObject;
            if (go == null)
            {
                // An IL2CPP array element is wrapped as UnityEngine.Object: C# casts do not see the
                // component it is, TryCast does.
                var comp = obj as Component ?? Il2CppCast(obj, typeof(Component)) as Component;
                if (comp == null) return true; // not a component after all: nothing to decide, kept
                go = comp.gameObject;
            }
            return go != null && go.scene.IsValid();
        }

        /// <summary>Forgets which objects were seen in a scene — called when a scene unloads.</summary>
        public static void ForgetSceneMembership() => _inScene.Clear();

        /// <summary>
        /// Find all loaded objects of an ASSET type (ScriptableObject-derived, e.g.
        /// TMP_FontAsset). Always uses Resources.FindObjectsOfTypeAll, the ONLY API that
        /// returns assets which are not live scene objects.
        ///
        /// Why this is separate from FindAllObjectsOfType: that method's Mono path tries
        /// Object.FindObjectsOfType first and returns its (empty but non-null) result for
        /// assets — ScriptableObjects are never returned by FindObjectsOfType (scene-only),
        /// so it short-circuits before ever reaching Resources.FindObjectsOfTypeAll. That
        /// left Mono + modern-TMP games (e.g. clone-source lookup for custom fonts) finding
        /// zero TMP_FontAssets. Routing asset scans here aligns Mono with the IL2CPP path,
        /// which already goes through Resources.FindObjectsOfTypeAll.
        ///
        /// Note: this is for ASSETS only. Do NOT use it for Component scans (scene text):
        /// FindObjectsOfTypeAll also returns prefabs, inactive objects and built-in assets,
        /// which those scans intentionally exclude.
        /// </summary>
        public static UnityEngine.Object[] FindAllAssetsOfType(Type type)
        {
            if (type == null) return new UnityEngine.Object[0];

            // IL2CPP: FindAllObjectsOfType already routes through Resources.FindObjectsOfTypeAll
            if (_il2cppHelpersInitialized && _il2cppTypeOfMethod != null && _il2cppResourcesFindAllMethod != null)
            {
                return FindAllObjectsOfType(type);
            }

            // Mono: call Resources.FindObjectsOfTypeAll directly via reflection
            return FindAllAssetsOfTypeMono(type);
        }

        /// <summary>
        /// Mono-only asset scan via Resources.FindObjectsOfTypeAll (pure reflection).
        /// NoInlining prevents JIT from resolving the method reference on IL2CPP.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static UnityEngine.Object[] FindAllAssetsOfTypeMono(Type type)
        {
            try
            {
                var method = typeof(Resources).GetMethod("FindObjectsOfTypeAll",
                    BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(Type) }, null);
                if (method != null)
                {
                    var result = method.Invoke(null, new object[] { type }) as UnityEngine.Object[];
                    if (result != null) return result;
                }
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[TypeHelper] FindAllAssetsOfType failed for {type.Name}: {ex.Message}");
            }

            return new UnityEngine.Object[0];
        }

        // Resolved once, not per call: this runs for every registered type on every refresh
        // cycle, and a GetMethod per call was a measurable share of nothing useful.
        private static bool _findResolved;
        private static MethodInfo _findByTypeUnsorted;     // FindObjectsByType(Type, FindObjectsInactive, FindObjectsSortMode)
        private static object[] _findByTypeArgs;           // {type, Include, None} — type patched per call
        private static MethodInfo _findOfTypeInactive;     // FindObjectsOfType(Type, bool)

        /// <summary>
        /// Mono-only fallback using pure reflection (no direct Unity method references).
        /// NoInlining prevents JIT from resolving these method references on IL2CPP.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static UnityEngine.Object[] FindAllObjectsOfTypeMono(Type type)
        {
            if (!_findResolved)
            {
                _findResolved = true;
                // Assembly.GetType and GetMethod answer null when the member is not there; they do
                // not throw, so nothing here is caught.
                //
                // 🔴 The unsorted lookup first, wherever the engine has it (2021.3.18+ / 2022.2+).
                // FindObjectsOfType sorts its result by instance id, and Unity's own
                // deprecation note calls the unsorted mode "considerably faster". Measured on
                // a bench save: the sorted call cost 31 ms — an atomic hitch no per-frame
                // budget can split — for every type, every cycle. Same semantics otherwise:
                // inactive objects included, as the call below always asked for.
                var inactiveEnum = typeof(UnityEngine.Object).Assembly.GetType("UnityEngine.FindObjectsInactive");
                var sortEnum = typeof(UnityEngine.Object).Assembly.GetType("UnityEngine.FindObjectsSortMode");
                if (inactiveEnum != null && sortEnum != null)
                {
                    _findByTypeUnsorted = typeof(UnityEngine.Object).GetMethod("FindObjectsByType",
                        BindingFlags.Public | BindingFlags.Static,
                        null, new Type[] { typeof(Type), inactiveEnum, sortEnum }, null);
                    if (_findByTypeUnsorted != null)
                        _findByTypeArgs = new object[] { null, Enum.ToObject(inactiveEnum, 1), Enum.ToObject(sortEnum, 0) };
                }
                _findOfTypeInactive = typeof(UnityEngine.Object).GetMethod("FindObjectsOfType",
                    BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(Type), typeof(bool) }, null);
                TranslatorCore.LogDebug(_findByTypeUnsorted != null
                    ? "[TypeHelper] scene lookup: FindObjectsByType (unsorted, inactive included)"
                    : "[TypeHelper] scene lookup: FindObjectsOfType (sorted) — FindObjectsByType not on this engine");
            }

            if (_findByTypeUnsorted != null)
            {
                try
                {
                    _findByTypeArgs[0] = type;
                    var result = _findByTypeUnsorted.Invoke(null, _findByTypeArgs) as UnityEngine.Object[];
                    if (result != null) return result;
                }
                // Each lookup below is an older engine's way of asking the same thing: a refusal
                // moves on to the next one, and is said.
                catch (Exception ex) { Faults.Say("TypeHelper.FindAllObjectsOfTypeMono FindObjectsByType", ex, type.Name); }
            }

            // Use reflection for ALL calls to avoid JIT resolution issues
            try
            {
                // FindObjectsOfType(Type, bool) — the sorted, older API
                if (_findOfTypeInactive != null)
                {
                    var result = _findOfTypeInactive.Invoke(null, new object[] { type, true }) as UnityEngine.Object[];
                    if (result != null) return result;
                }
            }
            catch (Exception ex) { Faults.Say("TypeHelper.FindAllObjectsOfTypeMono FindObjectsOfType(Type, bool)", ex, type.Name); }

            try
            {
                // Try FindObjectsOfType(Type) via reflection
                var method = typeof(UnityEngine.Object).GetMethod("FindObjectsOfType",
                    BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(Type) }, null);
                if (method != null)
                {
                    var result = method.Invoke(null, new object[] { type }) as UnityEngine.Object[];
                    if (result != null) return result;
                }
            }
            catch (Exception ex) { Faults.Say("TypeHelper.FindAllObjectsOfTypeMono FindObjectsOfType(Type)", ex, type.Name); }

            try
            {
                // Try Resources.FindObjectsOfTypeAll(Type) via reflection
                var method = typeof(Resources).GetMethod("FindObjectsOfTypeAll",
                    BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(Type) }, null);
                if (method != null)
                {
                    var result = method.Invoke(null, new object[] { type }) as UnityEngine.Object[];
                    if (result != null) return result;
                }
            }
            catch (Exception ex) { Faults.Say("TypeHelper.FindAllObjectsOfTypeMono Resources.FindObjectsOfTypeAll", ex, type.Name); }

            return new UnityEngine.Object[0];
        }

        /// <summary>
        /// Create a ScriptableObject of a given type, compatible with IL2CPP.
        /// Uses generic CreateInstance&lt;T&gt;() which works on IL2CPP,
        /// unlike CreateInstance(Type) which has signature mismatch.
        /// </summary>
        public static UnityEngine.Object CreateScriptableObject(Type type)
        {
            if (type == null) return null;

            // Try generic version first: ScriptableObject.CreateInstance<T>()
            // This works on both Mono and IL2CPP
            try
            {
                var soType = typeof(ScriptableObject);
                MethodInfo genericMethod = null;
                foreach (var m in soType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "CreateInstance" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                    {
                        genericMethod = m;
                        break;
                    }
                }

                if (genericMethod != null)
                {
                    var specific = genericMethod.MakeGenericMethod(type);
                    var result = specific.Invoke(null, null);
                    if (result is UnityEngine.Object uobj)
                        return uobj;
                }
            }
            // The engine refusing the generic form: the non-generic one is tried, and it is said.
            catch (Exception ex) { Faults.Say("TypeHelper.CreateScriptableObject generic", ex, type.Name); }

            // Fallback: non-generic via reflection (avoids JIT issues)
            return CreateScriptableObjectMono(type);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static UnityEngine.Object CreateScriptableObjectMono(Type type)
        {
            try
            {
                // Try CreateInstance(Type) via reflection
                var method = typeof(ScriptableObject).GetMethod("CreateInstance",
                    BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(Type) }, null);
                if (method != null)
                {
                    var result = method.Invoke(null, new object[] { type });
                    if (result is UnityEngine.Object uobj)
                        return uobj;
                }
            }
            catch (Exception ex) { Faults.Say("TypeHelper.CreateScriptableObjectMono CreateInstance(Type)", ex, type.Name); }

            try
            {
                var obj = Activator.CreateInstance(type);
                if (obj is UnityEngine.Object uobj)
                    return uobj;
            }
            catch (Exception ex) { Faults.Say("TypeHelper.CreateScriptableObjectMono Activator", ex, type.Name); }

            TranslatorCore.LogWarning($"[TypeHelper] Cannot create ScriptableObject of type {type.Name}");
            return null;
        }

        #endregion

        #region Component access by runtime Type

        // ⚠ Deliberately NOT shared with GetHierarchyCanvasGroupAlpha's own resolution above,
        // which looks the same and is not: that one avoids the 'as Component' cast on purpose,
        // because it fails on IL2CPP, and goes through Il2CppCast instead. Merging the two
        // would break that diagnostic on the very runtime it was written for.
        private static MethodInfo _componentByTypeMethod;
        private static bool _componentByTypeSearched;
        private static bool _componentByTypeDirect = true;
        private static bool _saidItCannotResolve;

        /// <summary>
        /// Get a component whose type is only known at runtime.
        /// </summary>
        /// <remarks>
        /// ⚠ The ONLY place allowed to call the non-generic GetComponent(Type) — the build check
        /// (check-il2cpp-safety.ps1) fails on it anywhere else. Under IL2CPP that overload does not
        /// exist and the call throws MissingMethodException; when the type IS known at compile
        /// time the answer is simply GetComponent&lt;T&gt;(), which is why this helper is reserved
        /// for the handful of callers holding a Type resolved through reflection (TMP_Text, UI.Text,
        /// the image types) that cannot be named in a generic argument at all.
        ///
        /// Gathered here from ImageReplacer, which had it privately, so TranslatorPatches stops
        /// calling the raw overload with no protection whatsoever.
        ///
        /// ⚠ Says so once when it cannot resolve. Returning null in silence — as the original did —
        /// makes "this game has no such component" and "we cannot look components up on this
        /// runtime" indistinguishable, which is the difference between nothing to translate and
        /// the translation quietly not happening.
        /// </remarks>
        /// <summary>
        /// The overload IL2CPP's interop does not have (it takes an Il2CppSystem.Type), alone in
        /// its method: named inside GetComponentByType, the runtime would refuse to compile that
        /// whole method — the reflection path included — the way it refused Compat.MakeTexture2D
        /// on a game (analyse/pieges-projet.md §9). The try is in the caller.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Component GetComponentDirect(GameObject go, Type type) => go.GetComponent(type);

        public static Component GetComponentByType(GameObject go, Type type)
        {
            if (go == null || type == null) return null;

            if (_componentByTypeDirect)
            {
                try
                {
                    return GetComponentDirect(go, type);
                }
                catch (MissingMethodException)
                {
                    _componentByTypeDirect = false;
                    TranslatorCore.LogDebug("[TypeHelper] GetComponent(Type) absent on this runtime, switching to reflection");
                }
                // A GameObject destroyed since, or the engine refusing: said.
                catch (Exception ex)
                {
                    Faults.Say("TypeHelper.GetComponentByType", ex, type.Name);
                    return null;
                }
            }

            if (!_componentByTypeSearched)
            {
                _componentByTypeSearched = true;
                // GetMethods lists; it does not throw.
                foreach (var method in go.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (method.Name != "GetComponent") continue;
                    var parms = method.GetParameters();
                    if (parms.Length == 1 && parms[0].ParameterType == typeof(Type))
                    {
                        _componentByTypeMethod = method;
                        break;
                    }
                }

                if (_componentByTypeMethod == null && !_saidItCannotResolve)
                {
                    _saidItCannotResolve = true;
                    TranslatorCore.LogWarning(
                        "[TypeHelper] This runtime exposes no GetComponent(Type); components whose type is "
                        + "only known at runtime cannot be reached. Anything relying on them is inactive.");
                }
            }

            if (_componentByTypeMethod != null)
            {
                try
                {
                    return _componentByTypeMethod.Invoke(go, new object[] { type }) as Component;
                }
                catch (Exception ex) { Faults.Say("TypeHelper.GetComponentByType reflection", ex, type.Name); }
            }

            return null;
        }

        /// <summary>The Mono overload, alone in its method for the same reason as <see cref="GetComponentDirect"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Component AddComponentDirect(GameObject go, Type type) => go.AddComponent(type);

        private static MethodInfo _addComponentIl2Cpp;
        private static MethodInfo _il2cppTypeOfForAdd;

        /// <summary>
        /// Add a component whose type is only known at runtime (tk2d's font data, made by Tk2dFonts).
        /// ⚠ The ONLY place allowed the non-generic AddComponent(Type) — check-il2cpp-safety.ps1 holds
        /// it, as for GetComponent. Under IL2CPP that overload takes an Il2CppSystem.Type: the type is
        /// given through Il2CppType.Of&lt;T&gt;() and the answer cast back to the asked type.
        /// Throws what the engine throws; the caller says it.
        /// </summary>
        public static Component AddComponentByType(GameObject go, Type type)
        {
            if (go == null || type == null) return null;
            if (TranslatorCore.Adapter?.IsIL2CPP != true) return AddComponentDirect(go, type);

            if (_addComponentIl2Cpp == null)
            {
                // GetMethods lists; it does not throw.
                foreach (var method in go.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (method.Name != "AddComponent" || method.IsGenericMethodDefinition) continue;
                    var parms = method.GetParameters();
                    if (parms.Length == 1 && parms[0].ParameterType != typeof(Type)) { _addComponentIl2Cpp = method; break; }
                }
                _il2cppTypeOfForAdd = _il2cppTypeOfMethod;
                if (_il2cppTypeOfForAdd == null)
                {
                    var il2cppType = Type.GetType("Il2CppInterop.Runtime.Il2CppType, Il2CppInterop.Runtime");
                    if (il2cppType != null)
                        foreach (var method in il2cppType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                            if (method.Name == "Of" && method.IsGenericMethodDefinition && method.GetParameters().Length == 0)
                            { _il2cppTypeOfForAdd = method; break; }
                }
                if (_addComponentIl2Cpp == null || _il2cppTypeOfForAdd == null)
                    throw new MissingMethodException("GameObject.AddComponent(Il2CppSystem.Type) or Il2CppType.Of<T>() not found on this runtime");
            }
            var typeObject = _il2cppTypeOfForAdd.MakeGenericMethod(type).Invoke(null, null);
            var added = _addComponentIl2Cpp.Invoke(go, new[] { typeObject });
            return Il2CppCast(added, type) as Component;
        }

        #endregion
    }
}
