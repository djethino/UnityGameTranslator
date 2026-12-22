using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Handles component scanning for both Mono and IL2CPP runtimes.
    /// Uses a unified RegisteredTextType system to eliminate Mono/IL2CPP code duplication.
    /// </summary>
    public static class TranslatorScanner
    {
        #region IL2CPP Reflection Cache

        private static MethodInfo il2cppTypeOfMethod;
        private static MethodInfo resourcesFindAllMethod;
        private static MethodInfo tryCastMethod;
        private static bool il2cppMethodsInitialized = false;
        private static bool il2cppScanAvailable = false;

        #endregion

        #region Registered Types

        // Unified list of all text component types to scan
        private static readonly List<RegisteredTextType> _registeredTypes = new List<RegisteredTextType>();

        /// <summary>Public read-only access to registered types (for Find by Value).</summary>
        public static IReadOnlyList<RegisteredTextType> RegisteredTypes => _registeredTypes;
        private static bool _typesRegistered = false;

        /// <summary>
        /// Find a component by instance ID across all registered type caches.
        /// Used by FontManager for font restore operations.
        /// </summary>
        public static object FindCachedComponentById(int instanceId)
        {
            foreach (var type in _registeredTypes)
            {
                if (type.CachedComponents == null) continue;
                foreach (var obj in type.CachedComponents)
                {
                    if (obj != null && ObjectNumbers.Of(obj) == instanceId)
                        return obj;
                }
            }
            return null;
        }

        /// <summary>
        /// Register a type for scanning. Called by RegisterBuiltInTypes and TranslatorPatches.
        /// </summary>
        public static void RegisterType(RegisteredTextType type)
        {
            if (type == null || type.ComponentType == null) return;

            // Avoid duplicate registration
            foreach (var existing in _registeredTypes)
            {
                if (existing.ComponentType == type.ComponentType)
                    return;
            }

            // A type IL2CPP left out of the game whole has no instance to find — scanning for it would
            // only send every lookup down the slower routes (TextMesh in a game that never used it:
            // a Fault at registration, then a fallback warning, 2026-10-01). Said once, not scanned.
            if (TranslatorCore.Adapter?.IsIL2CPP == true && TypeHelper.Il2CppClassAbsent(type.ComponentType))
            {
                TranslatorCore.LogInfo($"[Scanner] {type.Name}: not in this game (IL2CPP has no class for it) — not scanned");
                return;
            }

            // Set up IL2CPP cache for this type if available
            if (il2cppScanAvailable && il2cppTypeOfMethod != null)
            {
                // Reflection into the game's runtime: a type it does not know refuses here, and no
                // condition can tell beforehand. Said, since that type then goes unscanned on IL2CPP.
                try
                {
                    type.IL2CPPType = il2cppTypeOfMethod.MakeGenericMethod(type.ComponentType).Invoke(null, null);
                }
                catch (Exception ex) { Faults.Say("Scanner.RegisterType Il2CppType.Of", ex, $"{type.Name}: not scanned through IL2CPP"); }

                if (tryCastMethod != null)
                {
                    try
                    {
                        type.TryCastMethod = tryCastMethod.MakeGenericMethod(type.ComponentType);
                    }
                    catch (Exception ex) { Faults.Say("Scanner.RegisterType TryCast", ex, $"{type.Name}: found objects are not cast"); }
                }
            }

            _registeredTypes.Add(type);
            TranslatorCore.LogDebug($"[Scanner] Registered type: {type.Name} (Category={type.Category})");
        }


        #endregion

        #region Batch Processing

        private const int BATCH_SIZE = 200; // Process 200 components per scan cycle
        private static bool scanCycleComplete = true;

        // 🔴 Which kinds have been walked end to end since the round began. Read ScanRound: the
        // question used to be "did they all finish in this very call", which two lists longer than
        // a batch can never answer yes to, and a scene therefore got exactly one pass in its life.
        private static readonly Engine.ScanRound _round = new Engine.ScanRound();

        #endregion

        #region Component Cache

        private static float lastComponentCacheTime = 0f;
        // Refresh interval is read from Config.max_text_detection_latency_seconds.
        // Floor below to avoid pathological values (config typo, 0).
        private const float MIN_REFRESH_INTERVAL = 0.05f;
        private static bool cacheRefreshPending = false;

        #endregion

        #region Adaptive Frame-Time Budget

        // Ring buffer of recent frame times (ms). Used to derive a per-frame work budget
        // for the scanner that stays under the natural frame-time noise — so scan work is
        // invisible to the player's perception of the framerate.
        private const int FRAME_TIME_BUFFER_SIZE = 60;
        private static readonly float[] _frameTimeBuffer = new float[FRAME_TIME_BUFFER_SIZE];
        private static int _frameTimeIdx = 0;
        private static int _frameTimeCount = 0;

        // Stopwatch reused per Scan() call to measure how much budget we've consumed.
        private static readonly System.Diagnostics.Stopwatch _scanFrameSw = new System.Diagnostics.Stopwatch();

        /// <summary>
        /// Record the duration of the previous frame. Called every frame from
        /// TranslatorCore.OnUpdate so the adaptive budget reflects the actual game's pacing.
        /// </summary>
        public static void RecordFrameTime()
        {
            float frameMs = Time.unscaledDeltaTime * 1000f;
            // Guard against the very first frame (deltaTime can be 0 or huge)
            if (frameMs <= 0f || frameMs > 1000f) return;
            _frameTimeBuffer[_frameTimeIdx] = frameMs;
            _frameTimeIdx = (_frameTimeIdx + 1) % FRAME_TIME_BUFFER_SIZE;
            if (_frameTimeCount < FRAME_TIME_BUFFER_SIZE) _frameTimeCount++;
        }

        /// <summary>
        /// Derive the per-frame scan budget (in milliseconds) from the recorded frame times.
        /// Budget = standard deviation of recent frames — this is the natural noise floor
        /// of the game's framerate, so anything within that is imperceptible to the player.
        /// Clamped at [0.5ms, mean*0.5] for safety (must make some progress, can't take a
        /// full frame).
        /// </summary>
        private static float ComputeAdaptiveBudgetMs()
        {
            if (_frameTimeCount < 5)
            {
                // Not enough data yet — small bootstrap budget. Fully replaced after ~5 frames.
                return 1f;
            }

            int n = _frameTimeCount;
            float sum = 0f, sumSq = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = _frameTimeBuffer[i];
                sum += t;
                sumSq += t * t;
            }
            float mean = sum / n;
            float variance = (sumSq / n) - (mean * mean);
            float stdDev = (variance > 0f) ? Mathf.Sqrt(variance) : 0f;

            return Mathf.Clamp(stdDev, 0.5f, mean * 0.5f);
        }

        /// <summary>
        /// The budget for work somebody ASKED for and is watching — a variable scan, not the
        /// background pass.
        ///
        /// 🔴 **Half a frame, and that is not a number picked here**: it is the ceiling
        /// <see cref="ComputeAdaptiveBudgetMs"/> already clamps to, derived from the game's own
        /// measured pacing. The distinction is about consent, not about cost. Background work must
        /// stay under the frame-time noise, so nobody can tell it is running; work somebody
        /// started and is watching a progress line for may take visibly more, and halving the
        /// frame rate for a few seconds is a fair trade against freezing the game outright — which
        /// is what the variable scan did before 2026-09-19.
        ///
        /// ⚠ Falls back to 8 ms only before five frames have been recorded, the same bootstrap
        /// the adaptive budget uses: with no measurement there is nothing to derive from.
        /// </summary>
        public static float DeliberateBudgetMs()
        {
            if (_frameTimeCount < 5) return 8f;

            float sum = 0f;
            for (int i = 0; i < _frameTimeCount; i++) sum += _frameTimeBuffer[i];
            return Mathf.Max(1f, (sum / _frameTimeCount) * 0.5f);
        }

        #endregion

        #region Incremental Refresh State

        // The cache refresh used to be one monolithic call (RefreshAllCaches) that ran
        // FindObjectsOfTypeAll for every registered text type in a single frame — a 50-100ms
        // spike on big scenes. Now we split it across frames using the adaptive budget.

        private static bool _refreshInProgress = false;
        private static readonly UnityEngine.Object[] _noComponents = new UnityEngine.Object[0];
        private static int _refreshTypeIndex = 0;
        private static int _refreshNewTotal = 0;
        private static List<RegisteredTextType> _refreshNeedsFilter;

        // Phase 2 (mutualized MonoBehaviourFilter) incremental state.
        // The single FindAllObjectsOfType(Component) call remains atomic (Unity API), but
        // the per-component filtering loop is split across frames. State is initialized by
        // BeginPhase2, advanced by ContinuePhase2, applied & cleared by EndPhase2.
        private static bool _phase2InProgress = false;
        private static UnityEngine.Object[] _phase2Components;
        private static int _phase2Index = 0;
        private static List<RegisteredTextType> _phase2Types;
        private static Dictionary<RegisteredTextType, List<UnityEngine.Object>> _phase2Results;
        private static Dictionary<RegisteredTextType, HashSet<int>> _phase2SeenIds;
        // Components processed between budget checks. Trade-off: smaller = better budget
        // adherence, larger = less stopwatch overhead. 32 is small enough that worst-case
        // overshoot is well under 1ms even with reflection-heavy filtering.
        private const int PHASE2_BUDGET_CHECK_INTERVAL = 32;

        #endregion

        #region Quick Skip Cache

        // Track objects that have been processed and haven't changed
        // Key: instanceId, Value: last processed text hash
        private static readonly Dictionary<int, int> processedTextHashes = ForgetByNumber.Tracked(new Dictionary<int, int>());

        // Per-cycle dedup: prevents processing same component through overlapping types
        // (e.g. TMP_Text scan returns TextMeshProUGUI components, which also have their own type entry)
        // Cleared at start of each Scan() call.
        private static readonly HashSet<int> _processedThisCycle = new HashSet<int>();

        // Track InputField text components (user input, not placeholder) - never translate these
        private static readonly HashSet<int> inputFieldTextIds = ForgetByNumber.Tracked(new HashSet<int>());

        // Track original text per component (before translation was applied)
        // Key: component InstanceID, Value: original text before translation, and the component
        // it belongs to — so a scene change forgets the components it destroyed and only those.
        // Used to restore originals when translations are disabled at runtime
        private struct OriginalText
        {
            public object Component;
            public string Text;
        }
        private static readonly Dictionary<int, OriginalText> componentOriginals = ForgetByNumber.Tracked(new Dictionary<int, OriginalText>());

        #endregion

        #region Pending Updates Queue (thread-safe)

        // Queue for translations completed by worker thread, to be applied on main thread
        private static readonly object pendingUpdatesLock = new object();
        private static Queue<PendingUpdate> pendingUpdates = new Queue<PendingUpdate>();

        private struct PendingUpdate
        {
            public string OriginalText;
            public string Translation;
            public List<object> Components;
        }

        #endregion

        /// <summary>
        /// Reset caches on scene change.
        /// </summary>
        public static void OnSceneChange()
        {
            lastComponentCacheTime = 0f;
            scanCycleComplete = true;
            cacheRefreshPending = false;
            // Abort any in-progress incremental refresh; the new scene needs a fresh one.
            _refreshInProgress = false;
            _refreshTypeIndex = 0;
            _refreshNeedsFilter = null;
            // Phase 2 references components from the previous scene; they may be invalid now.
            ResetPhase2State();
            processedTextHashes.Clear();
            inputFieldTextIds.Clear();
            ScanProbe.Forget();
            // 🔴 Only the components the scene change DESTROYED. A component that survives it — a
            // pause menu, a HUD, anything under DontDestroyOnLoad — still shows its translation,
            // and its original is the only way switching translations off can give it back:
            // clearing them all left a whole menu in the target language (in the replacement font
            // restored to the game's, which had none of its letters: blank) once the player had
            // moved past the title screen.
            ForgetDestroyedOriginals();
            _renderWatch.Clear();

            // Clear all per-type caches and reset discovery strategies
            foreach (var type in _registeredTypes)
            {
                type.CachedComponents = null;
                type.BatchIndex = 0;
                type.LoggedOnce = false;
                type.ResetStrategyStates();
            }

            // Clear pending updates (components from old scene are invalid)
            lock (pendingUpdatesLock)
            {
                pendingUpdates.Clear();
            }
        }

        /// <summary>
        /// Force refresh of component caches.
        /// Use before RefreshForFont to ensure all components are captured.
        /// </summary>
        public static void ForceRefreshCache()
        {
            try
            {
                if (!_typesRegistered) RegisterBuiltInTypes();

                // 🔴 The same rule as the cycle: a type that announces its arrivals keeps its list
                // until one arrived. A font rewrite refreshes every game font that takes it, one
                // after the other — five fonts were five scene-wide lookups per type in one frame
                // (~135 ms each in a large scene, 2026-10-04) to re-confirm that nothing was there.
                // ⚠ The cycle this cancels (below) has already consumed what appeared before it
                // began: LooksUp still sees it in _cycleAppeared.
                int total = 0;
                foreach (var type in _registeredTypes)
                {
                    if (LooksUp(type, outsideCycle: true))
                        type.CachedComponents = RefreshTypeCache(type);
                    total += type.CachedComponents?.Length ?? 0;
                }

                lastComponentCacheTime = Time.time;
                _lateUpdateCacheDirty = true;

                // We just refreshed everything synchronously — cancel any in-progress
                // incremental refresh so it doesn't redundantly re-scan types we just did.
                _refreshInProgress = false;
                _refreshTypeIndex = 0;
                _refreshNeedsFilter = null;
                ResetPhase2State();

                TranslatorCore.LogDebug($"[Scanner] Force refreshed cache: {total} total components across {_registeredTypes.Count} types");
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] ForceRefreshCache error: {ex.Message}");
            }
        }

        /// <summary>
        /// Clear the processed text cache. Call when settings change to force re-evaluation.
        /// </summary>
        public static void ClearProcessedCache()
        {
            processedTextHashes.Clear();
            // Reset batch indices to start fresh
            foreach (var type in _registeredTypes)
            {
                type.BatchIndex = 0;
            }
            scanCycleComplete = true;
        }

        #region Unified Scan

        // === PROFILING (activate via debug file in plugin folder) ===
        private static readonly System.Diagnostics.Stopwatch _scanProfSw = new System.Diagnostics.Stopwatch();
        private static long _scanProfRefreshTicks = 0;
        private static long _scanProfBatchTicks = 0;
        private static int _scanProfCount = 0;
        /// <summary>Under this, a pass nobody notices; over it, the one line that says what it cost.</summary>
        private const double FeltMs = 100.0;

        private static int _scanProfRefreshCount = 0;
        private static float _scanProfLastLog = 0f;

        /// <summary>One tick of the scanner, on both Mono and IL2CPP runtimes.</summary>
        public static void Scan()
        {
            // Apply any pending translations from AI (main thread) - always do this
            // 🔴 ONE budget and ONE stopwatch for the whole tick, computed before any pass runs.
            // Every periodic walk the mod does — the pending updates and their font passes, the
            // UI Toolkit walk, the component refresh — spends from the same allowance, derived
            // from this game's own frame-time noise. A pass that ignored it produced exactly the
            // stutter this is meant to prevent (the UI Toolkit walk: 45 ms in one frame).
            float tickBudgetMs = ComputeAdaptiveBudgetMs();
            _scanFrameSw.Restart();

            ProcessPendingUpdates(tickBudgetMs);

            // 🔴 Before everything that follows, and above ShouldSkipScanning: a spread carrying
            // "translations off" must finish even on a tick where there is nothing to scan. It
            // spends from the tick's own allowance, like every other walk here.
            PumpSpreadRefresh(tickBudgetMs, _scanFrameSw);

            // Register types on first invocation (after TypeHelper.Initialize() + InitializeIL2CPP())
            if (!_typesRegistered) RegisterBuiltInTypes();

            // Skip scanning if there's no useful work to do
            if (ShouldSkipScanning())
                return;

            // ⚠ Its own pass, before the component work and not part of it. UI Toolkit text is not
            // a Component, so none of the machinery below — the registered types, the incremental
            // component cache, the per-component batch — can reach it. It has its own cadence and
            // its own budget inside UIToolkitSupport.
            bool profiling = TranslatorCore.DebugMode;
            if (profiling) _scanProfSw.Restart();
            float currentTime = Time.realtimeSinceStartup;

            // The tick's budget, computed at the top — not restarted here: what the passes above
            // already spent counts against the same frame.
            float budgetMs = tickBudgetMs;

            // ⚠ Computed BEFORE the UI Toolkit pass and handed to it, with the same stopwatch:
            // one budget for the frame, shared by both walks, so neither can spend it twice. That
            // pass used to run unbudgeted and cost 45 ms in one frame (measured) — the periodic
            // stutter. Whatever it does not finish stays on its stack for the next frame.
            UIToolkitSupport.Scan(budgetMs, _scanFrameSw);

            // Refresh interval is config-driven (UX choice: how long can a new component
            // stay untranslated). Floor at MIN_REFRESH_INTERVAL to avoid pathological values.
            float refreshInterval = TranslatorCore.Config?.max_text_detection_latency_seconds ?? 1f;
            if (refreshInterval < MIN_REFRESH_INTERVAL) refreshInterval = MIN_REFRESH_INTERVAL;

            // ─── Phase 1: cache refresh (incremental) ──────────────────────────────────
            // Decide whether to start a new refresh cycle.
            if (!_refreshInProgress && scanCycleComplete)
            {
                bool refreshDue = (currentTime - lastComponentCacheTime > refreshInterval)
                                  || lastComponentCacheTime == 0f;
                if (refreshDue)
                {
                    StartIncrementalRefresh();
                }
            }

            // Continue an in-progress refresh, possibly across several Scan() calls.
            if (_refreshInProgress)
            {
                bool refreshDone = ContinueIncrementalRefresh(budgetMs);
                if (refreshDone)
                {
                    lastComponentCacheTime = currentTime;
                    cacheRefreshPending = false;
                    _scanProfRefreshCount++;
                }
                else
                {
                    // Budget consumed by refresh — defer ProcessBatch to next call.
                    if (profiling) RecordProfilingCounters(currentTime, _scanProfSw.ElapsedTicks, 0);
                    return;
                }
            }

            long afterRefresh = profiling ? _scanProfSw.ElapsedTicks : 0;

            // ─── Phase 2: per-component processing (already incremental via BatchIndex) ──
            try
            {
                // Clear per-cycle dedup only when starting a fresh cycle (so dedup spans
                // the whole cycle even if it gets split across frames by the budget).
                if (scanCycleComplete) { _processedThisCycle.Clear(); _round.Restart(); }

                int typeCount = _registeredTypes.Count;
                _round.Track(typeCount);
                // ⚠ Rotating start: with a small budget the first type ate every frame and the
                // last ones never advanced (their BatchIndex stayed put for the whole session).
                if (_batchTypeStart >= typeCount) _batchTypeStart = 0;
                for (int step = 0; step < typeCount; step++)
                {
                    int index = (_batchTypeStart + step) % typeCount;
                    var type = _registeredTypes[index];
                    if (type.CachedComponents == null || type.CachedComponents.Length == 0)
                    {
                        // Nothing to walk is walked: a game with no UI.Text at all must not hold
                        // the round open for ever on its behalf.
                        _round.NothingToSweep(index);
                        continue;
                    }
                    // 🔴 The frame's first eligible kind always gets a turn, whatever the passes
                    // above already spent. ProcessBatch guarantees sixteen components once it is
                    // entered; without this, a frame whose budget was gone before the sweep started
                    // advanced nothing at all — and a round that can stall is the very defect this
                    // was rewritten to remove.
                    if (step > 0 && _scanFrameSw.Elapsed.TotalMilliseconds > budgetMs)
                    {
                        // Budget exhausted — resume next frame from where we are
                        // (each type's BatchIndex remembers its progress).
                        _batchTypeStart = index;
                        break;
                    }
                    if (ProcessBatch(type, budgetMs)) _round.WentRound(index);
                    else { _batchTypeStart = index; break; }
                }
                scanCycleComplete = _round.Complete;
                if (scanCycleComplete) _batchTypeStart = 0;
            }
            // Runs every frame: let through, a failure here would be logged by the tick on every
            // frame and stop the rest of it. Said once, then counted — a round that keeps failing
            // never completes, and that must show.
            catch (Exception ex) { Faults.Say("Scanner.Scan per-component pass", ex); }

            if (profiling)
            {
                RecordProfilingCounters(currentTime, afterRefresh, _scanProfSw.ElapsedTicks - afterRefresh);
            }
        }

        private static void RecordProfilingCounters(float currentTime, long refreshTicks, long batchTicks)
        {
            _scanProfRefreshTicks += refreshTicks;
            _scanProfBatchTicks += batchTicks;
            _scanProfCount++;

            // Log every 5 seconds
            if (currentTime - _scanProfLastLog > 5f)
            {
                _scanProfLastLog = currentTime;
                double freq = System.Diagnostics.Stopwatch.Frequency;
                TranslatorCore.LogDebug($"[SCAN-PERF] {_scanProfCount} scans in 5s ({_scanProfRefreshCount} refreshes) | " +
                    $"Refresh={_scanProfRefreshTicks / freq * 1000:F1}ms | " +
                    $"Batch={_scanProfBatchTicks / freq * 1000:F1}ms | " +
                    $"BudgetMs={ComputeAdaptiveBudgetMs():F2}");
                _scanProfCount = 0;
                _scanProfRefreshCount = 0;
                _scanProfRefreshTicks = 0;
                _scanProfBatchTicks = 0;
            }
        }

        /// <summary>
        /// Refresh caches for all registered types using 2-phase approach:
        /// Phase 1: Direct scans per type (IL2CPP native, TypeHelper, Static lists) — cheap, targeted.
        /// Phase 2: Mutualized MonoBehaviourFilter — ONE FindAllObjectsOfType(Component) call
        ///          shared across all types that still need it. Avoids N expensive calls.
        /// </summary>
        private static int _lastTotalComponentCount = 0;
        // Last periodic direct font-application pass (see ApplyReplacementsToScene)
        private static float _lastDirectFontApply = 0f;

        /// <summary>
        /// Begin a new incremental refresh cycle. Cheap setup; the actual work is done
        /// across subsequent ContinueIncrementalRefresh() calls until the budget allows
        /// the cycle to complete.
        /// </summary>
        // 🔴 Components announce their arrival, so the scene is not searched to find out whether
        // any appeared. The per-type lookup is one atomic engine call whose cost follows the SCENE,
        // not the type: 0.1 ms in a menu, ~25-30 ms in a large city — measured — and the refresh
        // made two of them every detection cycle to re-confirm that TMP_Text and UI.Text were
        // still absent from a UI Toolkit game. Felt as one hitch per second.
        //
        // 🔴 Announced PER TYPE, by the OnEnable that every instance of that type runs — on
        // creation and on activation of a hidden pane, the two ways a static-text component
        // reaches the screen without a set_text. A single "some graphic was enabled" flag got
        // both wrong at once: any Image (or the mod's own window) made UI.Text and TMP_Text look
        // the scene up again, so a game with no uGUI text at all still paid both lookups up to
        // ten times in five seconds (measured, 2026-10-04); and a TMP text arriving alone was
        // never found, since TextMeshProUGUI.OnEnable does not call Graphic's (bench, static
        // prefab test). A type nobody announces keeps the per-cycle lookup — the safe answer
        // when its hook could not be placed. A scene change drops the caches, which forces a
        // lookup on its own.
        private static bool _appearanceHooked;
        private static bool _graphicAppeared;
        private static bool _cycleGraphicAppeared;
        private static Type _graphicType;
        // Types whose every instance announces itself (TranslatorPatches' OnEnable postfixes).
        private static readonly HashSet<Type> _announcedTypes = new HashSet<Type>();
        private static readonly HashSet<Type> _appeared = new HashSet<Type>();
        private static readonly HashSet<Type> _cycleAppeared = new HashSet<Type>();
        // The mod's own window announces nothing unless its texts are translated too: what the
        // last cycle knew, so turning that option on is itself an arrival.
        private static bool _ownUiTranslatedAtLastCycle;

        /// <summary>
        /// The OnEnable every instance of <paramref name="componentType"/> runs is hooked and calls
        /// <see cref="Appeared"/>: its lookup now waits for that. Whatever already exists is taken
        /// by the next cycle.
        /// </summary>
        internal static void AnnouncedBy(Type componentType)
        {
            if (componentType == null) return;
            _announcedTypes.Add(componentType);
            _appeared.Add(componentType);
        }

        /// <summary>A component of this registered type was just enabled: the next cycle looks it up.</summary>
        internal static void Appeared(Type componentType) => _appeared.Add(componentType);

        /// <summary>
        /// Only a type that DESCENDS from Graphic, and runs Graphic.OnEnable, is announced by the
        /// generic Graphic hook — the fallback for a Graphic-derived text with no hook of its own.
        /// TMP is excluded: its components override OnEnable without calling base. The generic
        /// frameworks that are no Graphic (NGUI's UILabel, SuperTextMesh…) keep the per-cycle lookup.
        /// </summary>
        private static bool AnnouncedByGraphic(RegisteredTextType type)
            => _graphicType != null && type.ComponentType != null && _graphicType.IsAssignableFrom(type.ComponentType)
               && type.ComponentType != TypeHelper.TMP_TextType;

        /// <summary>
        /// Whether this type's list must be asked of the engine again. <paramref name="outsideCycle"/>:
        /// asked by a forced refresh rather than by the cycle, so what appeared since the cycle began
        /// counts too.
        /// </summary>
        private static bool LooksUp(RegisteredTextType type, bool outsideCycle = false)
        {
            if (type.CachedComponents == null) return true;
            if (_announcedTypes.Contains(type.ComponentType))
                return _cycleAppeared.Contains(type.ComponentType) || (outsideCycle && _appeared.Contains(type.ComponentType));
            if (AnnouncedByGraphic(type)) return _cycleGraphicAppeared || (outsideCycle && _graphicAppeared);
            return true;
        }

        public static void Graphic_OnEnable_Postfix() { _graphicAppeared = true; GraphicsEnabled++; }

        /// <summary>
        /// How many uGUI graphics have been enabled so far — what makes a text that was inactive
        /// worth looking at again (RtlPresenter parks its waiting reflows until it moves). Only
        /// meaningful when <see cref="AppearanceHooked"/>.
        /// </summary>
        internal static int GraphicsEnabled;
        internal static bool AppearanceHooked => _appearanceHooked;

        public static int HookComponentAppearance(Action<MethodInfo, MethodInfo, MethodInfo> patcher)
        {
            try
            {
                // Graphic is reached through the types we already hold: both uGUI text families
                // derive from it (UI.Text directly, TMP through MaskableGraphic).
                Type graphic = null;
                for (var t = TypeHelper.UI_TextType ?? TypeHelper.TMP_TextType; t != null && graphic == null; t = t.BaseType)
                    if (t.Name == "Graphic") graphic = t;
                // ⚠ Public too, and it is not defensive: OnEnable is protected in Unity's own
                // source, but an IL2CPP interop proxy re-declares it PUBLIC. Asking for NonPublic
                // alone found nothing on every IL2CPP game, so the arrival hook silently fell back
                // to looking the whole scene up on every detection cycle — the one thing it exists
                // to avoid. Same flags as the font hook on the same method (PatchGraphicOnEnable),
                // which is why that one worked and this one did not.
                var onEnable = graphic?.GetMethod("OnEnable",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (onEnable == null)
                {
                    TranslatorCore.LogInfo("[Scanner] Graphic.OnEnable not found — component lookups stay per cycle");
                    return 0;
                }
                var postfix = typeof(TranslatorScanner).GetMethod(nameof(Graphic_OnEnable_Postfix),
                    BindingFlags.Static | BindingFlags.Public);
                patcher(onEnable, null, postfix);
                _graphicType = graphic;
                _appearanceHooked = true;
                _graphicAppeared = true;   // whatever is already there is taken by the first cycle
                TranslatorCore.LogInfo("[Scanner] Patched Graphic.OnEnable — components are discovered on arrival, not by lookup");
                return 1;
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] Graphic.OnEnable not patched ({ex.Message}) — component lookups stay per cycle");
                return 0;
            }
        }

        private static void StartIncrementalRefresh()
        {
            _refreshInProgress = true;
            _refreshTypeIndex = 0;
            _refreshNewTotal = 0;
            _refreshNeedsFilter = new List<RegisteredTextType>();
            // Without the Graphic hook, its fallback types look up every cycle, as they always did.
            _cycleGraphicAppeared = !_appearanceHooked || _graphicAppeared;
            _graphicAppeared = false;
            bool ownUiTranslated = TranslatorCore.ShouldTranslateOwnUI;
            if (ownUiTranslated != _ownUiTranslatedAtLastCycle)
            {
                _ownUiTranslatedAtLastCycle = ownUiTranslated;
                if (ownUiTranslated) _appeared.UnionWith(_announcedTypes);
            }
            _cycleAppeared.Clear();
            _cycleAppeared.UnionWith(_appeared);
            _appeared.Clear();
            _lateUpdateCacheDirty = true;
        }

        /// <summary>
        /// Continue the in-progress refresh cycle. Returns true when the cycle is complete.
        /// Stops yielding (returns false) when the per-frame budget is exhausted, leaving
        /// internal state pointing at the next unit of work.
        ///
        /// Phase 1 (per-type direct scans) is split type-by-type. Phase 2 (mutualized
        /// MonoBehaviourFilter) is also incremental: the FindAllObjectsOfType(Component)
        /// call itself is atomic (Unity API constraint, ~10-30ms one-shot), but the
        /// per-component filtering loop that follows it is yieldable in chunks.
        /// </summary>
        private static bool ContinueIncrementalRefresh(float budgetMs)
        {
            // Phase 1: per-type direct scans (incremental)
            while (_refreshTypeIndex < _registeredTypes.Count)
            {
                if (_scanFrameSw.Elapsed.TotalMilliseconds > budgetMs)
                {
                    return false; // budget consumed, resume next frame
                }

                var type = _registeredTypes[_refreshTypeIndex];
                // A known list stays valid until a component of its type announces itself (or the
                // scene changes, which nulls the cache) — see AnnouncedBy.
                if (LooksUp(type))
                    type.CachedComponents = RefreshTypeCacheDirect(type);
                _refreshNewTotal += type.CachedComponents?.Length ?? 0;

                if (!type.LoggedOnce && type.CachedComponents != null && type.CachedComponents.Length > 0)
                {
                    TranslatorCore.LogDebug($"Scan: Found {type.CachedComponents.Length} {type.Name} components");
                    type.LoggedOnce = true;
                }

                if (type.CachedComponents == null || type.CachedComponents.Length == 0)
                {
                    // 🔴 An EMPTY answer from the engine's own lookup IS the answer: on Mono,
                    // FindObjectsOfType/ByType, and on IL2CPP, Resources.FindObjectsOfTypeAll on
                    // the type itself, return every instance — subclasses and inactive objects
                    // included. The MonoBehaviourFilter is for a type the engine could NOT be
                    // asked about. Sending an empty type through it meant snapshotting EVERY
                    // component of the game and name-walking each one for a type that is not
                    // there — every detection cycle, without end. Measured twice: 2 s of every 5
                    // on a Mono UI Toolkit game (Timberborn, fixed for Mono only), then 40 ms per
                    // cycle and up to 340 ms on an IL2CPP game with no TMP (160 000 components),
                    // where the filter had never found anything in any log of the test games.
                    // ⚠ Final for this refresh only: the direct lookup is asked again next cycle,
                    // so a component of this type appearing later is found as before.
                    bool emptyIsFinal = type.EngineSaidNone;
                    if (emptyIsFinal)
                    {
                        // A real empty list, not null: consumers that share this cache (the
                        // font passes) can trust it instead of looking the scene up themselves.
                        type.CachedComponents = _noComponents;
                    }
                    else if (type.NeedsMonoBehaviourFilter)
                    {
                        _refreshNeedsFilter.Add(type);
                    }
                }

                _refreshTypeIndex++;
            }

            // Phase 2: mutualized MonoBehaviourFilter (incremental)
            if (_refreshNeedsFilter != null && _refreshNeedsFilter.Count > 0)
            {
                if (!_phase2InProgress)
                {
                    // BeginPhase2 contains an atomic FindAllObjectsOfType(Component) call
                    // (~10-30ms on big scenes, unyieldable). Yield first if we're already
                    // over budget so the spike lands on a frame with budget headroom.
                    if (_scanFrameSw.Elapsed.TotalMilliseconds > budgetMs)
                    {
                        return false;
                    }
                    if (!BeginPhase2(_refreshNeedsFilter))
                    {
                        // No components in scene or scan failed. Per-type states already
                        // set by BeginPhase2. Nothing more to do for Phase 2.
                        _refreshNeedsFilter.Clear();
                    }
                }

                if (_phase2InProgress)
                {
                    bool phase2Done = ContinuePhase2(budgetMs);
                    if (!phase2Done)
                    {
                        return false; // resume next frame from _phase2Index
                    }
                    EndPhase2();
                    _refreshNeedsFilter.Clear();
                }
            }

            // Cycle complete
            _lastTotalComponentCount = _refreshNewTotal;
            _refreshInProgress = false;
            return true;
        }

        /// <summary>
        /// Process a batch of components for a registered type.
        /// Returns true when the full array has been processed (cycle complete for this type).
        /// </summary>
        private static int _batchTypeStart;

        private static bool ProcessBatch(RegisteredTextType type, float budgetMs)
        {
            if (type.BatchIndex >= type.CachedComponents.Length)
                type.BatchIndex = 0;

            int endIndex = Math.Min(type.BatchIndex + BATCH_SIZE, type.CachedComponents.Length);

            for (int i = type.BatchIndex; i < endIndex; i++)
            {
                // 🔴 The budget is the frame's, not the type's. Checked only between types, a
                // 200-component lot ran to its end whatever the allowance: at 0.5 ms of budget it
                // cost 1.7 ms every frame — the "Batch" the probes showed at a quarter of a core.
                // Every 16 components is often enough to stay near the line and rare enough to
                // cost nothing.
                if ((i & 15) == 0 && i > type.BatchIndex && _scanFrameSw.Elapsed.TotalMilliseconds > budgetMs)
                {
                    type.BatchIndex = i;
                    return false;
                }

                var obj = type.CachedComponents[i];
                if (obj == null) continue;

                // For IL2CPP native scan results, need TryCast
                if (type.TryCastMethod != null && TranslatorCore.Adapter?.IsIL2CPP == true)
                {
                    // Check if already the right type
                    if (!type.ComponentType.IsInstanceOfType(obj))
                    {
                        var cast = TryCastToType(obj, type.TryCastMethod);
                        if (cast != null)
                        {
                            ProcessComponentForType(cast, type);
                        }
                        continue;
                    }
                }

                ProcessComponentForType(obj, type);
            }

            if (endIndex >= type.CachedComponents.Length)
            {
                type.BatchIndex = 0;
                return true;
            }
            else
            {
                type.BatchIndex = endIndex;
                return false;
            }
        }

        #endregion

        #region Type Registration

        /// <summary>
        /// Register built-in text types (TMP, UI.Text, TextMesh) and generic types from TranslatorPatches.
        /// Called on first Scan() invocation, after TypeHelper.Initialize() and InitializeIL2CPP().
        /// </summary>
        private static void RegisterBuiltInTypes()
        {
            _typesRegistered = true;

            // Ensure IL2CPP is initialized for IL2CPP runtimes
            if (TranslatorCore.Adapter?.IsIL2CPP == true && !il2cppMethodsInitialized)
                InitializeIL2CPP();

            var pubInst = BindingFlags.Public | BindingFlags.Instance;

            // TMP_Text (base type) — FindAllObjectsOfType returns all subtypes
            // (TextMeshProUGUI, TextMeshPro) via polymorphism. No need to register them separately.
            // Subtypes are already covered by Harmony patches for real-time text interception.
            if (TypeHelper.TMP_TextType != null)
            {
                RegisterType(new RegisteredTextType
                {
                    Name = TypeHelper.TMP_TextType.Name,
                    Category = "TMP",
                    ComponentType = TypeHelper.TMP_TextType,
                    TextProp = TypeHelper.TMP_TextProp,
                    FontProp = TypeHelper.TMP_FontProp,
                    FontSizeProp = TypeHelper.TMP_FontSizeProp,
                    ColorProp = TypeHelper.TMP_TextType.GetProperty("color", pubInst),
                    FontTypeName = "TMP",
                    NeedsForceMeshUpdate = true,
                    NeedsSetAllDirty = false
                });
            }

            // UI.Text
            if (TypeHelper.UI_TextType != null)
            {
                RegisterType(new RegisteredTextType
                {
                    Name = "UI.Text",
                    Category = "Unity",
                    ComponentType = TypeHelper.UI_TextType,
                    TextProp = TypeHelper.UI_TextProp,
                    FontProp = TypeHelper.UI_FontProp,
                    FontSizeProp = TypeHelper.UI_FontSizeProp,
                    ColorProp = TypeHelper.UI_TextType.GetProperty("color", pubInst),
                    FontTypeName = "Unity",
                    NeedsForceMeshUpdate = false,
                    NeedsSetAllDirty = true
                });
            }

            // TextMesh (legacy 3D text): scanned like UI.Text. Its setter hook sees only the texts the
            // game's CODE writes; a text written in the scene by its author is never set at run time,
            // and was translated on no game (2026-10-01). And where IL2CPP stripped the setter —
            // no game code calls it — the hook cannot be placed at all, so the scanner is the only
            // way in; its writes go through the interop's own body of the setter.
            if (TypeHelper.TextMeshType != null && TypeHelper.TextMesh_TextProp != null)
            {
                RegisterType(new RegisteredTextType
                {
                    Name = "TextMesh",
                    Category = "TextMesh",
                    ComponentType = TypeHelper.TextMeshType,
                    TextProp = TypeHelper.TextMesh_TextProp,
                    FontProp = TypeHelper.TextMesh_FontProp,
                    FontSizeProp = TypeHelper.TextMeshType.GetProperty("fontSize", pubInst),
                    ColorProp = TypeHelper.TextMeshType.GetProperty("color", pubInst),
                    FontTypeName = "TextMesh",
                    NeedsForceMeshUpdate = false,
                    NeedsSetAllDirty = false
                });
            }

            // Alternate TMP (TMProOld) is NOT registered for scanning: covered by its Harmony
            // patch (AlternateTMP_SetText_Prefix).

            // Register generic types already detected by TranslatorPatches (NGUI, etc.)
            // These have no Harmony coverage and need scanner discovery.
            foreach (var genericType in TranslatorPatches.GenericTextTypes)
            {
                RegisterType(genericType);
            }

            // tk2dTextMesh under IL2CPP: its setter is small and non-virtual, so the C++ compiler
            // copies it into the game's callers and the setter hook never sees a write (seen in a
            // disassembled build, 2026-10-01 — the same as NGUI's UILabel). Its getter is not hooked
            // there either (TranslatorPatches.FieldGettersPatchable). The scanner reads it and writes
            // the translation back through the setter, which IS hooked when called (by reflection).
            // On Mono both hooks cover it.
            if (TranslatorCore.Adapter?.IsIL2CPP == true && TranslatorPatches.Tk2dType != null)
            {
                var tk2d = TranslatorPatches.Tk2dType;
                var textProp = tk2d.GetProperty("text", pubInst);
                if (textProp != null && textProp.CanRead && textProp.CanWrite)
                    RegisterType(new RegisteredTextType
                    {
                        Name = "tk2dTextMesh",
                        Category = "tk2d",
                        ComponentType = tk2d,
                        TextProp = textProp,
                        FontProp = tk2d.GetProperty("font", pubInst),
                        ColorProp = tk2d.GetProperty("color", pubInst),
                        FontTypeName = "tk2d",
                        NeedsForceMeshUpdate = false,
                        NeedsSetAllDirty = false
                    });
            }

            TranslatorCore.LogDebug($"[Scanner] Registered {_registeredTypes.Count} text component types");
        }

        /// <summary>
        /// Find a type by full name across all loaded assemblies.
        /// Handles IL2CPP prefixed names (e.g., Il2CppTMPro.TextMeshProUGUI).
        /// </summary>
        private static Type FindType(string fullName)
        {
            // Extract class name for IL2CPP prefix search
            string className = fullName.Contains(".") ? fullName.Substring(fullName.LastIndexOf('.') + 1) : fullName;

            var exact = AssemblyTypes.Find(fullName);
            if (exact != null) return exact;

            // On IL2CPP, types may have Il2Cpp prefix on namespace
            // e.g., TMPro.TextMeshProUGUI -> Il2CppTMPro.TextMeshProUGUI
            if (fullName.Contains("."))
            {
                var prefixed = AssemblyTypes.Find("Il2Cpp" + fullName);
                if (prefixed != null) return prefixed;
            }

            // Last resort: scan all types by class name (handles any namespace prefix)
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                foreach (var type in AssemblyTypes.Of(asm))
                {
                    if (type.Name == className && !type.IsAbstract)
                        return type;
                }
            }
            return null;
        }

        #endregion

        #region Cache Refresh

        /// <summary>
        /// Refresh the component cache for a registered type.
        /// Tries multiple strategies and merges results by instance ID to avoid duplicates.
        /// </summary>
        /// <summary>
        /// Full refresh including MonoBehaviourFilter. Used by ForceRefreshCache() only.
        /// Normal scan path uses RefreshAllCaches() which mutualizes MonoBehaviourFilter.
        /// </summary>
        private static UnityEngine.Object[] RefreshTypeCache(RegisteredTextType type)
        {
            var result = RefreshTypeCacheDirect(type);
            if (result != null && result.Length > 0)
                return result;

            // Fallback to MonoBehaviourFilter for this single type — not when the engine itself
            // already said there is none (same rule as the incremental refresh, Phase 2). That
            // answer is a real empty list, as the cycle records it: null would make the next
            // forced refresh ask the engine again.
            if (type.EngineSaidNone) return _noComponents;
            if (type.MonoBehaviourFilterState != StrategyState.Failed)
            {
                var seenIds = new HashSet<int>();
                var results = new List<UnityEngine.Object>();
                TryAddFromMonoBehaviourFilter(type, results, seenIds);
                type.MonoBehaviourFilterState = results.Count > 0 ? StrategyState.Works : StrategyState.Empty;
                if (results.Count > 0) return results.ToArray();
            }

            return null;
        }

        /// <summary>
        /// Refresh cache using direct strategies only (1: IL2CPP native, 2: TypeHelper, 3: Static lists).
        /// Does NOT use MonoBehaviourFilter — that's handled by RefreshViaMonoBehaviourFilterShared.
        /// Tracks per-strategy state: Works/Empty/Failed to skip known-bad strategies.
        /// PERF: When a strategy is known-Works, assigns the FindAllObjectsOfType result directly
        /// without wrapper allocations (no HashSet, no List, no ToArray).
        /// </summary>
        // Which types the refresh looks up, what it finds and what each lookup costs — the facts
        // needed to make discovery event-driven where it pays. Once per type and count found (debug
        // only): a type whose lookup finds a new number of objects says it again, never a count.
        private static void NoteLookup(RegisteredTextType type, UnityEngine.Object[] found, long started)
        {
            if (started == 0L || !TranslatorCore.DebugMode
                || !DiagnosticOnce.First("Scanner.lookup", type.Name + "\u0001" + (found?.Length ?? 0))) return;
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            TranslatorCore.LogDebug($"[Scanner] lookup {type.Name}: {found?.Length ?? 0} found in {ms:F1} ms");
        }

        private static UnityEngine.Object[] RefreshTypeCacheDirect(RegisteredTextType type)
        {
            type.EngineSaidNone = false;

            // FAST PATH: known-working strategy → direct assignment, zero allocations
            if (type.TypeHelperState == StrategyState.Works)
            {
                long tFind = Perf.Start();
                var found = TypeHelper.FindAllObjectsOfType(type.ComponentType);
                Perf.Stop(Perf.ScanFind, tFind);
                NoteLookup(type, found, tFind);
                if (found != null && found.Length > 0) return found;
                type.TypeHelperState = StrategyState.Empty;
            }
            else if (type.IL2CPPNativeState == StrategyState.Works)
            {
                // The runtime's own search, which may stop answering: dropped and said, as in the
                // discovery path below, rather than failing again on every refresh.
                try
                {
                    var found = FindAllComponentsIL2CPPCached(type.IL2CPPType);
                    if (found != null && found.Length > 0) return found;
                    type.IL2CPPNativeState = StrategyState.Empty;
                }
                catch (Exception ex)
                {
                    type.IL2CPPNativeState = StrategyState.Failed;
                    Faults.Say("Scanner.FindComponents IL2CPP native", ex, $"{type.Name}: this way of finding it is dropped");
                }
            }
            else if (type.StaticListsState == StrategyState.Works)
            {
                var seenIds = new HashSet<int>();
                var results = new List<UnityEngine.Object>();
                TryAddFromStaticLists(type, results, seenIds);
                if (results.Count > 0) return results.ToArray();
                type.StaticListsState = StrategyState.Empty;
            }

            // DISCOVERY PATH: first run or winner stopped working
            // Try all non-Failed strategies in order

            // Strategy 1: IL2CPP native
            if (type.IL2CPPNativeState != StrategyState.Failed)
            {
                try
                {
                    if (il2cppScanAvailable && type.IL2CPPType != null)
                    {
                        var found = FindAllComponentsIL2CPPCached(type.IL2CPPType);
                        if (found != null && found.Length > 0)
                        {
                            type.IL2CPPNativeState = StrategyState.Works;
                            return found;
                        }
                        // Resources.FindObjectsOfTypeAll on the type itself: the engine's whole answer.
                        type.EngineSaidNone = true;
                    }
                    type.IL2CPPNativeState = StrategyState.Empty;
                }
                // Given up for the session — and said, since it is the first thing to know when a
                // game's texts are not found.
                catch (Exception ex)
                {
                    type.IL2CPPNativeState = StrategyState.Failed;
                    Faults.Say("Scanner.FindComponents IL2CPP native", ex, $"{type.Name}: this way of finding it is dropped");
                }
            }

            // Strategy 2: TypeHelper
            if (type.TypeHelperState != StrategyState.Failed)
            {
                try
                {
                    long tFind = Perf.Start();
                    var found = TypeHelper.FindAllObjectsOfType(type.ComponentType);
                    Perf.Stop(Perf.ScanFind, tFind);
                    NoteLookup(type, found, tFind);
                    if (found != null && found.Length > 0)
                    {
                        type.TypeHelperState = StrategyState.Works;
                        return found;
                    }
                    if (TypeHelper.AsksEngineForAll(type.ComponentType)) type.EngineSaidNone = true;
                    type.TypeHelperState = StrategyState.Empty;
                }
                catch (Exception ex)
                {
                    type.TypeHelperState = StrategyState.Failed;
                    Faults.Say("Scanner.FindComponents TypeHelper", ex, $"{type.Name}: this way of finding it is dropped");
                }
            }

            // Strategy 3: Static lists
            if (type.StaticListsState != StrategyState.Failed)
            {
                try
                {
                    var seenIds = new HashSet<int>();
                    var results = new List<UnityEngine.Object>();
                    TryAddFromStaticLists(type, results, seenIds);
                    if (results.Count > 0)
                    {
                        type.StaticListsState = StrategyState.Works;
                        return results.ToArray();
                    }
                    type.StaticListsState = StrategyState.Empty;
                }
                catch (Exception ex)
                {
                    type.StaticListsState = StrategyState.Failed;
                    Faults.Say("Scanner.FindComponents static lists", ex, $"{type.Name}: this way of finding it is dropped");
                }
            }

            return null;
        }

        /// <summary>
        /// Begin an incremental MonoBehaviourFilter scan: take the snapshot of all scene
        /// components (atomic Unity API call) and prepare per-type accumulator state.
        ///
        /// Returns true if Phase 2 was started; false if the scan failed or returned 0
        /// components (in which case per-type states have already been set to Failed/Empty
        /// and the caller should skip ContinuePhase2 / EndPhase2).
        ///
        /// On success, Phase 2 state lives in the static _phase2* fields and must be
        /// driven to completion via ContinuePhase2 + EndPhase2 (or cleared via
        /// ResetPhase2State on scene change / force refresh).
        /// </summary>
        private static bool BeginPhase2(List<RegisteredTextType> types)
        {
            UnityEngine.Object[] allComponents = null;
            try
            {
                allComponents = TypeHelper.FindAllObjectsOfType(typeof(Component));
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] MonoBehaviourFilter shared scan failed: {ex.Message}");
                foreach (var type in types)
                    type.MonoBehaviourFilterState = StrategyState.Failed;
                return false;
            }

            if (allComponents == null || allComponents.Length == 0)
            {
                foreach (var type in types)
                    type.MonoBehaviourFilterState = StrategyState.Empty;
                return false;
            }

            _phase2Components = allComponents;
            _phase2Index = 0;
            // Snapshot the type list — _refreshNeedsFilter may be cleared by the caller
            // before ContinuePhase2 finishes, so we keep our own copy.
            _phase2Types = new List<RegisteredTextType>(types);
            _phase2Results = new Dictionary<RegisteredTextType, List<UnityEngine.Object>>();
            _phase2SeenIds = new Dictionary<RegisteredTextType, HashSet<int>>();

            foreach (var type in _phase2Types)
            {
                _phase2Results[type] = new List<UnityEngine.Object>();
                var seen = new HashSet<int>();
                // Pre-populate seenIds from any partial cache from Phase 1 so a component
                // already discovered there isn't duplicated when we merge results.
                if (type.CachedComponents != null)
                {
                    foreach (var obj in type.CachedComponents)
                    {
                        if (obj != null) seen.Add(ObjectNumbers.Of(obj));
                    }
                }
                _phase2SeenIds[type] = seen;
            }

            _phase2InProgress = true;
            return true;
        }

        /// <summary>
        /// Iterate the cached scene components in chunks, distributing each component to
        /// matching types. Returns true when the entire array has been processed; false
        /// when the per-frame budget is consumed (caller resumes next frame from
        /// _phase2Index).
        /// </summary>
        private static bool ContinuePhase2(float budgetMs)
        {
            int len = _phase2Components.Length;
            int typeCount = _phase2Types.Count;
            while (_phase2Index < len)
            {
                int chunkEnd = Math.Min(_phase2Index + PHASE2_BUDGET_CHECK_INTERVAL, len);
                for (; _phase2Index < chunkEnd; _phase2Index++)
                {
                    var obj = _phase2Components[_phase2Index];
                    if (obj == null) continue;

                    // Cache the per-component reflection type lazily — only computed once
                    // even when multiple types fall through to the name-walk path.
                    Type objType = null;

                    for (int t = 0; t < typeCount; t++)
                    {
                        var type = _phase2Types[t];
                        bool matches = false;

                        // IsInstanceOfType first (works on Mono). It answers false, it never throws.
                        matches = type.ComponentType.IsInstanceOfType(obj);

                        // Fallback: match by type name (handles IL2CPP proxy types where
                        // IsInstanceOfType doesn't recognize the runtime proxy).
                        if (!matches)
                        {
                            if (objType == null) objType = obj.GetType();
                            string targetName = type.ComponentType.Name;
                            if (targetName.StartsWith("Il2Cpp")) targetName = targetName.Substring(6);

                            var current = objType;
                            while (current != null)
                            {
                                string name = current.Name;
                                if (name.StartsWith("Il2Cpp")) name = name.Substring(6);
                                if (name == targetName) { matches = true; break; }
                                current = current.BaseType;
                            }
                        }

                        if (matches)
                        {
                            int id = ObjectNumbers.Of(obj);
                            if (_phase2SeenIds[type].Add(id))
                                _phase2Results[type].Add(obj);
                        }
                    }
                }

                // Budget check between chunks. Worst-case overshoot is one chunk
                // (PHASE2_BUDGET_CHECK_INTERVAL components × per-component cost).
                if (_phase2Index < len && _scanFrameSw.Elapsed.TotalMilliseconds > budgetMs)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Apply the accumulated Phase 2 results to each type's CachedComponents and
        /// clear all Phase 2 state. Must be called only after ContinuePhase2 returns true.
        /// </summary>
        private static void EndPhase2()
        {
            foreach (var type in _phase2Types)
            {
                var results = _phase2Results[type];
                if (results.Count > 0)
                {
                    // Merge with any existing cache from Phase 1
                    if (type.CachedComponents != null && type.CachedComponents.Length > 0)
                    {
                        var merged = new List<UnityEngine.Object>(type.CachedComponents);
                        merged.AddRange(results);
                        type.CachedComponents = merged.ToArray();
                    }
                    else
                    {
                        type.CachedComponents = results.ToArray();
                    }

                    type.MonoBehaviourFilterState = StrategyState.Works;

                    if (!type.LoggedOnce)
                    {
                        TranslatorCore.LogDebug($"Scan: Found {results.Count} {type.Name} via MonoBehaviourFilter (shared scan)");
                        type.LoggedOnce = true;
                    }
                }
                else
                {
                    type.MonoBehaviourFilterState = StrategyState.Empty;
                }
            }

            ResetPhase2State();
        }

        /// <summary>
        /// Drop all Phase 2 in-progress state. Called by EndPhase2 (normal completion),
        /// OnSceneChange, and ForceRefreshCache (where stale references to old-scene
        /// components must not survive into the new cycle).
        /// </summary>
        private static void ResetPhase2State()
        {
            _phase2InProgress = false;
            _phase2Components = null;
            _phase2Index = 0;
            _phase2Types = null;
            _phase2Results = null;
            _phase2SeenIds = null;
        }

        /// <summary>
        /// Strategy 3: Static list fields (NGUI mList, etc.).
        /// Throws on fundamental failure (marks strategy as Failed).
        /// </summary>
        private static void TryAddFromStaticLists(RegisteredTextType type, List<UnityEngine.Object> results, HashSet<int> seenIds)
        {
            var componentType = type.ComponentType;
            var staticFields = componentType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            string[] listFieldNames = { "mList", "sList", "s_Instances", "instances", "allInstances", "s_list" };

            foreach (var field in staticFields)
            {
                var fieldType = field.FieldType;
                if (fieldType == null) continue;

                bool nameMatch = false;
                foreach (var knownName in listFieldNames)
                {
                    if (string.Equals(field.Name, knownName, StringComparison.OrdinalIgnoreCase))
                    {
                        nameMatch = true;
                        break;
                    }
                }

                if (!nameMatch)
                {
                    string ftName = fieldType.Name ?? "";
                    if (!ftName.Contains("List") && !ftName.Contains("Array") &&
                        !ftName.Contains("Collection") && !ftName.Contains("HashSet"))
                        continue;
                }

                // A static of an open generic type has no value to read: recognised, not caught.
                if (field.DeclaringType != null && field.DeclaringType.ContainsGenericParameters) continue;

                // Reading the static runs the game's static constructor if it has not run yet,
                // which may throw anything: said, and this field skipped.
                object listObj = null;
                try { listObj = field.GetValue(null); }
                catch (Exception ex)
                {
                    Faults.Say("Scanner.TryAddFromStaticLists", ex, $"{componentType.Name}.{field.Name} not read");
                    continue;
                }
                if (listObj == null) continue;

                var items = ExtractObjectsFromList(listObj, componentType);
                if (items == null) continue;

                foreach (var obj in items)
                {
                    if (obj == null) continue;
                    int id = ObjectNumbers.Of(obj);
                    if (seenIds.Add(id))
                        results.Add(obj);
                }
            }
        }

        private static void TryAddFromMonoBehaviourFilter(RegisteredTextType type, List<UnityEngine.Object> results, HashSet<int> seenIds)
        {
            try
            {
                // On IL2CPP, IsInstanceOfType may fail for proxy types.
                // Use type name matching as fallback: check if the runtime type name
                // matches or inherits from the target type name.
                string targetName = type.ComponentType.Name;
                // Strip Il2Cpp prefix for matching
                if (targetName.StartsWith("Il2Cpp")) targetName = targetName.Substring(6);

                var allComponents = TypeHelper.FindAllObjectsOfType(typeof(Component));
                if (allComponents == null) return;

                foreach (var obj in allComponents)
                {
                    if (obj == null) continue;

                    // Try IsInstanceOfType first (works on Mono)
                    if (type.ComponentType.IsInstanceOfType(obj))
                    {
                        int id = ObjectNumbers.Of(obj);
                        if (seenIds.Add(id))
                            results.Add(obj);
                        continue;
                    }

                    // Fallback: match by type name (handles IL2CPP proxy types)
                    var objType = obj.GetType();
                    var current = objType;
                    while (current != null)
                    {
                        string name = current.Name;
                        if (name.StartsWith("Il2Cpp")) name = name.Substring(6);
                        if (name == targetName)
                        {
                            int id = ObjectNumbers.Of(obj);
                            if (seenIds.Add(id))
                                results.Add(obj);
                            break;
                        }
                        current = current.BaseType;
                    }
                }
            }
            // A walk over every component of the scene, run by the refresh: a failure here skips
            // this type for this refresh, and is said.
            catch (Exception ex) { Faults.Say("Scanner.TryAddFromMonoBehaviourFilter", ex, $"{type.ComponentType.Name} not found this refresh"); }
        }

        /// <summary>
        /// Extract UnityEngine.Object instances from a list/collection object.
        /// Handles BetterList (NGUI), List, arrays, etc.
        /// </summary>
        private static UnityEngine.Object[] ExtractObjectsFromList(object listObj, Type expectedType)
        {
            try
            {
                var results = new List<UnityEngine.Object>();

                // Try 'buffer' field + 'size' field (BetterList pattern from NGUI)
                var bufferField = listObj.GetType().GetField("buffer", BindingFlags.Public | BindingFlags.Instance);
                var sizeField = listObj.GetType().GetField("size", BindingFlags.Public | BindingFlags.Instance);
                if (bufferField != null && sizeField != null)
                {
                    var buffer = bufferField.GetValue(listObj);
                    var size = sizeField.GetValue(listObj);
                    if (buffer is System.Collections.IEnumerable enumerable && size is int count)
                    {
                        int idx = 0;
                        foreach (var item in enumerable)
                        {
                            if (idx >= count) break;
                            if (item is UnityEngine.Object uobj)
                                results.Add(uobj);
                            idx++;
                        }
                        if (results.Count > 0) return results.ToArray();
                    }
                }

                // Try IEnumerable directly (List<T>, etc.)
                if (listObj is System.Collections.IEnumerable directEnum)
                {
                    foreach (var item in directEnum)
                    {
                        if (item is UnityEngine.Object uobj)
                            results.Add(uobj);
                    }
                    if (results.Count > 0) return results.ToArray();
                }

                // Try Count + Item indexer pattern
                var countProp = listObj.GetType().GetProperty("Count");
                var itemProp = listObj.GetType().GetProperty("Item");
                if (countProp != null && itemProp != null)
                {
                    int count2 = (int)countProp.GetValue(listObj, null);
                    for (int i = 0; i < count2; i++)
                    {
                        var item = itemProp.GetValue(listObj, new object[] { i });
                        if (item is UnityEngine.Object uobj)
                            results.Add(uobj);
                    }
                    if (results.Count > 0) return results.ToArray();
                }
            }
            // The game's own collection, read through its own code (an indexer, an enumerator it
            // may be changing while we read): said, and nothing taken from it this time.
            catch (Exception ex) { Faults.Say("Scanner.ExtractObjectsFromList", ex, $"{listObj.GetType().Name} of {expectedType.Name}"); }

            return null;
        }

        #endregion

        #region Component Processing

        /// <summary>
        /// Get text from a component using the appropriate method for its type.
        /// Built-in types use TypeHelper (handles IL2CPP casting); generic types use direct property access.
        /// </summary>
        private static string GetTextForType(object component, RegisteredTextType type)
        {
            if (type.Category == "TMP" || type.Category == "Unity" || type.Category == "TextMesh")
                return TypeHelper.GetText(component);
            // Generic types use direct property access
            return type.TextProp?.GetValue(component, null) as string;
        }

        /// <summary>Public wrapper for GetTextForType (used by Find by Value).</summary>
        public static string GetTextForTypePublic(object component, RegisteredTextType type)
            => GetTextForType(component, type);

        /// <summary>
        /// Set text on a component using the appropriate method for its type.
        /// </summary>
        private static void SetTextForType(object component, RegisteredTextType type, string text)
        {
            if (type.Category == "TMP" || type.Category == "Unity" || type.Category == "TextMesh")
            {
                // A TextMesh's setter runs no game code: one that throws is one IL2CPP stripped and
                // the interop could not restore — it will throw for every TextMesh, at every pass
                // (the text stays the source, so the component is taken up again). Said once; the
                // components are still seen (texts-seen.json), never written.
                if (!TypeHelper.SetText(component, text) && type.Category == "TextMesh" && !type.WriteRefused)
                {
                    type.WriteRefused = true;
                    TranslatorCore.LogWarning("[Scanner] TextMesh: this game cannot write a TextMesh's text (its setter is missing from the game) — its 3D texts stay untranslated");
                }
            }
            else
                type.TextProp?.SetValue(component, text, null);
        }

        /// <summary>
        /// Get font name from a component, using TypeHelper for built-in types.
        /// </summary>
        private static string GetFontNameForType(object component, RegisteredTextType type)
        {
            if (type.Category == "TMP" || type.Category == "Unity" || type.Category == "TextMesh")
                return TypeHelper.GetFontName(component);

            // Generic types: use font property directly
            if (type.FontProp == null) return null;
            // The getter of a game's own text component: its code, which may throw.
            try
            {
                var fontObj = type.FontProp.GetValue(component, null);
                if (fontObj is UnityEngine.Object uobj && !string.IsNullOrEmpty(uobj.name))
                    return uobj.name;
            }
            catch (Exception ex) { Faults.Say("Scanner.GetFontNameForType", ex, $"{type.Name}.{type.FontProp.Name}"); }
            return null;
        }

        /// <summary>
        /// Process a single component for a registered text type.
        /// </summary>
        private static void ProcessComponentForType(object component, RegisteredTextType type)
        {
            // 🔴 The batch phase was measured as a whole and nothing inside it was — 861 ms of
            // batch per 5 s window on a real game, 3 959 ms at worst, single frames at 3.6 s, and
            // no counter able to say whether that is one component or a thousand. This says which,
            // and names the worst one rather than only timing it.
            long tProcess = Perf.Start();
            try
            {
                ProcessOneComponent(component, type);
            }
            finally
            {
                Perf.StopProcessed(tProcess, component);
            }
        }

        /// <summary>
        /// Record a system this game shows (texts-seen.json) — never from our own window, which
        /// reaches the scan when the mod interface is translated. The hierarchy is only asked when
        /// the system is new: a few times per game.
        /// </summary>
        private static void NoteShown(Component comp, Common.TextSystem system)
        {
            if (Engine.TextsSeen.Has(system) || TranslatorCore.IsOwnUI(comp)) return;
            Engine.TextsSeen.Note(system);
        }

        private static void ProcessOneComponent(object component, RegisteredTextType type)
        {
            try
            {
                var comp = component as Component;
                if (comp == null) return;

                int instanceId = ObjectNumbers.Of(comp);

                // Per-cycle dedup: skip if already processed through another overlapping type
                // (e.g. TMP_Text scan includes TextMeshProUGUI components)
                if (!_processedThisCycle.Add(instanceId))
                    return;

                // ...of which: everything asked BEFORE the text is even read — is this ours, does
                // its font take translation, is it somebody's typing. Each walks a hierarchy or a
                // map, and each runs on every component of every pass.
                long tGate = Perf.Start();
                try
                {
                    // Skip if own UI and should not be translated
                    if (TranslatorCore.ShouldSkipTranslation(comp))
                        return;

                    // A prefab the engine's lookup returned beside the scene (TypeHelper.IsInScene).
                    if (!TypeHelper.IsInScene(comp))
                        return;

                    // Skip if translation disabled for this font
                    string fontName = GetFontNameForType(component, type);
                    if (!string.IsNullOrEmpty(fontName) && !FontManager.IsTranslationEnabled(fontName))
                        return;
                }
                finally { Perf.Stop(Perf.ScanGate, tGate); }

                // Skip if already identified as InputField user text
                if (inputFieldTextIds.Contains(instanceId))
                    return;

                // First-time check: is this the textComponent of an InputField? The CACHED
                // question the setter prefix asks — the uncached one walked the parent chain of
                // every component on every pass, for an answer that is stable ("no InputField
                // ancestor") for nearly all of them.
                long tInput = Perf.Start();
                bool inputText;
                try { inputText = type.Category != "TextMesh" && TranslatorPatches.IsInputFieldTextComponentCached(component); }
                finally { Perf.Stop(Perf.ScanInput, tInput); }
                if (inputText)
                {
                    // What this game shows (texts-seen.json): an input field, here as surely as
                    // when the player types into it.
                    if (type.Category == "TMP") NoteShown(comp, Common.TextSystem.InputTmp);
                    else if (type.Category == "Unity") NoteShown(comp, Common.TextSystem.InputUiText);
                    inputFieldTextIds.Add(instanceId);
                    TranslatorCore.LogDebug($"[Scanner] Excluded InputField textComponent: {comp.gameObject.name}");
                    return;
                }

                // ...of which: reading the text. On IL2CPP this crosses into the runtime for every
                // component of every pass, so it is the first suspect whenever the batch stalls.
                long tText = Perf.Start();
                string currentText;
                try { currentText = GetTextForType(component, type); }
                finally { Perf.Stop(Perf.ScanText, tText); }

                if (string.IsNullOrEmpty(currentText) || currentText.Length < 2) return;

                // What this game shows (texts-seen.json) — the texts the scanner finds without
                // any setter firing: static labels, scenes loaded with their words in place.
                long tSeen = Perf.Start();
                try
                {
                    if (type.Category == "TMP") NoteShown(comp, Common.TextSystem.Tmp);
                    else if (type.Category == "Unity") NoteShown(comp, Common.TextSystem.UiText);
                    else if (type.Category == "TextMesh") NoteShown(comp, Common.TextSystem.TextMesh);
                    else Engine.TextsSeen.NoteGeneric(type.ComponentType?.Name);
                }
                finally { Perf.Stop(Perf.ScanSeen, tSeen); }

                if (type.WriteRefused) return;

                // Skip mirrors of the user's typed input (game echoing the typed value
                // into a display text). Transient skip — NOT a permanent exclusion:
                // the same component may show normal game text later.
                tInput = Perf.Start();
                bool mirror;
                try { mirror = TranslatorPatches.IsUserInputMirror(component, currentText); }
                finally { Perf.Stop(Perf.ScanInput, tInput); }
                if (mirror)
                    return;

                int textHash = currentText.GetHashCode();

                // 🔴 **Where a text is lost between being SEEN and being SENT.** On one game the
                // mod replaces a tooltip's text without trouble when it already knows it, and a
                // new one is almost never queued — so the component IS reached, and the loss is
                // one of the four decisions below. Nothing said which.
                //
                // ⚠ Bounded per component like the setter probe, and for the same reason: a
                // session-wide budget is spent long before anybody reaches the thing being looked
                // at.
                bool watching = TranslatorCore.DebugMode && ScanProbe.Wants(instanceId);

                // Quick skip: already processed with same text
                if (processedTextHashes.TryGetValue(instanceId, out int lastHash) && lastHash == textHash)
                {
                    if (watching) ScanProbe.Say(instanceId, "SAME-HASH", currentText);
                    return;
                }

                // The fonts its <font> tags switch to, as the setter prefix notes them: a text
                // found in place never went through a setter.
                if (type.Category == "TMP") FontManager.NoteFontTags(currentText, instanceId);

                // Check if text changed since last seen
                tSeen = Perf.Start();
                bool seen;
                try { seen = TranslatorCore.HasSeenText(instanceId, currentText, out _); }
                finally { Perf.Stop(Perf.ScanSeen, tSeen); }
                if (seen)
                {
                    if (watching) ScanProbe.Say(instanceId, "ALREADY-SEEN", currentText);
                    processedTextHashes[instanceId] = textHash;
                    return;
                }

                if (watching) ScanProbe.Say(instanceId, "REACHES-TRANSLATE", currentText);

                // Check if own UI (use UI-specific prompt)
                tSeen = Perf.Start();
                bool isOwnUI;
                try { isOwnUI = TranslatorCore.IsOwnUITranslatable(comp); }
                finally { Perf.Stop(Perf.ScanSeen, tSeen); }

                // ...of which: looking this text up and, when it is not known, putting it in the
                // queue. It normalises, hashes, consults the caches and the patterns.
                long tTranslate = Perf.Start();
                string translated;
                try { translated = TranslatorCore.TranslateTextWithTracking(currentText, comp, isOwnUI); }
                finally { Perf.Stop(Perf.ScanTranslate, tTranslate); }

                // ...and of which: writing onto the component and making the engine redraw it.
                // A mesh rebuild is the one thing here that can cost a whole frame on its own.
                long tApply = Perf.Start();
                try
                {
                    if (translated != currentText)
                    {
                        SetTextForType(component, type, translated);

                        // Force refresh based on type flags
                        if (type.NeedsForceMeshUpdate)
                            TypeHelper.ForceMeshUpdate(component);
                        else if (type.NeedsSetAllDirty)
                            TypeHelper.SetAllDirty(component);

                        TranslatorCore.UpdateSeenText(instanceId, translated);
                        processedTextHashes[instanceId] = translated.GetHashCode();
                    }
                    else
                    {
                        // Text unchanged (key==value) but the component might still need
                        // font replacement. Trigger SetText to fire the Harmony prefix
                        // which handles font clone/fallback application.
                        if (TranslatorCore.HasCachedTranslation(currentText))
                        {
                            SetTextForType(component, type, currentText);
                            if (type.NeedsForceMeshUpdate)
                                TypeHelper.ForceMeshUpdate(component);
                            else if (type.NeedsSetAllDirty)
                                TypeHelper.SetAllDirty(component);
                        }

                        // 🔴 Written off as handled only when nothing more is coming. This branch is
                        // reached for two opposite reasons — the text needed nothing (its own
                        // translation, a capture, a refusal), and the text was just QUEUED and has
                        // no answer yet — and marking both cost the second one for the rest of the
                        // scene: the next round answers SAME-HASH and this component is never looked
                        // at again. See TranslatorCore.StillOwed: the queue is not a durable store,
                        // this is.
                        if (!TranslatorCore.StillOwed(currentText))
                        {
                            TranslatorCore.UpdateSeenText(instanceId, currentText);
                            processedTextHashes[instanceId] = textHash;

                            // 🔴 **Its font, its rule and its size, though nothing is written**
                            // (user, 2026-10-22: a rule on a letter's « . . . » was not there after a
                            // restart, and was once changed and applied again). A text with nothing
                            // to translate and no translation in the file fires no setter above, and
                            // the setter is what takes the font's Size, its rules and its lines; the
                            // scene pass takes them only for a font with a replacement. So such a
                            // text sat at the game's size until an Apply walked it. The door the
                            // Apply uses, once — this branch is not reached again for this text.
                            if (!TranslatorCore.HasCachedTranslation(currentText))
                                TranslatorPatches.ApplyFontRulesInPlace(instanceId, component);
                        }
                    }
                }
                finally { Perf.Stop(Perf.ScanApply, tApply); }
            }
            // One component of the game — its setter, its mesh, and the router deciding about its
            // text: one that fails must not stop the others, and must be said. This used to be a
            // `catch { }`, behind which every error the router raised here disappeared.
            catch (Exception ex) { Faults.Say("Scanner.ProcessOneComponent", ex, type.Name); }
        }

        #endregion

        #region ForceRefreshAllText

        /// <summary>
        /// Restore all displayed text to their original (pre-translation) values.
        /// Call this before reloading translations from a different JSON, so the scanner
        /// doesn't see stale translated text and try to re-translate it via AI.
        /// </summary>
        public static void RestoreAllOriginals()
        {
            // ⚠ Its own pass, for the same reason its scan is: a VisualElement is in no registered
            // type and in no patched-component ref, so neither loop below can reach it. Without
            // this call, switching translation off left that framework translated while every
            // other one reverted.
            UIToolkitSupport.RestoreAll();

            int restored = 0;

            // Suppress the text patches for the whole restore: the outgoing cache is
            // still loaded, so every SetText below would otherwise fire the set_text
            // prefix and immediately reapply the stale translation over the original
            TranslatorCore.SuppressTranslationPatches = true;
            try
            {
                // Pass 1: scanner cache
                var processedIds = new HashSet<int>();
                foreach (var type in _registeredTypes)
                {
                    if (type.CachedComponents == null) continue;
                    foreach (var obj in type.CachedComponents)
                    {
                        if (obj == null) continue;
                        try
                        {
                            object component = obj;
                            if (type.TryCastMethod != null && TranslatorCore.Adapter?.IsIL2CPP == true)
                            {
                                if (!type.ComponentType.IsInstanceOfType(obj))
                                {
                                    component = TryCastToType(obj, type.TryCastMethod);
                                    if (component == null) continue;
                                }
                            }

                            int instanceId = TypeHelper.GetInstanceID(component);
                            if (instanceId == -1) continue;
                            processedIds.Add(instanceId);

                            string original = GetOriginalText(instanceId);
                            if (original != null)
                            {
                                SetTextForType(component, type, original);
                                ClearOriginalText(instanceId);
                                restored++;
                            }
                        }
                        // Writing into the game's component runs its setter: one that fails keeps
                        // its translation, the others are restored, and it is said.
                        catch (Exception ex) { Faults.Say("Scanner.RestoreAllOriginals", ex, type.Name); }
                    }
                }

                // Pass 2: components seen by the patches but not in the scanner cache
                // (inactive GameObjects at scan time, etc.) — same gap ForceRefreshAllText
                // covers. Without it they keep displaying the old translation, which the
                // scanner would then queue for AI as if it were untranslated source text.
                List<KeyValuePair<int, object>> patchRefs;
                // Written by the text setters' prefixes, on the main thread, as this runs: a copy cannot
                // meet a write in progress (it used to be caught, and read as "no component").
                patchRefs = new List<KeyValuePair<int, object>>(TranslatorPatches.PatchedComponentRefs);

                foreach (var kvp in patchRefs)
                {
                    if (kvp.Value == null || processedIds.Contains(kvp.Key)) continue;
                    // Destroyed since the patch saw it: the reference outlives the object.
                    if (kvp.Value is UnityEngine.Object gone && gone == null) continue;
                    try
                    {
                        string original = GetOriginalText(kvp.Key);
                        if (original == null) continue;

                        var textProp = kvp.Value.GetType().GetProperty("text",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (textProp?.SetMethod == null) continue;

                        textProp.SetValue(kvp.Value, original, null);
                        TypeHelper.ForceMeshUpdate(kvp.Value);
                        TypeHelper.SetAllDirty(kvp.Value);
                        ClearOriginalText(kvp.Key);
                        restored++;
                    }
                    catch (Exception ex) { Faults.Say("Scanner.RestoreAllOriginals patch-seen", ex, kvp.Value.GetType().Name); }
                }

                if (restored > 0)
                    TranslatorCore.LogInfo($"[Scanner] Restored {restored} texts to originals before cache reload");
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] RestoreAllOriginals error: {ex.Message}");
            }
            finally
            {
                TranslatorCore.SuppressTranslationPatches = false;
            }
        }

        /// <summary>
        /// Force refresh all text components by re-assigning their text.
        /// If translations are disabled, restores original texts from cache.
        /// This triggers Harmony patches to re-process and apply translations/fonts.
        /// Returns the number of components touched (refreshed + restored) so callers
        /// can detect a too-early pass that found nothing (issue #21).
        /// </summary>
        /// <param name="glyphsChanged">
        /// 🔴 **Whether the PICTURES changed, not the strings.** A font was created or an atlas
        /// grew: every component must rebuild its mesh even though its text is word for word what
        /// it was, or it keeps rendering the old glyphs. That is the one case worth the price.
        ///
        /// False — the ordinary case, after a batch of translations landed — means only the
        /// components whose text actually changed need their mesh back. Measured on a game with
        /// a thousand of them (2026-09-18): the rebuild cost 1 678 ms of a 1 720 ms frame, while
        /// **twelve** components out of 952 had anything new to show. The rest were rebuilt to
        /// draw exactly what they were already drawing.
        /// </param>
        public static int ForceRefreshAllText(bool reapplyAllScales = false, bool glyphsChanged = true)
        {
            int refreshed = 0;
            int restored = 0;

            // 🔴 **Measured before being fixed** (2026-09-18). This pass runs to completion on the
            // main thread, outside the incremental budget the scan itself obeys, and a game with
            // thousands of components showed one frame of several seconds after every batch of
            // translations. What the numbers have to answer, before any change: which of the two
            // passes costs, what a component costs, and therefore **how many frames** a budgeted
            // version would take — the length of that spread is the real price of the fix, and
            // guessing it ("a fraction of a second") is what this probe replaces.
            //
            // ⚠ Not behind DebugMode: the freeze is what a player feels, and the diagnostic
            // logging that mode turns on inflates every figure here. It says nothing until a pass
            // is slow enough to be felt.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            long pass1Ticks = 0;
            int pass1Count = 0, pass2Seen = 0, pass2Rewritten = 0, pass2AlreadyDone = 0;
            _phCast = _phFont = _phRead = _phApply = 0;
            long lookupTicks = 0, writeTicks = 0, dirtyTicks = 0;

            bool globalRestore = !TranslatorCore.TranslationsActive;

            // ⚠ UI Toolkit here TOO, not only in RestoreAllOriginals. This is the method the
            // enable-translations toggle calls, and that one is what a player actually uses — the
            // other runs on a cache reload. Putting the call in one and not the other is why
            // switching translation off left this framework translated at runtime.
            //
            // Only on the way OUT: when translations come back on, the UI Toolkit scan re-applies
            // them by itself, and calling this then would undo the pass that just ran.
            if (globalRestore) UIToolkitSupport.RestoreAll();

            var processedIds = new HashSet<int>();

            try
            {
                // Pass 1: scanner cache
                foreach (var type in _registeredTypes)
                {
                    if (type.CachedComponents == null) continue;
                    foreach (var obj in type.CachedComponents)
                    {
                        if (obj == null) continue;
                        int id = GetComponentInstanceId(obj);
                        if (id != -1) processedIds.Add(id);
                        RefreshComponent(obj, type, globalRestore, glyphsChanged, ref refreshed, ref restored);
                        pass1Count++;
                    }
                }

                pass1Ticks = watch.ElapsedTicks;

                // Pass 2: components seen by the patch but not in scanner cache.
                // These are components in inactive GameObjects that got their text set
                // before becoming visible — the setter prefix saw them but the scanner didn't.
                List<KeyValuePair<int, object>> patchRefs;
                // Written by the text setters' prefixes, on the main thread, as this runs: a copy cannot
                // meet a write in progress (it used to be caught, and read as "no component").
                patchRefs = new List<KeyValuePair<int, object>>(TranslatorPatches.PatchedComponentRefs);

                // ⚠ **One implementation, in RefreshPatchRef** — the spread walks the same list
                // over several frames, and a second copy of this would be free to drift from it.
                // The probe below is what the immediate pass adds, and the only difference.
                var probe = new PatchRefProbe { Watch = watch };

                foreach (var kvp in patchRefs)
                {
                    if (processedIds.Contains(kvp.Key)) continue;
                    if (kvp.Value == null) continue;

                    RefreshPatchRef(kvp, glyphsChanged, globalRestore, ref refreshed, ref restored, probe);
                }

                pass2Seen = probe.Seen;
                pass2Rewritten = probe.Rewritten;
                pass2AlreadyDone = probe.AlreadyDone;
                lookupTicks = probe.LookupTicks;
                writeTicks = probe.WriteTicks;
                dirtyTicks = probe.DirtyTicks;

                // Discrete toggles (font replacement / global translation): the text-set passes above
                // only re-run ApplyFontScale on components the game re-triggers, leaving static /
                // game-managed / cache-hit components at their old scaled fontSize (issue #21). Re-derive
                // the size for EVERY tracked component from its current (gated) scale — the same reliable
                // mechanism the per-font Auto toggle uses. Off by default so the periodic refresh never
                // forces a re-fit mid-typewriter.
                if (reapplyAllScales)
                    TranslatorPatches.ReapplyScaleToAllComponents();

                if (restored > 0)
                    TranslatorCore.LogDebug($"[Scanner] Restored {restored} original texts, refreshed {refreshed} components (incl. patch refs)");
                else
                    TranslatorCore.LogDebug($"[Scanner] Force refreshed {refreshed} text components (incl. patch refs)");

                // One line, and only when the pass was long enough for somebody to feel it. The
                // budget is printed beside the total because the two together give the length of
                // the spread a resumable version would need: total / budget frames.
                double freq = System.Diagnostics.Stopwatch.Frequency;
                double totalMs = watch.ElapsedTicks / freq * 1000.0;
                if (totalMs >= FeltMs)
                {
                    double p1 = pass1Ticks / freq * 1000.0;
                    // Without this, the numbers cannot be read: a full rebuild is legitimate when
                    // the glyphs changed and pure waste when they did not.
                    string glyphsMode = glyphsChanged ? "CHANGED" : "same";
                    TranslatorCore.LogWarning(
                        $"[FORCE-REFRESH] {totalMs:F0}ms in ONE frame (glyphs {glyphsMode}) | "
                        + $"pass1 (scanner cache) {p1:F0}ms/{pass1Count} comps "
                        + $"[cast {_phCast / freq * 1000:F0}ms, font state {_phFont / freq * 1000:F0}ms, "
                        + $"read {_phRead / freq * 1000:F0}ms, apply {_phApply / freq * 1000:F0}ms] | "
                        + $"pass2 (patch refs) {totalMs - p1:F0}ms/{pass2Seen} seen, {pass2Rewritten} rewritten | "
                        + $"[lookup {lookupTicks / freq * 1000:F0}ms, write {writeTicks / freq * 1000:F0}ms, "
                        + $"dirty {dirtyTicks / freq * 1000:F0}ms, {pass2AlreadyDone} already up to date] | "
                        + $"budget now {ComputeAdaptiveBudgetMs():F2}ms/frame "
                        + $"-> spread would take ~{(totalMs / Math.Max(0.5, ComputeAdaptiveBudgetMs())):F0} frames");
                }
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] ForceRefreshAllText error: {ex.Message}");
            }

            return refreshed + restored;
        }

        // ─── The same pass, spread over frames ──────────────────────────────────────────────
        //
        // 🔴 **Because a legitimate redraw is still one long frame.** Once an Apply only redraws
        // what a text actually shows (ConfigEffects), what is left is the case that has to happen:
        // a font, a language, translations switched off. On a large game that is 689 ms in ONE
        // frame — a visible stop. Nothing here can move to another thread (Unity objects belong to
        // the main one), so the only lever is to do it in slices — which is what the scanner
        // already does for its own walk.
        //
        // ⚠ **Same budget, same stopwatch as every other walk of the tick.** Not a timer, not a
        // number invented here: the allowance is derived from this game's own frame-time noise and
        // shared, so the spread cannot spend what the scan already spent.
        //
        // ⚠ **The work is snapshot when the act is asked for.** A component destroyed meanwhile is
        // skipped like anywhere else; a component born meanwhile is not in it — and does not need
        // to be, since it goes through the setter with the new settings already in force.
        //
        // ⚠ **The automatic redraws spread too** (translations landed, a font created) — they
        // were kept immediate as "cheap", and cost 5.8 s in one frame on a large game. What they
        // needed from the immediate pass, the count ("it ran and found nothing" against "it never
        // ran", issue #21), is the number of components the spread snapshots. Only the redraw
        // after a scene load stays immediate, from the render callback, behind the loading.

        private struct SpreadItem
        {
            public UnityEngine.Object Component;
            public RegisteredTextType Type;
        }

        private sealed class SpreadPass
        {
            public List<SpreadItem> Cached = new List<SpreadItem>();
            public List<KeyValuePair<int, object>> PatchRefs;
            public HashSet<int> Processed = new HashSet<int>();
            public int NextCached, NextPatchRef;
            // How many of each list are on an active object — walked first (ShownFirst).
            public int ShownCached, ShownPatchRefs;
            public double OrderingMs;
            public int ShownSettledFrame;
            // Components that came on screen while the walk had not reached them (ShownDuringSpread).
            public List<KeyValuePair<int, object>> ShownNow = new List<KeyValuePair<int, object>>();
            public int ShownNowDone;
            public bool GlyphsChanged, ReapplyAllScales, GlobalRestore, TranslationsSwitched, RulesChanged;
            public int Refreshed, Restored, Frames;
            public System.Diagnostics.Stopwatch Spent = new System.Diagnostics.Stopwatch();
        }

        private static SpreadPass _spread;

        /// <summary>
        /// The whole refresh, carried out over as many frames as the budget takes — for the acts a
        /// person just validated, where a few frames of text settling in beats one frozen one.
        ///
        /// ⚠ A second request replaces the first rather than queueing: what was asked LAST is what
        /// the screen has to end up showing, and the work already done was applied, not lost.
        /// </summary>
        /// <param name="translationsSwitched">
        /// The translations switch just changed. Off, the game gets back EVERYTHING the mod
        /// changed, not only its texts — fonts on every path (TMProOld fallback lists, UI.Text font
        /// names) and images; on, the images are put back too (fonts come back with the texts).
        /// Done at the END of the spread, so it lands with the last texts instead of ahead of them.
        /// </param>
        /// <returns>How many components the spread will walk: 0 is "no component known yet".</returns>
        /// <param name="rulesChanged">
        /// The font rules were just applied: every component walked is decided again against them
        /// (TranslatorPatches.ApplyFontRulesInPlace), whether or not its text is rewritten.
        /// </param>
        public static int SpreadRefreshAllText(bool reapplyAllScales = false, bool glyphsChanged = true,
                                               bool translationsSwitched = false, bool rulesChanged = false)
        {
            var pass = new SpreadPass
            {
                GlyphsChanged = glyphsChanged,
                ReapplyAllScales = reapplyAllScales,
                GlobalRestore = !TranslatorCore.TranslationsActive,
                // A pass replacing one that had a switch to finish carries that switch on: what was
                // asked last is what the screen shows, but the switch still has to be completed.
                TranslationsSwitched = translationsSwitched || (_spread != null && _spread.TranslationsSwitched),
                // The same for the rules: a pass cut short would leave the rest on the answers dropped.
                RulesChanged = rulesChanged || (_spread != null && _spread.RulesChanged),
            };

            // Same first act as the immediate pass, and for the same reason: on the way OUT, UI
            // Toolkit text is put back by its own walk, which nothing else covers.
            if (pass.GlobalRestore) UIToolkitSupport.RestoreAll();

            foreach (var type in _registeredTypes)
            {
                if (type.CachedComponents == null) continue;
                foreach (var obj in type.CachedComponents)
                {
                    if (obj == null) continue;
                    pass.Cached.Add(new SpreadItem { Component = obj, Type = type });
                }
            }

            // Written by the text setters' prefixes, on the main thread, as this runs: a copy cannot
            // meet a write in progress (it used to be caught, and read as "no component").
            pass.PatchRefs = new List<KeyValuePair<int, object>>(TranslatorPatches.PatchedComponentRefs);

            var ordering = System.Diagnostics.Stopwatch.StartNew();
            pass.ShownCached = ShownFirst(pass.Cached, i => i.Component);
            pass.ShownPatchRefs = ShownFirst(pass.PatchRefs, kv => kv.Value);
            pass.OrderingMs = ordering.Elapsed.TotalMilliseconds;

            if (_spread != null)
                TranslatorCore.LogDebug("[SPREAD-REFRESH] a new one replaces the pass still running");

            _spread = pass;
            return pass.Cached.Count + pass.PatchRefs.Count;
        }

        /// <summary>
        /// Puts the components on an active object at the head of the list, in their order, and
        /// says how many they are.
        ///
        /// 🔴 **What the player sees goes first** (2026-10-09). The walk is budgeted per frame and a
        /// large game holds tens of thousands of text components, nearly all on inactive objects
        /// (other rooms, pooled pages). Walked in their stored order, switching translations back
        /// on left the screen in the source language for twelve seconds while hidden documents
        /// were being redone; on-screen first, the screen is settled in the first frames and the
        /// rest follows unseen. Nothing is skipped: the order changes, not the work.
        /// </summary>
        private static int ShownFirst<T>(List<T> items, Func<T, object> componentOf)
        {
            var shown = new List<T>();
            var hidden = new List<T>();
            foreach (var item in items)
            {
                bool active = false;
                // A destroyed or foreign object reads as hidden: walked last, never dropped.
                // ⚠ An IL2CPP scan result is wrapped as UnityEngine.Object: C# casts do not see
                // the component it is, TryCast does (same as TypeHelper.ReadInScene).
                object o = componentOf(item);
                var c = o as Component ?? (o is UnityEngine.Object u && u != null ? TypeHelper.Il2CppCast(u, typeof(Component)) as Component : null);
                if (c != null) active = c.gameObject.activeInHierarchy;
                (active ? shown : hidden).Add(item);
            }
            items.Clear();
            items.AddRange(shown);
            items.AddRange(hidden);
            return shown.Count;
        }

        /// <summary>
        /// Carries the spread forward for as long as this frame's allowance lasts. Called by the
        /// tick, before anything else that spends from it.
        ///
        /// ⚠ Four stretches, in this order: the shown components of the scanner's list, the shown
        /// ones only the setter saw, then the hidden ones of each (ShownFirst). Pass 2 skips what
        /// pass 1 did, so each stretch of it runs after the matching stretch of pass 1.
        /// </summary>
        private static void PumpSpreadRefresh(float budgetMs, System.Diagnostics.Stopwatch frame)
        {
            var pass = _spread;
            if (pass == null) return;

            pass.Frames++;
            pass.Spent.Start();

            try
            {
                if (!PumpShownNow(pass, budgetMs, frame)) return;
                if (!PumpCached(pass, pass.ShownCached, budgetMs, frame)) return;
                if (!PumpPatchRefs(pass, pass.ShownPatchRefs, budgetMs, frame)) return;
                if (pass.ShownSettledFrame == 0) pass.ShownSettledFrame = pass.Frames;
                if (!PumpCached(pass, pass.Cached.Count, budgetMs, frame)) return;
                if (!PumpPatchRefs(pass, pass.PatchRefs.Count, budgetMs, frame)) return;

                // Everything walked: the sizes, then the report. ⚠ Not spread itself — it is one
                // pass over the tracked components and its share of the cost is in the line below,
                // which is what says whether it ever needs to be.
                long beforeScales = pass.Spent.ElapsedTicks;
                if (pass.ReapplyAllScales) TranslatorPatches.ReapplyScaleToAllComponents();

                if (pass.TranslationsSwitched)
                {
                    if (pass.GlobalRestore)
                    {
                        FontManager.RestoreAllOriginalFonts();
                        ImageReplacer.RestoreAllOriginalImages();
                    }
                    else
                        ImageReplacer.ApplyToScene();
                }

                double freq = System.Diagnostics.Stopwatch.Frequency;
                double totalMs = pass.Spent.ElapsedTicks / freq * 1000.0;
                double scalesMs = (pass.Spent.ElapsedTicks - beforeScales) / freq * 1000.0;

                if (totalMs >= FeltMs)
                {
                    TranslatorCore.LogInfo(
                        $"[SPREAD-REFRESH] {totalMs:F0}ms over {pass.Frames} frames "
                        + $"(glyphs {(pass.GlyphsChanged ? "CHANGED" : "same")}) | "
                        + $"{pass.Cached.Count} cached ({pass.ShownCached} shown), {pass.PatchRefs.Count} patch refs ({pass.ShownPatchRefs} shown), "
                        + $"shown first in {pass.ShownSettledFrame} frame(s), ordering {pass.OrderingMs:F0}ms | "
                        + $"refreshed {pass.Refreshed}, restored {pass.Restored} | scales {scalesMs:F0}ms");
                }
                else
                {
                    TranslatorCore.LogDebug($"[SPREAD-REFRESH] done in {pass.Frames} frame(s), "
                                            + $"refreshed {pass.Refreshed}, restored {pass.Restored}");
                }

                _spread = null;
            }
            catch (Exception ex)
            {
                // A pass that threw must not stay half-done for ever: the screen would keep part
                // of the old answer with nothing left to finish it.
                TranslatorCore.LogWarning($"[Scanner] SpreadRefresh error: {ex.Message}");
                _spread = null;
            }
            finally
            {
                pass.Spent.Stop();
            }
        }

        /// <summary>
        /// A text component came on screen (its OnEnable) while a spread is running and has not
        /// reached it: done first, at the next frame of the walk.
        ///
        /// 🔴 **Why** (2026-10-09): switching translations back on, a note on a table came back in
        /// French at once (shown, so walked first) — and the same note opened in close-up, another
        /// component, inactive until the click, showed the source text for seconds, until the walk
        /// reached the hidden ones. What appears is what is looked at: it cannot wait its turn.
        ///
        /// ⚠ Only NOTED here, from inside the game's OnEnable, where the game may be about to set
        /// the font and the material itself (TMPText_OnEnable_Postfix); the work is the walk's.
        /// </summary>
        internal static void ShownDuringSpread(object component)
        {
            var pass = _spread;
            if (pass == null || component == null) return;
            int id = TypeHelper.GetInstanceID(component);
            if (id == -1 || pass.Processed.Contains(id)) return;
            pass.ShownNow.Add(new KeyValuePair<int, object>(id, component));
        }

        /// <summary>What came on screen meanwhile (ShownDuringSpread); false when the allowance ran out.</summary>
        private static bool PumpShownNow(SpreadPass pass, float budgetMs, System.Diagnostics.Stopwatch frame)
        {
            while (pass.ShownNowDone < pass.ShownNow.Count)
            {
                if (frame.Elapsed.TotalMilliseconds >= budgetMs) return false;

                var kvp = pass.ShownNow[pass.ShownNowDone++];
                if (!pass.Processed.Add(kvp.Key)) continue;
                if (!(kvp.Value is UnityEngine.Object obj) || obj == null) continue;

                // The scanner's own road when it knows the type, the setter's otherwise.
                RegisteredTextType type = null;
                foreach (var t in _registeredTypes)
                    if (t.ComponentType != null && t.ComponentType.IsInstanceOfType(obj)) { type = t; break; }

                if (type != null)
                    RefreshComponent(obj, type, pass.GlobalRestore, pass.GlyphsChanged, ref pass.Refreshed, ref pass.Restored, pass.RulesChanged);
                else
                    RefreshPatchRef(kvp, pass.GlyphsChanged, pass.GlobalRestore, ref pass.Refreshed, ref pass.Restored, rulesChanged: pass.RulesChanged);
            }
            return true;
        }

        /// <summary>Pass 1 up to <paramref name="until"/>; false when the frame's allowance ran out first.</summary>
        private static bool PumpCached(SpreadPass pass, int until, float budgetMs, System.Diagnostics.Stopwatch frame)
        {
            while (pass.NextCached < until)
            {
                if (frame.Elapsed.TotalMilliseconds >= budgetMs) return false;

                var item = pass.Cached[pass.NextCached++];
                if (item.Component == null) continue;

                // Done already, because it came on screen first (PumpShownNow).
                int id = GetComponentInstanceId(item.Component);
                if (id != -1 && !pass.Processed.Add(id)) continue;

                RefreshComponent(item.Component, item.Type, pass.GlobalRestore, pass.GlyphsChanged,
                                 ref pass.Refreshed, ref pass.Restored, pass.RulesChanged);
            }
            return true;
        }

        /// <summary>Pass 2 up to <paramref name="until"/>; false when the frame's allowance ran out first.</summary>
        private static bool PumpPatchRefs(SpreadPass pass, int until, float budgetMs, System.Diagnostics.Stopwatch frame)
        {
            while (pass.NextPatchRef < until)
            {
                if (frame.Elapsed.TotalMilliseconds >= budgetMs) return false;

                var kvp = pass.PatchRefs[pass.NextPatchRef++];
                if (kvp.Value == null || pass.Processed.Contains(kvp.Key)) continue;

                RefreshPatchRef(kvp, pass.GlyphsChanged, pass.GlobalRestore, ref pass.Refreshed, ref pass.Restored, rulesChanged: pass.RulesChanged);
            }
            return true;
        }

        /// <summary>
        /// Where the immediate pass spends itself on ONE patch ref, per phase — handed in by that
        /// pass and null everywhere else, so the measurement exists without a second copy of the
        /// code being measured.
        ///
        /// ⚠ Second probe (2026-09-18): pass 2 cost 1.65 ms per component and the remedy depended
        /// on WHERE. Looking the property up again for every component was ours to cache and
        /// changed no behaviour; the write re-enters the setter prefix, so its cost is a whole
        /// translate + font + scale cycle and removing it means not rewriting a text already up to
        /// date — which does change behaviour. The three buckets say which fix is enough.
        /// </summary>
        private sealed class PatchRefProbe
        {
            public System.Diagnostics.Stopwatch Watch;
            public int Seen, Rewritten, AlreadyDone;
            public long LookupTicks, WriteTicks, DirtyTicks;
        }

        /// <summary>
        /// One component seen by the patch but not by the scanner — pass 2, for one entry.
        ///
        /// 🔴 **One implementation for both walks.** The immediate pass does the whole list in a
        /// frame; the spread does it over several. Two copies of this would be two answers to
        /// "what does a component get", free to drift — and the difference would show up as a
        /// game where one of the two ways leaves text behind.
        /// </summary>
        private static void RefreshPatchRef(KeyValuePair<int, object> kvp, bool glyphsChanged, bool globalRestore,
                                            ref int refreshed, ref int restored, PatchRefProbe probe = null,
                                            bool rulesChanged = false)
        {
            if (probe != null) probe.Seen++;

            // Destroyed since the patch saw it: the reference outlives the object.
            if (kvp.Value == null || (kvp.Value is UnityEngine.Object gone && gone == null)) return;

            try
            {
                long tMark = probe?.Watch.ElapsedTicks ?? 0;

                // Re-set text via property to trigger the setter prefix (translation + font + scale)
                //
                // 🔴 **Looked up once per TYPE.** There are two or three distinct types among these
                // components and the lookup was redone for every one of them, every second: a
                // reflection search that answers the same thing each time. Measured at 1.65 ms per
                // component before anything was cached (2026-09-18).
                var textProp = TextPropertyOf(kvp.Value.GetType());
                if (textProp?.GetMethod == null || textProp?.SetMethod == null) return;

                // 🔴 Translations off: the original, and the game's font under it — exactly what
                // RefreshComponent does for the scanner's components. This pass only re-set the
                // current text, and with the prefix switched off that re-set our translation: a
                // component the setter had seen but the scanner had not kept it, switch or no switch.
                if (globalRestore)
                {
                    string original = GetOriginalText(kvp.Key);
                    if (original != null)
                    {
                        FontManager.RestoreOriginalFont(kvp.Value);
                        textProp.SetValue(kvp.Value, original, null);
                        // Its size with its text and font (TranslatorPatches.ReapplyScaleTo).
                        TranslatorPatches.ReapplyScaleTo(kvp.Key, kvp.Value);
                        TypeHelper.ForceMeshUpdate(kvp.Value);
                        TypeHelper.SetAllDirty(kvp.Value);
                        ClearOriginalText(kvp.Key);
                        processedTextHashes.Remove(kvp.Key);
                        restored++;
                        return;
                    }
                }

                // Read and written by the mod's own door: the game's pair of texts (GameReads) follows.
                string currentText = TypeHelper.GetText(kvp.Value);
                if (probe != null) probe.LookupTicks += probe.Watch.ElapsedTicks - tMark;
                if (string.IsNullOrEmpty(currentText)) return;

                if (probe != null)
                {
                    probe.Rewritten++;

                    // Already showing what the write would put there? Counted, never skipped: this
                    // probe measures what a skip WOULD save, and a measurement that changes the
                    // behaviour it measures proves nothing about the behaviour that shipped.
                    // ⚠ Through the reverse index, never a scan of the cache's values:
                    // ContainsValue is linear, and asking it once per component would cost more
                    // than the pass being measured.
                    if (TranslatorCore.IsReadbackOfOwnTranslation(currentText)) probe.AlreadyDone++;

                    tMark = probe.Watch.ElapsedTicks;
                }

                TypeHelper.SetText(kvp.Value, currentText);

                if (probe != null)
                {
                    probe.WriteTicks += probe.Watch.ElapsedTicks - tMark;
                    tMark = probe.Watch.ElapsedTicks;
                }

                // Did the write change anything? Asked against what THIS pass last had drawn, never
                // against what the component reads now.
                //
                // 🔴 **The getter is patched and translates on READ.** So the string this holds is
                // already the translated one, and reading it back after the write compares a
                // translation with itself — blind to a component that just went from the original
                // to the translation. The first answer to that was "the value is one of ours, so
                // rebuild": true of the one that just changed, and just as true of every component
                // that has shown the same translation for minutes. Measured 2026-09-26: 206 of 327
                // rebuilt for nothing, 400 ms of a frame, once a second while the AI answered.
                // What the pass drew last time tells the two apart: a text that differs from it
                // is new to the mesh, one equal to it is not.
                var after = TypeHelper.GetText(kvp.Value);
                bool showsSomethingNew = glyphsChanged
                    || !TranslatorPatches.PatchRefDrawn.TryGetValue(kvp.Key, out string drawn)
                    || !string.Equals(drawn, after, StringComparison.Ordinal);

                if (showsSomethingNew)
                {
                    TranslatorPatches.PatchRefDrawn[kvp.Key] = after;

                    // Pass 2 covers components seen by the patch but missed by the scanner pass —
                    // typically because their GameObject was inactive at scan time. On IL2CPP the
                    // property setter alone doesn't always force a mesh + material rebuild, so we
                    // explicitly force both here too.
                    TypeHelper.ForceMeshUpdate(kvp.Value);
                    TypeHelper.SetAllDirty(kvp.Value);
                }

                if (probe != null) probe.DirtyTicks += probe.Watch.ElapsedTicks - tMark;
                // The font rules moved: this one is decided again now, not at its next text write.
                if (rulesChanged) TranslatorPatches.ApplyFontRulesInPlace(kvp.Key, kvp.Value);
                refreshed++;
            }
            // The game's setter and getter, and the mesh rebuild: one component that fails keeps
            // what it shows, the others are refreshed, and it is said.
            catch (Exception ex) { Faults.Say("Scanner.RefreshPatchRef", ex, kvp.Value.GetType().Name); }
        }

        /// <summary>
        /// Refresh a single component: either restore original or trigger re-translation.
        /// </summary>
        /// <summary>
        /// The `text` property of a type, found once and kept.
        ///
        /// ⚠ Keyed by the type, which is what decides the answer — never by the component. A type
        /// met later gets its own first look, so a component appearing mid-game is not blinded by
        /// what was learnt about another.
        /// </summary>
        private static readonly Dictionary<Type, PropertyInfo> _textProperties = new Dictionary<Type, PropertyInfo>();

        private static PropertyInfo TextPropertyOf(Type type)
        {
            if (type == null) return null;

            PropertyInfo prop;
            if (_textProperties.TryGetValue(type, out prop)) return prop;

            prop = type.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
            _textProperties[type] = prop;   // null is an answer too, and worth keeping
            return prop;
        }

        /// <summary>
        /// Where a refresh pass actually spends itself, per phase, in stopwatch ticks.
        ///
        /// 🔴 **Measured because the first fix aimed at the wrong half** (2026-09-19). The probe of
        /// 2026-09-18 split pass 1 from pass 2 and pass 2 was the whole cost, so that is what got
        /// fixed. A session on a large game then showed pass 1 taking 4 657 ms for 9 602
        /// components — about half a millisecond EACH — and the split no longer says anything: it
        /// is all in one bucket. These four say which call it is.
        ///
        /// ⚠ Four timestamps per component against ~480 µs of work is under a thousandth of it,
        /// so they are taken unconditionally rather than behind DebugMode: a measurement that only
        /// exists in a mode nobody plays in tells you about that mode.
        /// </summary>
        private static long _phCast, _phFont, _phRead, _phApply;

        private static void RefreshComponent(UnityEngine.Object obj, RegisteredTextType type, bool globalRestore, bool glyphsChanged, ref int refreshed, ref int restored,
                                             bool rulesChanged = false)
        {
            long _t = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                // For IL2CPP native scan results, need TryCast to get the typed component
                object component = obj;
                if (type.TryCastMethod != null && TranslatorCore.Adapter?.IsIL2CPP == true)
                {
                    if (!type.ComponentType.IsInstanceOfType(obj))
                    {
                        component = TryCastToType(obj, type.TryCastMethod);
                        if (component == null) return;
                    }
                }

                int instanceId = TypeHelper.GetInstanceID(component);
                _phCast += System.Diagnostics.Stopwatch.GetTimestamp() - _t;
                _t = System.Diagnostics.Stopwatch.GetTimestamp();
                if (instanceId == -1) return;

                // Check per-font translation state (always uses original font name for settings)
                string compFontName = GetFontNameForType(component, type);
                bool fontDisabled = !FontManager.IsTranslationEnabledForComponent(instanceId, compFontName);
                bool shouldRestore = globalRestore || fontDisabled;
                _phFont += System.Diagnostics.Stopwatch.GetTimestamp() - _t;
                _t = System.Diagnostics.Stopwatch.GetTimestamp();

                if (shouldRestore)
                {
                    // Restore original font (for built-in types)
                    if (type.Category == "TMP" || type.Category == "Unity" || type.Category == "TextMesh")
                        FontManager.RestoreOriginalFont(component);

                    string original = GetOriginalText(instanceId);
                    if (original != null)
                    {
                        SetTextForType(component, type, original);
                        // Its size in the same breath as its text and its font — not at the end of
                        // the whole walk (TranslatorPatches.ReapplyScaleTo).
                        TranslatorPatches.ReapplyScaleTo(instanceId, component);
                        ClearOriginalText(instanceId);
                        processedTextHashes.Remove(instanceId);
                        restored++;
                        return;
                    }
                }

                // Normal refresh path (trigger Harmony patch)
                string currentText = GetTextForType(component, type);
                bool rewrote = false;
                _phRead += System.Diagnostics.Stopwatch.GetTimestamp() - _t;
                _t = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!string.IsNullOrEmpty(currentText))
                {
                    if (type.NeedsForceMeshUpdate)
                    {
                        // TMP: SELECTIVE refresh (issue #21). This fires after EVERY
                        // completed AI translation, so touching a game-managed component
                        // (one the game re-asserts its font on — typewriter/animated) would
                        // regenerate its mesh mid-reveal and freeze it. Leave those to the
                        // game entirely. For the rest: apply the translation if the text
                        // isn't already in target language (prefix transforms inline; a real
                        // text change makes TMP re-render), then a ForceMeshUpdate for
                        // static components that need it on IL2CPP (clone-atlas UV updates).
                        int cid = TypeHelper.GetInstanceID(component);
                        if (cid != -1 && FontManager.IsGameManagedFontComponent(cid))
                            return;
                        // 🔴 Rebuilt only when something CHANGED (2026-09-19). Measured on a
                        // large IL2CPP game: 621 ms of a 625 ms pass, for 1 138 components, went
                        // into these two calls — and the text of almost all of them was already
                        // what it should be. Pass 2 got this guard on 2026-09-18; pass 1 kept
                        // rebuilding every mesh unconditionally, which is where the freeze moved.
                        // 🔴 « Already what it should be » is « already one of our translations »
                        // (2026-10-09). The guard asked HasCachedTranslation — « is there a
                        // translation for this SOURCE » — the inverse: every source text that HAD a
                        // translation was skipped. Switching translations back on left the screen in
                        // the source language until pass 2 or the game wrote each text again, seconds
                        // later (12 s on a large game).
                        if (!TranslatorCore.IsAlreadyTargetText(currentText))
                        {
                            SetTextForType(component, type, currentText);
                            rewrote = true;
                        }
                        if (glyphsChanged || rewrote) TypeHelper.ForceMeshUpdate(component);
                    }
                    else
                    {
                        SetTextForType(component, type, currentText);
                        rewrote = true;
                    }
                    // Force the UGUI pipeline to re-resolve material + vertices on the
                    // next frame. Needed for components wrapped by SoftMaskable / other
                    // MaskableGraphic decorators that cache the material — without this
                    // they keep pointing to the previous (now stale) atlas after a font
                    // fallback switch. ⚠ Which is exactly the glyphsChanged case: with the
                    // glyphs untouched and the text unchanged, there is no stale material to
                    // re-resolve, and this was the other half of the 621 ms.
                    if (glyphsChanged || rewrote) TypeHelper.SetAllDirty(component);
                    // The font rules moved: decided again now, not at its next text write — a text
                    // already translated is not rewritten above, so its setter never asks.
                    if (rulesChanged) TranslatorPatches.ApplyFontRulesInPlace(instanceId, component);
                    refreshed++;
                }
            }
            // The game's setter and the mesh rebuild, per component: one that fails is said, and
            // the refresh goes on with the others.
            catch (Exception ex) { Faults.Say("Scanner.RefreshComponent", ex, type.Name); }
            finally { _phApply += System.Diagnostics.Stopwatch.GetTimestamp() - _t; }
        }

        #endregion

        #region Original Text Tracking

        /// <summary>
        /// Store the original (untranslated) text for a component.
        /// Called when translation is applied. Only stores on first translation (preserves true original).
        /// </summary>
        public static void StoreOriginalText(object component, string originalText)
        {
            if (component == null || string.IsNullOrEmpty(originalText)) return;

            int instanceId = GetComponentInstanceId(component);
            if (instanceId == -1) return;

            // Always update: the same component can show different texts over time
            // (e.g., tooltip reused for different items). The get_text patch needs
            // the CURRENT original, not the first one ever seen.
            componentOriginals[instanceId] = new OriginalText { Component = component, Text = originalText };
        }

        /// <summary>
        /// Get the original (untranslated) text for a component.
        /// Returns null if no original stored (component was never translated).
        /// </summary>
        public static string GetOriginalText(object component)
        {
            if (component == null) return null;

            int instanceId = GetComponentInstanceId(component);
            if (instanceId == -1) return null;

            return GetOriginalText(instanceId);
        }

        /// <summary>
        /// Get the original text by instance ID directly.
        /// </summary>
        public static string GetOriginalText(int instanceId)
        {
            if (componentOriginals.TryGetValue(instanceId, out var original))
                return original.Text;
            return null;
        }

        /// <summary>The originals of components a scene change destroyed — see OnSceneChange.</summary>
        private static void ForgetDestroyedOriginals()
        {
            if (componentOriginals.Count == 0) return;
            List<int> gone = null;
            foreach (var kvp in componentOriginals)
                if (!TypeHelper.IsUnityObjectAlive(kvp.Value.Component))
                    (gone ?? (gone = new List<int>())).Add(kvp.Key);
            if (gone == null) return;
            foreach (int id in gone) componentOriginals.Remove(id);
        }

        /// <summary>
        /// Clear the stored original for a component (after restoration).
        /// </summary>
        public static void ClearOriginalText(int instanceId)
        {
            componentOriginals.Remove(instanceId);
        }

        /// <summary>
        /// Helper to get InstanceID from various component types.
        /// </summary>
        private static int GetComponentInstanceId(object component)
        {
            return TypeHelper.GetInstanceID(component);
        }

        #endregion

        #region Font Operations (Restore/Refresh/Highlight)

        /// <summary>
        /// Restore originals for components using a specific font.
        /// Call when per-font translation is disabled.
        /// </summary>
        public static void RestoreOriginalsForFont(string fontName, string oldFallback = null)
        {
            if (string.IsNullOrEmpty(fontName)) return;
            int restored = 0;

            try
            {
                var fontNamesToMatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fontName };
                string newFallback = FontManager.GetConfiguredFallback(fontName);
                if (!string.IsNullOrEmpty(newFallback))
                    fontNamesToMatch.Add(newFallback);
                if (!string.IsNullOrEmpty(oldFallback))
                    fontNamesToMatch.Add(oldFallback);

                foreach (var type in _registeredTypes)
                {
                    if (type.CachedComponents == null) continue;
                    foreach (var obj in type.CachedComponents)
                    {
                        if (obj == null) continue;
                        restored += RestoreComponentForFont(obj, type, fontNamesToMatch);
                    }
                }

                if (restored > 0)
                    TranslatorCore.LogDebug($"[Scanner] Restored {restored} originals for font: {fontName}");
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] RestoreOriginalsForFont error: {ex.Message}");
            }
        }

        private static int RestoreComponentForFont(UnityEngine.Object obj, RegisteredTextType type, HashSet<string> fontNames)
        {
            try
            {
                object component = ResolveComponent(obj, type);
                if (component == null) return 0;

                int id = TypeHelper.GetInstanceID(component);
                if (id == -1) return 0;

                // Match by both current and original font name
                string compFont = GetFontNameForType(component, type);
                if (!FontManager.ComponentMatchesFont(id, compFont, fontNames)) return 0;

                // Restore font before text
                if (type.Category == "TMP" || type.Category == "Unity" || type.Category == "TextMesh")
                    FontManager.RestoreOriginalFont(component);

                string original = GetOriginalText(id);
                if (original != null)
                {
                    SetTextForType(component, type, original);
                    ClearOriginalText(id);
                    processedTextHashes.Remove(id);
                    return 1;
                }
            }
            catch (Exception ex) { Faults.Say("Scanner.RestoreComponentForFont", ex, type.Name); }
            return 0;
        }

        /// <summary>
        /// Re-translate components for a specific font.
        /// Call when per-font translation is re-enabled.
        /// </summary>
        public static void RefreshForFont(string fontName, string oldFallback = null)
        {
            if (string.IsNullOrEmpty(fontName)) return;
            int refreshed = 0;

            try
            {
                ForceRefreshCache();

                var fontNamesToMatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fontName };
                string newFallback = FontManager.GetConfiguredFallback(fontName);
                if (!string.IsNullOrEmpty(newFallback))
                    fontNamesToMatch.Add(newFallback);
                if (!string.IsNullOrEmpty(oldFallback))
                    fontNamesToMatch.Add(oldFallback);

                TranslatorCore.LogDebug($"[Scanner] RefreshForFont: matching fonts [{string.Join(", ", fontNamesToMatch)}]");

                foreach (var type in _registeredTypes)
                {
                    if (type.CachedComponents == null) continue;
                    foreach (var obj in type.CachedComponents)
                    {
                        if (obj == null) continue;
                        refreshed += RefreshComponentForFont(obj, type, fontNamesToMatch);
                    }
                }

                TranslatorCore.LogDebug($"[Scanner] Refreshed {refreshed} components for font: {fontName}");
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] RefreshForFont error: {ex.Message}");
            }
        }

        private static int RefreshComponentForFont(UnityEngine.Object obj, RegisteredTextType type, HashSet<string> fontNames)
        {
            try
            {
                object component = ResolveComponent(obj, type);
                if (component == null) return 0;

                int id = TypeHelper.GetInstanceID(component);
                if (id == -1) return 0;

                string compFont = GetFontNameForType(component, type);
                if (!FontManager.ComponentMatchesFont(id, compFont, fontNames)) return 0;

                processedTextHashes.Remove(id);

                string currentText = GetTextForType(component, type);
                if (!string.IsNullOrEmpty(currentText))
                {
                    // Set empty then back to force re-render with potentially new font
                    SetTextForType(component, type, "");
                    SetTextForType(component, type, currentText);
                    if (type.NeedsForceMeshUpdate)
                        TypeHelper.ForceMeshUpdate(component);
                    return 1;
                }
            }
            catch (Exception ex) { Faults.Say("Scanner.RefreshComponentForFont", ex, type.Name); }
            return 0;
        }

        /// <summary>
        /// Resolve a Unity Object to its typed component (handles IL2CPP TryCast).
        /// </summary>
        private static object ResolveComponent(UnityEngine.Object obj, RegisteredTextType type)
        {
            if (type.TryCastMethod != null && TranslatorCore.Adapter?.IsIL2CPP == true)
            {
                if (!type.ComponentType.IsInstanceOfType(obj))
                    return TryCastToType(obj, type.TryCastMethod);
            }
            return obj;
        }

        #endregion

        #region Font Highlight (in-game identification)

        // What the highlight changed: each component it recoloured, with the colour it had before.
        // 🔴 The ONLY source for putting colours back (2026-09-28). Restoring from what the scanner
        // could see at clear time missed every text that appeared during the highlight — a screen
        // opened while it was on — and those stayed grey for the rest of the session.
        private static readonly Dictionary<int, KeyValuePair<object, Color>> _highlightOriginalColors =
            new Dictionary<int, KeyValuePair<object, Color>>();
        private static string _highlightedFontName = null;

        // Highlight color for matching font, dim color for non-matching
        private static readonly Color HighlightColor = new Color(1f, 0f, 0.8f, 1f); // Magenta
        private static readonly Color DimColor = new Color(1f, 1f, 1f, 0.15f); // Very transparent

        /// <summary>
        /// The colour of a font only HOVERED in the Fonts tab — what a click there would select.
        /// Light blue, the mod's hover colour, never the selection's magenta: hovered and selected
        /// must not be mistaken for each other (UIStyles.GameHighlightHover).
        /// </summary>
        public static readonly Color PreviewColor = new Color(0.35f, 0.75f, 1f, 1f);

        // The colour the font being shown wears now: the selection's, or the hover's.
        private static Color _highlightColor = HighlightColor;

        /// <summary>
        /// Highlight all text components using a specific font.
        /// Matching components get a bright color, others get dimmed.
        /// </summary>
        /// <param name="color">The matching texts' colour: the selection's by default, or
        /// <see cref="PreviewColor"/> for a font only hovered.</param>
        public static void HighlightFont(string fontName, Color? color = null)
        {
            if (_highlightedFontName != null)
                ClearHighlight();

            _highlightedFontName = fontName;
            _highlightColor = color ?? HighlightColor;
            EnsureLateUpdateRunner();
            var processedIds = new HashSet<int>();

            _hlMatched = 0;
            _hlReplaced = 0;
            _hlLaggards.Clear();

            try
            {
                ForceRefreshCache();

                // Pass 1: scanner cache (FindObjectsOfType snapshot)
                foreach (var type in _registeredTypes)
                {
                    if (type.CachedComponents == null) continue;
                    foreach (var obj in type.CachedComponents)
                    {
                        if (obj == null) continue;
                        try
                        {
                            object component = ResolveComponent(obj, type);
                            if (component == null) continue;
                            int id = TypeHelper.GetInstanceID(component);
                            if (id == -1) continue;
                            processedIds.Add(id);
                            HighlightComponent(component, id, fontName);
                        }
                        // The component's colour, through the game's own graphic: one that fails
                        // is left as it is, the others are highlighted, and it is said.
                        catch (Exception ex) { Faults.Say("Scanner.HighlightFont", ex, type.Name); }
                    }
                }

                // Pass 2: components seen by the patch but not in scanner cache
                List<KeyValuePair<int, object>> patchRefsSnapshot;
                // Written by the text setters' prefixes, on the main thread, as this runs: a copy cannot
                // meet a write in progress (it used to be caught, and read as "no component").
                patchRefsSnapshot = new List<KeyValuePair<int, object>>(TranslatorPatches.PatchedComponentRefs);
                foreach (var kvp in patchRefsSnapshot)
                {
                    if (processedIds.Contains(kvp.Key)) continue;
                    // Destroyed since the patch saw it: the reference outlives the object.
                    if (kvp.Value == null || (kvp.Value is UnityEngine.Object gone && gone == null)) continue;
                    try
                    {
                        HighlightComponent(kvp.Value, kvp.Key, fontName);
                    }
                    catch (Exception ex) { Faults.Say("Scanner.HighlightFont patch-seen", ex, kvp.Value.GetType().Name); }
                }

                // Keep Animators disabled during highlight (diagnostic mode).
                // They override text color every frame when enabled.

                // Pass 3: UI Toolkit. Its text is not a Component, so neither the scanner cache nor
                // the patch refs above hold any of it — a game whose interface is UI Toolkit would
                // light up nothing at all and read as "this font is used nowhere".
                //
                // ⚠ Its counts join the audit rather than being printed apart: two totals for one
                // question is how a reader ends up trusting the smaller one.
                int uitkMatched = UIToolkitSupport.HighlightFont(
                    fontName, _highlightColor, DimColor, out int uitkReplaced);
                _hlMatched += uitkMatched;
                _hlReplaced += uitkReplaced;

                string wanted = FontManager.GetConfiguredFallback(fontName);
                TranslatorCore.LogInfo($"[HighlightAudit] '{fontName}' → fallback '{wanted ?? "(none)"}': {_hlMatched} component(s), {_hlReplaced} wearing the replacement, {_hlMatched - _hlReplaced} still on the original");
                foreach (var laggard in _hlLaggards)
                    TranslatorCore.LogInfo($"[HighlightAudit]   not replaced: {laggard}");
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] HighlightFont error: {ex.Message}");
            }
        }

        // Audit counters filled by HighlightComponent (see there). Diagnostic for the mixed-font
        // report: highlighting a font now also states how many of its components actually wear the
        // replacement, and names the ones that don't.
        private static int _hlMatched;
        private static int _hlReplaced;
        private static readonly List<string> _hlLaggards = new List<string>();

        /// <summary>
        /// Clear all font highlights, restoring original colors.
        /// </summary>
        public static void ClearHighlight()
        {
            if (_highlightedFontName == null && _highlightOriginalColors.Count == 0) return;

            // Every component the highlight recoloured, from the record kept as it did so.
            foreach (var entry in _highlightOriginalColors.Values)
            {
                var component = entry.Key;
                // Destroyed since: the reference outlives the object, and there is nothing to restore.
                if (component == null || (component is UnityEngine.Object gone && gone == null)) continue;
                try { TypeHelper.SetTextColor(component, entry.Value); }
                // One component whose colour cannot be put back keeps the highlight; said.
                catch (Exception ex) { Faults.Say("Scanner.ClearHighlight", ex, component.GetType().Name); }
            }

            // The UI Toolkit half keeps its own record — no instance id to key one here.
            UIToolkitSupport.ClearHighlight();

            _highlightOriginalColors.Clear();
            _highlightedFontName = null;
        }

        private static void HighlightComponent(object component, int id, string targetFontName)
        {
            // Always skip our own UI components for highlight (regardless of translate_mod_ui)
            var comp = component as Component;
            if (comp != null && TranslatorCore.IsOwnUI(comp)) return;

            // Match by settings font name (always the original, not the replacement)
            string compFont = TypeHelper.GetFontName(component);
            string settingsFont = FontManager.GetSettingsFontName(id, compFont);
            bool matches = !string.IsNullOrEmpty(settingsFont) && string.Equals(settingsFont, targetFontName, StringComparison.OrdinalIgnoreCase);
            // A font its text switches to by a <font> tag: the text uses it, worn or not.
            bool namesIt = !matches && FontManager.ComponentNamesTagFont(id, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetFontName });

            // Audit riding along with the highlight: among the components using this font, which
            // ones are actually wearing the replacement? A component still showing the settings
            // name never got swapped. Reporting its path and type is what tells us WHY.
            if (matches)
            {
                _hlMatched++;
                bool replaced = !string.Equals(compFont, settingsFont, StringComparison.OrdinalIgnoreCase);
                if (replaced) _hlReplaced++;
                else
                {
                    // Every one of them: the audit is asked for by a click on one font, and the
                    // laggard looked for is not necessarily among the first few.
                    string path = comp != null ? TranslatorCore.GetGameObjectPath(comp.gameObject) : "(no path)";
                    string text = TypeHelper.GetText(component) ?? "";
                    if (text.Length > 32) text = text.Substring(0, 32) + "...";
                    text = text.Replace("\r", "").Replace("\n", "\\n");
                    _hlLaggards.Add($"{component.GetType().Name} '{text}' @ {path}");
                }
            }

            if (namesIt) _hlMatched++;
            RecolourForHighlight(component, id, matches || namesIt ? _highlightColor : DimColor);
        }

        /// <summary>
        /// The one way the highlight changes a colour: the component's own colour is recorded the
        /// first time, so ClearHighlight can always put it back — whichever pass reached it.
        /// </summary>
        private static void RecolourForHighlight(object component, int id, Color target)
        {
            if (!_highlightOriginalColors.ContainsKey(id))
                _highlightOriginalColors[id] = new KeyValuePair<object, Color>(component, TypeHelper.GetTextColor(component));

            if (TypeHelper.GetTextColor(component) != target)
                TypeHelper.SetTextColor(component, target);
        }

        #endregion

        #region Scanning Control

        /// <summary>
        /// Check if scanning should be skipped (no useful work to do).
        /// </summary>
        private static bool ShouldSkipScanning()
        {
            if (!TranslatorCore.TranslationsActive)
                return true;

            if (TranslatorCore.TranslationCache.Count > 0)
                return false;

            if (TranslatorCore.Config.IsTranslationEnabled)
                return false;

            if (TranslatorCore.Config.capture_keys_only)
                return false;

            return true;
        }

        #endregion

        #region IL2CPP Initialization

        /// <summary>
        /// Initialize IL2CPP methods via reflection. Call once at startup for IL2CPP games.
        /// </summary>
        public static void InitializeIL2CPP()
        {
            if (il2cppMethodsInitialized) return;
            il2cppMethodsInitialized = true;

            // On IL2CPP, TMP assemblies may be loaded after initial TypeHelper.Initialize()
            TypeHelper.TryResolveIfNeeded();

            try
            {
                // Find Il2CppType.Of<T>()
                var il2cppTypeClass = Type.GetType("Il2CppInterop.Runtime.Il2CppType, Il2CppInterop.Runtime");
                if (il2cppTypeClass != null)
                {
                    foreach (var method in il2cppTypeClass.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (method.Name == "Of" && method.IsGenericMethodDefinition && method.GetParameters().Length == 0)
                        {
                            il2cppTypeOfMethod = method;
                            TranslatorCore.LogDebug("Found Il2CppType.Of<T>() method");
                            break;
                        }
                    }
                }

                // Find Resources.FindObjectsOfTypeAll(Il2CppSystem.Type)
                var resourcesType = typeof(Resources);
                foreach (var method in resourcesType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (method.Name == "FindObjectsOfTypeAll" && method.GetParameters().Length == 1)
                    {
                        var paramType = method.GetParameters()[0].ParameterType;
                        if (paramType.FullName?.Contains("Il2Cpp") == true)
                        {
                            resourcesFindAllMethod = method;
                            TranslatorCore.LogDebug($"Found Resources.FindObjectsOfTypeAll({paramType.Name})");
                            break;
                        }
                    }
                }

                // Find TryCast - try static IL2CPP class first
                var il2cppClass = Type.GetType("Il2CppInterop.Runtime.IL2CPP, Il2CppInterop.Runtime");
                if (il2cppClass != null)
                {
                    foreach (var method in il2cppClass.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (method.Name == "TryCast" && method.IsGenericMethodDefinition)
                        {
                            tryCastMethod = method;
                            TranslatorCore.LogDebug("Found IL2CPP.TryCast<T>() method");
                            break;
                        }
                    }
                }

                // Fallback: Il2CppObjectBase instance method
                if (tryCastMethod == null)
                {
                    var il2cppObjectBase = Type.GetType("Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase, Il2CppInterop.Runtime");
                    if (il2cppObjectBase != null)
                    {
                        foreach (var method in il2cppObjectBase.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        {
                            if (method.Name == "TryCast" && method.IsGenericMethodDefinition)
                            {
                                tryCastMethod = method;
                                TranslatorCore.LogDebug("Found Il2CppObjectBase.TryCast<T>() method");
                                break;
                            }
                        }
                    }
                }

                il2cppScanAvailable = il2cppTypeOfMethod != null && resourcesFindAllMethod != null;

                // Share IL2CPP methods with TypeHelper for use by other components
                if (il2cppScanAvailable)
                    TypeHelper.SetIL2CPPMethods(il2cppTypeOfMethod, resourcesFindAllMethod,
                        tryCastMethod, tryCastMethod != null && tryCastMethod.IsStatic);

                if (il2cppScanAvailable)
                    TranslatorCore.LogDebug($"IL2CPP scan initialized (TryCast={tryCastMethod != null})");
                else
                    TranslatorCore.LogWarning($"IL2CPP scan not available");
            }
            catch (Exception e)
            {
                TranslatorCore.LogError($"Failed to initialize IL2CPP methods: {e.Message}");
            }
        }

        /// <summary>
        /// Check if IL2CPP scanning is available.
        /// </summary>
        public static bool IsIL2CPPScanAvailable => il2cppScanAvailable;

        #endregion

        #region Translation Callback

        /// <summary>
        /// Callback for when async translation completes. Queues update for main thread.
        /// Called from worker thread - must NOT access Unity objects directly!
        /// </summary>
        public static void OnTranslationComplete(string originalText, string translation, List<object> components)
        {
            if (components == null || components.Count == 0)
            {
                TranslatorCore.LogDebug($"[Apply NONE] no component waited for '{(originalText.Length > 40 ? originalText.Substring(0, 40) : originalText)}' — the scanner's next pass must place it");
                return;
            }

            lock (pendingUpdatesLock)
            {
                pendingUpdates.Enqueue(new PendingUpdate
                {
                    OriginalText = originalText,
                    Translation = translation,
                    Components = components
                });
            }
        }


        /// <summary>
        /// Process pending translation updates on the main thread.
        /// Call this from Update() or scan methods.
        /// </summary>
        public static void ProcessPendingUpdates(float budgetMs = 0f)
        {
            // Protect clone atlases every frame — prevents character purging
            // when multiple cloned fonts share the native font rasterizer
            FontManager.ProtectCloneAtlases();

            // Apply any render-repair space nudges here on the main Update thread (the
            // detection runs in willRenderCanvases; set_text is safer here).
            ApplyPendingNudges();

            // RTL pass 2 for UI.Text: the engine has laid out the measuring form by now — read
            // its break points and write the final per-line visual text (see RtlPresenter).
            long tReflow = Perf.Start();
            TextShaping.RtlPresenter.ProcessPendingReflows();
            // Same pass 2 for UI Toolkit: the elements assigned last tick, once, now that the
            // frame's layout has run for them (the walk keeps whatever is not laid out yet).
            UIToolkitSupport.FinishRecentPending();
            Perf.Stop(Perf.RtlReflow, tReflow);

            // The caret and selection of every input field showing right-to-left text: drawn from
            // the map, the field's own being made transparent (RtlInputFields). Free when no field
            // is presented.
            TextShaping.RtlInputFields.Tick();

            // The mod's pass-level profile, printed from the single tick like everything else.
            Perf.Frame(Time.unscaledDeltaTime);
            Perf.ReportIfDue(Time.realtimeSinceStartup);

            // NOTE: TickRenderWatch runs from FontManager.OnWillRenderCanvases (after the
            // game's per-frame vertex modification), so it reads the ACTUAL rendered state —
            // reading here in Update saw only TMP's un-modified base mesh.

            // Check for stabilized typewriting texts and trigger their translation
            TranslatorCore.Router.ProcessStabilizedTypewriting();

            // The answers held for the game's own tokens, once its frame is over (TextRouter.Tokens)
            TranslatorCore.Router.SettleTokenTexts();

            // 🔴 **The two automatic redraws go through the spread, never one frame** (2026-09-27).
            // They were immediate on the belief that they were cheap once they only rebuilt what
            // changed; measured on a large IL2CPP game, translations landing after a shop list
            // opened cost 5.8 s in ONE frame (9 335 components), and the game went down right
            // after. Same walk, same budget as everything else in the tick.
            //
            // ⚠ **A request waits for the spread under way, it never restarts it.** A new spread
            // replaces the running one from its start: with translations landing every half
            // second, the components at the end of the walk would never be reached. So while one
            // runs, the flags stay up — the discipline of a coalescing flag: any number of events
            // raise it, one cycle acts on it, nothing clears it but the act itself. That is also
            // what the old once-a-second limit was standing in for, with a clock.

            // A font drawn in the background is ready: applied where the translation asks for it,
            // which raises the pending refresh below. The event itself, not a clock.
            FontManager.ApplyReadyCustomFonts();

            // The game's fonts read, a backup extracted in the background: applied here (GameFontFiles).
            GameFontFiles.Tick();

            // Shaped text handed out new glyph names since the last pass: the derived copy is
            // rewritten and its game fonts take it (DerivedFonts) — the naming is the event.
            FontManager.ApplyDerivedFontRewrites();

            // After a font was created or new chars were added to a clone atlas: every component
            // re-rendered with the replacement / updated glyphs. First, being the larger redraw.
            if (_spread == null && FontManager.ConsumePendingRefresh())
            {
                // Too early: no component known yet (scene still loading — issue #21: the single
                // post-creation refresh fired at the splash screen with 0 components, and
                // serialized/I2-localized texts never fire set_text, so the menu never got the
                // font). Kept alive so the pass reruns once components exist.
                if (SpreadRefreshAllText() == 0)
                    FontManager.RearmPendingRefresh();
            }

            // After API translations complete: static components pick up cached translations.
            // The strings may have changed, the glyphs did not.
            if (_spread == null && TranslatorCore.PendingVisualRefresh)
            {
                TranslatorCore.PendingVisualRefresh = false;
                SpreadRefreshAllText(glyphsChanged: false);
            }

            // Direct font-application pass (no text re-set): reaches components whose
            // text is fully static and components activated after scene load (menu
            // intro animations…) that neither set_text nor ForceRefreshAllText cover.
            // Runs every 5s as a safety net, or within ~1s when the TMP font-setter
            // postfix nudges (a component was reverted / assigned by the game — the
            // re-apply is DEFERRED here so we never interleave inside the game's own
            // font+material assignment sequence, which rendered atlas cutouts).
            float nowFonts = Time.realtimeSinceStartup;
            bool nudged = FontManager.ConsumeDirectApplyNudge();
            float directApplyInterval = nudged ? 1f : 5f;
            if (nowFonts - _lastDirectFontApply > directApplyInterval)
            {
                // The UI.Text pass has its own gate (a built clone), so it must not be hidden
                // behind HasActiveReplacements, which only speaks for the TMP side.
                bool tmpPass = FontManager.HasActiveReplacements;
                _lastDirectFontApply = nowFonts;
                if (tmpPass) FontManager.ApplyReplacementsToScene(budgetMs, _scanFrameSw);
                FontManager.ApplyUnityClonesToScene(budgetMs, _scanFrameSw);
            }
            else if (nudged)
            {
                // Too soon this cycle — keep the request for the next one
                FontManager.RearmDirectApplyNudge();
            }

            // Process all pending updates immediately
            while (true)
            {
                PendingUpdate update;
                lock (pendingUpdatesLock)
                {
                    if (pendingUpdates.Count == 0) break;
                    update = pendingUpdates.Dequeue();
                }

                ApplyTranslationToComponents(update.OriginalText, update.Translation, update.Components);
            }
        }

        private static void ApplyTranslationToComponents(string originalText, string translation, List<object> components)
        {
            if (TextTrace.On)
            {
                var ids = new List<long>(components.Count);
                foreach (var c in components) ids.Add(TypeHelper.GetInstanceID(c));
                TextTrace.Arrive(originalText, translation, ids);
            }

            foreach (var comp in components)
            {
                try
                {
                    // Skip destroyed components (IL2CPP proxy still exists but Unity object is gone)
                    if (comp is UnityEngine.Object uobj && uobj == null)
                    { TranslatorCore.LogDebug($"[Apply DEAD] '{(originalText.Length > 40 ? originalText.Substring(0, 40) : originalText)}'"); continue; }

                    // Own UI + mod-UI translation turned OFF: don't apply a late/in-flight translation
                    // result — it would overwrite the English we just restored (the enable/disable race).
                    // Cheap when ON (translate_mod_ui short-circuits). Game text is never affected.
                    if (!TranslatorCore.ShouldTranslateOwnUI && comp is Component ownc && TranslatorCore.IsOwnUI(ownc))
                    { TranslatorCore.LogDebug($"[Apply OWN-UI] comp={TypeHelper.GetInstanceID(comp)} '{(originalText.Length > 40 ? originalText.Substring(0, 40) : originalText)}'"); continue; }

                    string actualText = TypeHelper.GetText(comp);
                    if (actualText == null)
                    { TranslatorCore.LogDebug($"[Apply NO-TEXT] comp={TypeHelper.GetInstanceID(comp)} '{(originalText.Length > 40 ? originalText.Substring(0, 40) : originalText)}'"); continue; }

                    string expectedPreview = originalText.Length > 40 ? originalText.Substring(0, 40) + "..." : originalText;
                    string actualPreview = actualText.Length > 40 ? actualText.Substring(0, 40) + "..." : actualText;

                    // Write, rebuild, or leave alone — decided by the router, from what the component
                    // shows now (Engine/TextRouter.Late). What follows is what each answer takes here.
                    int lateId = TypeHelper.GetInstanceID(comp);
                    var late = TranslatorCore.Router.Late(lateId, comp, actualText, originalText, translation, out string lateText);

                    if (late == TextRouter.LateOutcome.Write)
                    {
                        // Store original before applying translation (enables runtime toggle restoration)
                        StoreOriginalText(comp, originalText);

                        // ⚠ What the router says to write, not the bare translation: for a line
                        // the game lays out itself it is the translation WRAPPED to the game's
                        // width (TextRouter.Fit) — writing `translation` here put every such line
                        // up on one line, out of its box (2026-09-26).
                        TypeHelper.SetText(comp, lateText);

                        int id = TypeHelper.GetInstanceID(comp);

                        if (TypeHelper.IsOfType(comp, TypeHelper.TMP_TextType))
                        {
                            TypeHelper.ForceMeshUpdate(comp);
                            TypeHelper.SetAllDirty(comp);

                            // Watch this component: if a game typewriter reveal re-runs on
                            // our text change and stalls (glyphs stuck invisible), the
                            // render-health watchdog fixes it (space-nudge when it's the
                            // same-length quirk, else alpha repair). Self-gating: healthy /
                            // animated text never trips it (issue #21).
                            // ⚠ Watch the text as DISPLAYED, not as stored: the SetText above
                            // went through the prefix, where the RTL pipeline may have composed
                            // it — registering the logical form would make the line-change check
                            // expire the watch on its first tick (pitfall n°2, 06/08 analysis).
                            RegisterRenderWatch(comp, originalText, TypeHelper.GetText(comp) ?? lateText);
                        }
                        else
                        {
                            // UI.Text (LongYin/clone-atlas) needs the enable toggle to rebind
                            // the CanvasRenderer — untouched path.
                            TypeHelper.ToggleEnabled(comp);
                        }

                        if (id != -1)
                        {
                            TranslatorCore.UpdateSeenText(id, lateText);
                            processedTextHashes[id] = lateText.GetHashCode();
                        }

                        // Counted here and nowhere else: this is the point where a translated
                        // line actually reached the screen. It is what tells the settings panel
                        // whether this player has USED the translation — asking someone to rate
                        // a file they installed thirty seconds ago collects noise, not opinion.
                        TranslatorCore.NoteTranslationShown();

                        TranslatorCore.LogDebug($"[Apply OK] comp={id} {expectedPreview}");
                        TextTrace.Apply(id, "ok", TypeHelper.GetText(comp));
                    }
                    else
                    {
                        // Clear tracking so scanner retries this component on next cycle
                        int skipId = lateId;
                        if (skipId != -1)
                        {
                            processedTextHashes.Remove(skipId);
                            TranslatorCore.ClearSeenText(skipId);
                        }

                        // A page built from parts, rebuilt with this translation in it.
                        if (late == TextRouter.LateOutcome.Reassembled)
                        {
                            try { TypeHelper.SetText(comp, lateText); }
                            catch (Exception ex)
                            {
                                TranslatorCore.LogWarning($"[Apply REASSEMBLE] comp={skipId} could not be written: {ex.GetType().Name}: {ex.Message}");
                            }
                            TranslatorCore.LogDebug($"[Apply REASSEMBLE] comp={skipId} {lateText.Length}c '{(lateText.Length > 40 ? lateText.Substring(0, 40) + "..." : lateText)}'");
                        }
                        TranslatorCore.LogDebug($"[Apply SKIP] comp={skipId} expected='{expectedPreview}' actual='{actualPreview}'");
                        TextTrace.Apply(skipId, late == TextRouter.LateOutcome.Reassembled ? "reassemble" : "skip", TypeHelper.GetText(comp));
                    }
                }
                // 🔴 One component of the game receiving a late answer — the router's decision,
                // the game's setter, its mesh: one that fails must not keep the answer from the
                // others. This was a `catch { }`: every error the router raised while putting a late
                // translation back on screen disappeared here, and the line stayed untranslated
                // with nothing anywhere to say why.
                catch (Exception ex) { Faults.Say("Scanner.ApplyTranslationToComponents", ex, comp?.GetType().Name); }
            }
        }

        // UNIVERSAL RENDER-HEALTH watchdog (issue #21). After we apply a translation to a
        // TMP component, a game typewriter reveal may re-run on the text change and STALL,
        // leaving glyphs stuck invisible (alpha 0) — blank/partial rendering. We watch the
        // per-glyph alpha (via GetRenderHealth) over a short window: while it changes, the
        // reveal is animating (leave it — healthy reveals converge to hidden=0). Once it
        // SETTLES with hidden>0, the reveal froze broken → repair by forcing the glyphs
        // opaque WITHOUT regenerating the mesh (ForceVertexAlphaOpaque), which the game
        // can't undo (no text-changed event fires). Game- and language-agnostic; healthy
        // and continuously-animated text never trip it (hidden 0, or never settles).
        private sealed class RenderWatchEntry
        {
            public object Comp;
            public string FullOrig;    // source text, to compare LENGTH (the reveal quirk)
            public string FullTr;      // current shown translation (detect line change)
            public float Deadline;
            public int LastHidden;     // to detect "settled" (unchanged)
            public float StableSince;  // when LastHidden stopped changing
            public bool Repairing;     // alpha-repair mode (fallback)
            public bool Nudged;        // space-nudge already tried once for this line
            public bool NudgePending;  // watchdog asked; the Update pass applies the set_text
        }
        private static readonly Dictionary<int, RenderWatchEntry> _renderWatch = ForgetByNumber.Tracked(new Dictionary<int, RenderWatchEntry>());
        private const float RenderWatchSeconds = 2.5f;
        private const float RenderSettleSeconds = 0.3f;  // hidden unchanged this long = reveal stopped

        private static void RegisterRenderWatch(object comp, string originalText, string translation)
        {
            int id = TypeHelper.GetInstanceID(comp);
            if (id == -1) return;
            _renderWatch[id] = new RenderWatchEntry
            {
                Comp = comp,
                FullOrig = originalText,
                FullTr = translation,
                Deadline = Time.realtimeSinceStartup + RenderWatchSeconds,
                LastHidden = -1,
                StableSince = Time.realtimeSinceStartup,
                Repairing = false,
                Nudged = false,
                NudgePending = false
            };
        }

        /// <summary>
        /// Apply pending space-nudges on the main Update thread (safer than set_text inside
        /// willRenderCanvases). Appends a space to the shown translation and re-sets it via
        /// our OWN pipeline-bypass so it re-fires the game's reveal on a now-longer text
        /// (which reveals cleanly — see the length-quirk finding, issue #21) without any
        /// re-translation of our own text.
        /// </summary>
        private static void ApplyPendingNudges()
        {
            if (_renderWatch.Count == 0) return;
            foreach (var kvp in _renderWatch)
            {
                var e = kvp.Value;
                if (!e.NudgePending) continue;
                e.NudgePending = false;
                bool dead = e.Comp == null || (e.Comp is UnityEngine.Object uo && uo == null);
                if (dead) continue;
                try
                {
                    string nudged = e.FullTr + " ";
                    TranslatorPatches.BypassTextPrefix = true;
                    try { TypeHelper.SetText(e.Comp, nudged); }
                    finally { TranslatorPatches.BypassTextPrefix = false; }
                    e.FullTr = nudged;          // so the line-change check still matches
                    e.LastHidden = -1;          // re-evaluate the reveal on the nudged text
                    e.StableSince = Time.realtimeSinceStartup;
                    TranslatorCore.LogDebug($"[RenderWatch] comp={kvp.Key} same-length break — nudged (+space) to re-run reveal cleanly");
                }
                // The game's setter, which re-runs its reveal: one that fails keeps its stalled
                // text, and it is said.
                catch (Exception ex) { Faults.Say("Scanner.ApplyPendingNudges", ex, e.Comp.GetType().Name); }
            }
        }

        /// <summary>
        /// Called from FontManager.OnWillRenderCanvases — the last hook before the canvas
        /// draws, AFTER the game's per-frame vertex modification. Detects a settled broken
        /// render (hidden&gt;0 stable) and repairs it in place.
        /// </summary>
        public static void TickRenderWatch()
        {
            if (_renderWatch.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            List<int> expired = null;

            foreach (var kvp in _renderWatch)
            {
                var e = kvp.Value;
                bool dead = e.Comp == null || (e.Comp is UnityEngine.Object uo && uo == null);
                // The DETECTION phase is time-bounded; once REPAIRING we keep going until
                // the line changes, because a stuck reveal re-asserts alpha 0 every frame
                // (transparent case) and would re-hide the text the moment we stop.
                if (dead || (!e.Repairing && now > e.Deadline))
                {
                    (expired ??= new List<int>()).Add(kvp.Key);
                    continue;
                }
                // The reused bubble moved on to another line — stop watching this one.
                if (TypeHelper.GetText(e.Comp) != e.FullTr)
                {
                    (expired ??= new List<int>()).Add(kvp.Key);
                    continue;
                }

                // A nudge was requested but not yet applied by the Update pass — wait.
                if (e.NudgePending) continue;

                try
                {
                    if (!TypeHelper.GetRenderHealth(e.Comp, out int vis, out int hidden))
                        continue;

                    if (e.Repairing)
                    {
                        // Re-force opaque each frame while this line is shown: the game
                        // re-asserts its stuck alpha 0, so we must keep overwriting it as
                        // the last writer before the draw (until the line advances).
                        if (hidden > 0) TypeHelper.ForceVertexAlphaOpaque(e.Comp);
                        continue;
                    }

                    if (hidden != e.LastHidden)
                    {
                        e.LastHidden = hidden;
                        e.StableSince = now;   // still changing → reveal animating
                        continue;
                    }

                    if (hidden > 0 && now - e.StableSince >= RenderSettleSeconds)
                    {
                        // Reveal froze broken. FIRST try the clean fix when the game's
                        // stall is the exact-same-length quirk (see length-quirk finding):
                        // nudge the shown text +1 char so the reveal re-runs on a longer
                        // text and completes on its own — ANIMATION PRESERVED, no override.
                        if (!e.Nudged && e.FullOrig != null && e.FullTr.Length == e.FullOrig.Length)
                        {
                            e.Nudged = true;
                            e.NudgePending = true;   // Update pass applies the set_text
                        }
                        else
                        {
                            // Not the length quirk, or the nudge didn't fix it → fall back
                            // to the alpha repair (transparent case, or leftover scale).
                            if (TypeHelper.ForceVertexAlphaOpaque(e.Comp))
                            {
                                e.Repairing = true;
                                TranslatorCore.LogDebug($"[RenderWatch] comp={kvp.Key} settled broken (hidden={hidden}/{vis}) — forced opaque");
                            }
                        }
                    }
                    else if (hidden == 0 && now - e.StableSince >= RenderSettleSeconds)
                    {
                        // Healthy and settled → nothing to do, stop watching.
                        (expired ??= new List<int>()).Add(kvp.Key);
                    }
                }
                // Reading and forcing the glyphs of a mesh the game animates, every frame, just
                // before the draw: one that fails is said, and dropped from the watch rather than
                // failing again on every frame.
                catch (Exception ex)
                {
                    Faults.Say("Scanner.TickRenderWatch", ex, e.Comp.GetType().Name);
                    (expired ??= new List<int>()).Add(kvp.Key);
                }
            }

            if (expired != null)
                foreach (int id in expired) _renderWatch.Remove(id);
        }

        #endregion

        #region IL2CPP Helpers

        /// <summary>
        /// Try to cast an IL2CPP object to a specific type using a cached TryCast method.
        /// </summary>
        private static object TryCastToType(object obj, MethodInfo typedTryCastMethod)
        {
            if (obj == null || typedTryCastMethod == null) return null;

            // TryCast answers null when the object is not of that type; it throws only when the
            // runtime refuses the call — which is said, since the component is then never reached.
            try
            {
                if (tryCastMethod != null && tryCastMethod.IsStatic)
                    return typedTryCastMethod.Invoke(null, new[] { obj });
                else
                    return typedTryCastMethod.Invoke(obj, null);
            }
            catch (Exception ex) { Faults.Say("Scanner.TryCastToType", ex, typedTryCastMethod.ToString()); }

            return null;
        }

        private static UnityEngine.Object[] FindAllComponentsIL2CPPCached(object il2cppType)
        {
            if (!il2cppScanAvailable || il2cppType == null) return null;

            // ⚠ Not caught here: its caller does, says it and drops this strategy. Caught here, a
            // failure came back as "nothing found" — read as an empty scene, and tried again.
            var result = resourcesFindAllMethod.Invoke(null, new[] { il2cppType });
            if (result == null) return null;

            var asArray = result as UnityEngine.Object[];
            if (asArray == null)
            {
                var enumerable = result as System.Collections.IEnumerable;
                if (enumerable != null)
                {
                    var list = new List<UnityEngine.Object>();
                    foreach (var item in enumerable)
                    {
                        if (item is UnityEngine.Object uobj)
                            list.Add(uobj);
                    }
                    return list.ToArray();
                }
                return null;
            }

            return asArray;
        }

        #endregion

        #region LateUpdate Override (font scale + highlight after Animator)

        private static bool _lateUpdateRunning = false;
        private static Coroutine _lateUpdateCoroutine;
        // Cached component list for LateUpdate (rebuilt periodically, reused per frame)
        private static List<KeyValuePair<int, object>> _lateUpdateComponents;
        private static bool _lateUpdateCacheDirty = true;
        private static float _lateUpdateLastRebuild = 0f;
        private const float LATE_UPDATE_CACHE_INTERVAL = 1f;

        /// <summary>Mark the LateUpdate cache as dirty (call after scan refresh).</summary>
        public static void InvalidateLateUpdateCache() { _lateUpdateCacheDirty = true; }

        /// <summary>
        /// Ensures the per-frame coroutine is running.
        /// Uses a coroutine instead of MonoBehaviour to work on IL2CPP.
        /// </summary>
        public static void EnsureLateUpdateRunner()
        {
            if (_lateUpdateRunning) return;
            try
            {
                _lateUpdateCoroutine = UniverseLib.RuntimeHelper.StartCoroutine(LateUpdateCoroutine());
                _lateUpdateRunning = true;
                TranslatorCore.LogDebug("[Scanner] LateUpdate coroutine started");
            }
            catch (Exception ex)
            {
                TranslatorCore.LogWarning($"[Scanner] Failed to start LateUpdate coroutine: {ex.Message}");
            }
        }

        /// <summary>
        /// Stop the LateUpdate coroutine. Called during shutdown to prevent IL2CPP hangs.
        /// </summary>
        public static void StopLateUpdateRunner()
        {
            if (_lateUpdateCoroutine != null)
            {
                // At shutdown, while the game tears its objects down: said if it refuses.
                try { UniverseLib.RuntimeHelper.StopCoroutine(_lateUpdateCoroutine); }
                catch (Exception ex) { Faults.Say("Scanner.StopLateUpdateRunner", ex); }
                _lateUpdateCoroutine = null;
            }
            _lateUpdateRunning = false;
        }

        private static System.Collections.IEnumerator LateUpdateCoroutine()
        {
            var waitEndOfFrame = new WaitForEndOfFrame();
            while (!TranslatorCore.ShuttingDown)
            {
                yield return waitEndOfFrame;
                OnLateUpdate();
            }
            _lateUpdateRunning = false;
        }

        /// <summary>
        /// Called every LateUpdate (after Animator). Re-applies highlight color
        /// and font scale on components where the game overrides our values.
        /// </summary>
        internal static void OnLateUpdate()
        {
            try
            {
                if (_highlightedFontName == null) return;

                // Don't rebuild cache until types are registered and first scan has run
                if (_registeredTypes.Count == 0 || lastComponentCacheTime == 0f)
                {
                    _lateUpdateCacheDirty = true;
                    return; // wait for scanner to populate
                }
                // Periodically rebuild to catch dynamically created components
                float now = Time.realtimeSinceStartup;
                if (!_lateUpdateCacheDirty && _lateUpdateComponents != null
                    && now - _lateUpdateLastRebuild > LATE_UPDATE_CACHE_INTERVAL)
                    _lateUpdateCacheDirty = true;

                if (_lateUpdateCacheDirty || _lateUpdateComponents == null)
                {
                    _lateUpdateComponents = new List<KeyValuePair<int, object>>();
                    var processedIds = new HashSet<int>();

                    // Scanner cache components
                    foreach (var type in _registeredTypes)
                    {
                        if (type.CachedComponents == null) continue;
                        foreach (var obj in type.CachedComponents)
                        {
                            if (obj == null) continue;
                            // ResolveComponent says its own failures (TryCastToType) and answers null.
                            object component = ResolveComponent(obj, type);
                            if (component == null) continue;
                            int id = TypeHelper.GetInstanceID(component);
                            if (id == -1 || !processedIds.Add(id)) continue;
                            _lateUpdateComponents.Add(new KeyValuePair<int, object>(id, component));
                        }
                    }

                    // Patch-tracked components not in scanner cache
                    // Snapshot to avoid "Collection was modified" if prefix fires during iteration
                    List<KeyValuePair<int, object>> patchedSnapshot;
                    // Written by the text setters' prefixes, on the main thread, as this runs: a copy cannot
                    // meet a write in progress (it used to be caught, and read as "no component").
                    patchedSnapshot = new List<KeyValuePair<int, object>>(TranslatorPatches.PatchedComponentRefs);

                    foreach (var kvp in patchedSnapshot)
                    {
                        if (kvp.Value == null || !processedIds.Add(kvp.Key)) continue;
                        _lateUpdateComponents.Add(kvp);
                    }

                    _lateUpdateCacheDirty = false;
                    _lateUpdateLastRebuild = now;
                }

                // Written by the text setters' prefixes, on the main thread, as this coroutine runs:
                // a copy cannot meet a write in progress (it used to be caught, and read as empty).
                var fontNameSnapshot = new Dictionary<int, string>(TranslatorPatches.FontNameCache);

                foreach (var kvp in _lateUpdateComponents)
                {
                    int id = kvp.Key;
                    object component = kvp.Value;
                    // Destroyed since the list was built: the reference outlives the object.
                    if (component is UnityEngine.Object gone && gone == null) continue;

                    // Get font name from cache or component
                    string fontName;
                    if (!fontNameSnapshot.TryGetValue(id, out fontName) || string.IsNullOrEmpty(fontName))
                    {
                        fontName = TypeHelper.GetFontName(component);
                        if (string.IsNullOrEmpty(fontName)) continue;
                    }

                    string settingsFontName = FontManager.GetSettingsFontName(id, fontName);

                    // Highlight color override (re-apply every frame to beat Animator)
                    if (_highlightedFontName != null)
                    {
                        // Skip own UI
                        var hlComp = component as Component;
                        if (hlComp != null && TranslatorCore.IsOwnUI(hlComp)) continue;

                        bool matches = string.Equals(settingsFontName, _highlightedFontName, StringComparison.OrdinalIgnoreCase)
                            // The same rule as HighlightComponent: a text whose <font> tag names it.
                            || FontManager.ComponentNamesTagFont(id, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _highlightedFontName });
                        // Recorded on first touch: a text that appeared during the highlight was
                        // recoloured here with no colour kept, and stayed grey after it (2026-09-28).
                        RecolourForHighlight(component, id, matches ? _highlightColor : DimColor);
                    }
                }
            }
            // A coroutine run every frame: an exception escaping it would stop it for good. Said,
            // and the next frame tries again.
            catch (Exception ex) { Faults.Say("Scanner.OnLateUpdate", ex); }
        }

        #endregion
    }

}
