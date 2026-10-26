using System;
using System.IO;
using UnityGameTranslator.Core.Engine;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The game's folder and its data folder from Application.dataPath — a macOS bundle included,
    /// where the parent of dataPath is the bundle itself (measured on a macOS VM, 2026-10-26).
    /// </summary>
    internal static class GamePathsChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            string library = Path.Combine("Users", "me", "Steam", "steamapps", "common", "Tap Ninja");
            string mac = Path.Combine(library, "TapNinja.app", "Contents");

            check(GamePaths.GameFolder(mac) == library,
                "macOS: the game's folder is the one holding the bundle",
                "it is the folder Steam's manifest names; the bundle as game folder found no Steam id");

            check(GamePaths.DataFolder(mac) == Path.Combine(library, "TapNinja.app", "Contents", "Resources", "Data"),
                "macOS: the serialised files are in Contents/Resources/Data",
                "the game's own fonts were looked for in Contents, which holds none");

            string windows = Path.Combine("Games", "My Game", "My Game_Data");
            check(GamePaths.GameFolder(windows) == Path.Combine("Games", "My Game") && GamePaths.DataFolder(windows) == windows,
                "Windows and Linux: unchanged — the parent of <Game>_Data, and <Game>_Data itself", "");

            string notABundle = Path.Combine("Games", "Contents");
            check(GamePaths.BundleOf(notABundle) == null && GamePaths.GameFolder(notABundle) == "Games",
                "a data folder that happens to be called Contents is not a bundle", "only <name>.app/Contents is");
        }
    }
}
