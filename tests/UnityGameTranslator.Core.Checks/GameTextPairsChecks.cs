using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityGameTranslator.Core.Engine;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// A game that compares the text of its component with its own line before moving on. Sequences,
    /// as a game and the mod write them.
    /// </summary>
    internal static class GameTextPairsChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            const long id = 7;

            var p = new GameTextPairs();
            p.GameWrote(id, "你好", "Bonjour");
            check(p.ForGame(id, "Bonjour") == "你好", "the game reads its own line back",
                "the defect itself: it compared the translation with its line and waited for ever");
            check(p.ForGame(id + 1, "Bonjour") == "Bonjour", "another component is left alone",
                "the pair belongs to one component");

            p = new GameTextPairs();
            p.GameWrote(id, "你好", "你好");
            p.ModWrote(id, "你好", "Bonjour");
            check(p.ForGame(id, "Bonjour") == "你好", "a translation that arrives late keeps the game's line",
                "an AI answer is written by the mod, seconds after the game");
            p.ModWrote(id, "Bonjour", "Bon-\njour");
            check(p.ForGame(id, "Bon-\njour") == "你好", "written again by the mod, still the game's line",
                "a reflow would have made the translation the original");
            p.ModWrote(id, "Bon-\njour", "你好");
            check(p.Count == 0, "put back to the original, nothing is kept", "translation turned off");

            p = new GameTextPairs();
            p.GameWrote(id, "你", "B");
            p.GameWrote(id, "你好", "Bonjour");
            check(p.ForGame(id, "Bonjour") == "你好", "letter by letter, the last write counts",
                "a reveal ends on the whole line");

            p.GameWrote(id, "42", "42");
            check(p.ForGame(id, "42") == "42" && p.ForGame(id, "Bonjour") == "Bonjour", "an untranslated write ends the pair",
                "the component was reused for another text");

            p = new GameTextPairs();
            p.GameWrote(id, "你好", "Bonjour");
            check(p.ForGame(id, "Score 12") == "Score 12", "a text that came by another door is the game's",
                "handing back the previous line would be a lie");

            p.Forget(id);
            check(p.Count == 0, "a destroyed component is forgotten", "its number can be given to another");

            // The mod's own door: a direct read gets the game's original, a direct write is taken for
            // the game's. What stays direct writes an original back, or is of a kind never hooked (tk2d, NGUI).
            string core = FontAtlasChecks.FindCoreFolder();
            if (core == null) { check(false, "the Core's sources are found", "this check reads them"); return; }
            var direct = Directory.GetFiles(core, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                .Where(f => Path.GetFileName(f) != "TypeHelper.cs" && Path.GetFileName(f) != "UIToolkitSupport.cs")
                .Select(f => (Name: Path.GetFileName(f), Count: Regex.Matches(File.ReadAllText(f), @"\b(textProp|TextProp|LabelText)\??\.(GetValue|SetValue)\(").Count))
                .Where(f => f.Count > 0).OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"{f.Name} {f.Count}");
            string found = string.Join(", ", direct);
            check(found == "TranslatorPatches.cs 4, TranslatorScanner.cs 4", "a component's text is read and written by TypeHelper", found);
        }
    }
}
