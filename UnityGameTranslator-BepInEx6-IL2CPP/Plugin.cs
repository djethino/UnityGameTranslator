using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityGameTranslator.Core;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;

namespace UnityGameTranslator.BepInEx6IL2CPP
{
    [BepInPlugin("com.community.unitygametranslator", "UnityGameTranslator", PluginInfo.Version)]
    public class Plugin : BasePlugin
    {
        private static Plugin Instance;
        private static Harmony harmony;

        private class BepInEx6IL2CPPAdapter : IModLoaderAdapter
        {
            private readonly ManualLogSource logger;
            private readonly string pluginPath;

            public BepInEx6IL2CPPAdapter(ManualLogSource logger)
            {
                this.logger = logger;
                this.pluginPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            }

            public void LogInfo(string message) => logger.LogInfo(message);
            public void LogWarning(string message) => logger.LogWarning(message);
            public void LogError(string message) => logger.LogError(message);
            public string GetPluginFolder() => pluginPath;
            public string ModLoaderType => "BepInEx6-IL2CPP";
            public bool IsIL2CPP => true;

            /// <inheritdoc />
            public void OnWorkerThreadStarted()
            {
                // ⚠ The catch is a process boundary, not a way of not knowing: a thread that
                // failed to attach will abort the process natively later, so the one chance
                // anybody has of learning why is this line.
                try
                {
                    IL2CPP.il2cpp_thread_attach(IL2CPP.il2cpp_domain_get());
                    logger.LogInfo("[Worker] Thread attached to the IL2CPP GC domain");
                }
                catch (Exception ex)
                {
                    logger.LogWarning($"[Worker] Could not attach the thread to the IL2CPP GC: {ex.Message}");
                }
            }

            /// <inheritdoc />
            /// <remarks>The .NET BepInEx ships beside the game (its dotnet folder), not the game's libraries.</remarks>
            public UnityGameTranslator.Net.Http.IHttpTransport HttpTransport { get; } = new UnityGameTranslator.Shared.PlatformHttpTransport();
        }

        public override void Load()
        {
            Instance = this;
            harmony = new Harmony("com.community.unitygametranslator");

            // Before anything registers a type: that is when Il2CppInterop reads the module list and locates its hooks.
            MacInteropBridge.Apply(harmony, Log);

            // UniverseLib is now embedded in this assembly via ILRepack — no pre-load needed.
            // Core's UniverseLib.Mono compile-time reference was rewritten to UniverseLib.BIE.IL2CPP.Interop
            // by the Cecil pre-merge step, so the runtime resolves types directly to the merged assembly.

            TranslatorCore.Initialize(new BepInEx6IL2CPPAdapter(Log));
            TranslatorCore.OnTranslationComplete = TranslatorScanner.OnTranslationComplete;

            // Initialize IL2CPP scanning support
            TranslatorScanner.InitializeIL2CPP();

            // Initialize UI in a separate method to ensure AssemblyResolve is active
            // before the JIT tries to resolve UniverseLib types
            InitializeUI();

            int patchCount = TranslatorPatches.ApplyAll((target, prefix, postfix) =>
            {
                harmony.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(postfix) : null);
            });
            Log.LogInfo($"Applied {patchCount} Harmony patches");

            // Register IL2CPP update component
            ClassInjector.RegisterTypeInIl2Cpp<TranslatorUpdateBehaviour>();
            var go = new GameObject("UnityGameTranslator_Updater");
            GameObject.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<TranslatorUpdateBehaviour>();

            Log.LogInfo("BepInEx 6 IL2CPP version loaded");
        }

        /// <summary>
        /// Separate method to initialize UI after AssemblyResolve hook is active.
        /// NoInlining ensures JIT doesn't try to resolve UniverseLib types until this method is called.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InitializeUI()
        {
            UnityGameTranslator.Core.UI.TranslatorUIManager.Initialize();
        }

        public class TranslatorUpdateBehaviour : MonoBehaviour
        {
            private string lastSceneName = "";
            private string previousSceneName = "";

            void Update()
            {
                // Per-frame tick (drain main-thread queue + scan) is centralized in
                // TranslatorUIManager.MainTickLoop — no need to call OnUpdate/Scan here.
                // We only keep the scene-change detector below; IL2CPP doesn't fire the
                // SceneManager.sceneLoaded delegate reliably for all games, so we poll.
                var activeScene = SceneManager.GetActiveScene();
                if (activeScene.name != lastSceneName)
                {
                    // Scene changed — the previous scene was effectively "unloaded"
                    if (!string.IsNullOrEmpty(previousSceneName))
                    {
                        TranslatorCore.OnSceneUnloaded(previousSceneName);
                    }
                    previousSceneName = lastSceneName;
                    lastSceneName = activeScene.name;
                    TranslatorCore.OnSceneChanged(activeScene.name);
                }
            }

            void OnApplicationQuit()
            {
                TranslatorCore.OnShutdown();
            }
        }
    }
}
