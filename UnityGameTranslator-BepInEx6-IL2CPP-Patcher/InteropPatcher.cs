using BepInEx.Preloader.Core.Patching;
using HarmonyLib;

namespace UnityGameTranslator.BepInEx6IL2CPP.Patcher
{
    /// <summary>
    /// Runs before BepInEx's chainloader, and that is its whole reason to exist: BepInEx registers a type in IL2CPP for
    /// its relay of Unity's log before it loads any plugin, so a correction made by the plugin comes too late.
    /// It patches no game assembly.
    /// </summary>
    [PatcherPluginInfo("com.community.unitygametranslator.interop", "UnityGameTranslator Interop", PluginInfo.Version)]
    public class InteropPatcher : BasePatcher
    {
        public override void Initialize() =>
            InteropBridge.Apply(new Harmony("com.community.unitygametranslator.interop"), Log);
    }
}
