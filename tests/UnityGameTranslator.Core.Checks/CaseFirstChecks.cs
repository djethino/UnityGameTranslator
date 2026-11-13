using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The case of a letter: the FIRST letter of a text is the socle's (<see cref="Casing"/>, one definition for
    /// the mod, the Manager and the site) and a WHOLE text's is the mod's own table beside it (the display rung
    /// « case » puts a translation in the case the game shows). Both are the same Unicode, and agree where they overlap.
    /// </summary>
    internal static class CaseFirstChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            TheSocleIsTheOnlyFirstLetter(check);
            OneUnicode(check);
            TheTwoAgree(check);
            WholeTexts(check);
        }

        private static void TheSocleIsTheOnlyFirstLetter(Action<bool, string, string> check)
        {
            check(Casing.UpperFirst("pièce d'étoile") == "Pièce d'étoile" && Casing.LowerFirst("Pièce") == "pièce"
                  && Casing.UpperFirst("ǆemal") == "ǅemal" && Casing.UpperFirst("ßeta") == "Sseta",
                "the first letter of a text is the socle's: titlecase, then uppercase, unconditional only", "one definition for three products");

            string core = Find("UnityGameTranslator.Core");
            if (core == null) { check(false, "the Core's source is found", "this check reads it"); return; }
            var own = new Regex(@"UnicodeInfo\.(UpperFirst|LowerFirst)");
            string found = null;
            foreach (var path in Directory.GetFiles(core, "*.cs", SearchOption.AllDirectories))
            {
                if (path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
                int n = 0;
                foreach (string line in File.ReadLines(path))
                {
                    n++;
                    if (line.TrimStart().StartsWith("//")) continue;
                    if (own.IsMatch(line)) found = Path.GetFileName(path) + ":" + n;
                }
            }
            check(found == null, "the mod holds no first-letter case of its own" + (found == null ? "" : " — " + found),
                "a second definition is how the three products would come to disagree about a link's case");
        }

        private static void OneUnicode(Action<bool, string, string> check)
        {
            check(Casing.UnicodeVersion == ShapingTables.UnicodeVersion && CaseTables.UnicodeVersion == ShapingTables.UnicodeVersion,
                $"the socle's case table ({Casing.UnicodeVersion}), the mod's ({CaseTables.UnicodeVersion}) and its shaping tables ({ShapingTables.UnicodeVersion}) are one Unicode",
                "one version for every table of the project, moved to in all of them at once");
        }

        // Over the whole code space: the whole-text lower case of ONE letter is what the socle gives for the first letter of a text.
        private static void TheTwoAgree(Action<bool, string, string> check)
        {
            int checkedLetters = 0;
            string first = null;
            for (int cp = 0; cp < 0x110000 && first == null; cp++)
            {
                if (cp >= 0xD800 && cp <= 0xDFFF) continue;
                string letter = char.ConvertFromUtf32(cp);
                checkedLetters++;
                if (UnicodeInfo.ToLower(letter) != Casing.LowerFirst(letter)) first = "U+" + cp.ToString("X4");
            }
            check(first == null, $"the whole-text lower case and the socle's first-letter lower case agree on all {checkedLetters} code points" + (first == null ? "" : ", not on " + first),
                "the same mapping, from the same files: two tables that drifted would answer a link and a case rung differently");
        }

        private static void WholeTexts(Action<bool, string, string> check)
        {
            check(UnicodeInfo.ToUpper("Straße") == "STRASSE" && UnicodeInfo.ToLower("ÉCOLE") == "école"
                  && UnicodeInfo.ToUpper("ωραίο") == "ΩΡΑΊΟ" && UnicodeInfo.ToUpper("\U00010428x") == "\U00010400X",
                "a whole text in capitals or in small letters, letter by letter, a letter outside the first plane read as one",
                "the unconditional mappings of the pinned Unicode");
            check(UnicodeInfo.ToUpper("星の硬貨") == "星の硬貨" && UnicodeInfo.ToLower(null) == null && UnicodeInfo.ToUpper("") == "",
                "a script with no case, no text, an empty text: returned as they are", "nothing thrown");
            string small = "plain";
            check(ReferenceEquals(UnicodeInfo.ToLower(small), small), "a text that needs no change is returned as it is, nothing allocated", "the lookup runs on every text the game writes");
        }

        private static string Find(string folder)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, folder);
                if (Directory.Exists(Path.Combine(candidate, "UI"))) return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
