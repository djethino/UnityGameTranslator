using System;
using System.IO;

namespace UnityGameTranslator.Core.Engine
{
    /// <summary>
    /// The game's folder and its data folder, from what Unity reports as <c>Application.dataPath</c>.
    ///
    /// 🍎 On Windows and Linux that is <c>&lt;Game&gt;_Data</c>, beside the executable: its parent is the
    /// game's folder and it holds the serialised files. On macOS it is <c>&lt;Game&gt;.app/Contents</c>
    /// (Unity's documentation, measured 2026-10-26): the game's folder is the one holding the bundle —
    /// where the loaders sit, and the folder Steam names in its manifest — and the serialised files are
    /// in <c>Contents/Resources/Data</c>. Taking the parent there named the bundle as the game's folder:
    /// no Steam id found ("Steam ID: none"), and the game's own fonts looked for in the wrong place.
    ///
    /// The same layout UGT Manager reads from the other side (Detection/MacBundle).
    /// ⚠ Pure: no Unity — the caller passes Application.dataPath. Held by GamePathsChecks.
    /// </summary>
    internal static class GamePaths
    {
        /// <summary>The bundle, when <paramref name="dataPath"/> is a macOS one (<c>&lt;Game&gt;.app/Contents</c>); null otherwise.</summary>
        internal static string BundleOf(string dataPath)
        {
            if (string.IsNullOrEmpty(dataPath)) return null;

            string trimmed = dataPath.TrimEnd('/', '\\');
            if (!string.Equals(Path.GetFileName(trimmed), "Contents", StringComparison.Ordinal)) return null;

            string bundle = Path.GetDirectoryName(trimmed);
            return bundle != null && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? bundle : null;
        }

        /// <summary>The game's folder: the one holding the executable, or the bundle on macOS.</summary>
        internal static string GameFolder(string dataPath)
        {
            if (string.IsNullOrEmpty(dataPath)) return null;
            string bundle = BundleOf(dataPath);
            return Path.GetDirectoryName(bundle ?? dataPath.TrimEnd('/', '\\'));
        }

        /// <summary>The folder holding the serialised files (globalgamemanagers, data.unity3d, Managed/).</summary>
        internal static string DataFolder(string dataPath)
        {
            string bundle = BundleOf(dataPath);
            return bundle == null ? dataPath : Path.Combine(Path.Combine(Path.Combine(bundle, "Contents"), "Resources"), "Data");
        }
    }
}
