using System;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The first letter of a text written as a capital or as a small letter — what a link's case asks for —
    /// from the Unicode the mod is generated from, never the game's runtime and never a language's rule.
    /// </summary>
    internal static class CaseFirstChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            check(UnicodeInfo.UpperFirst("pièce d'étoile") == "Pièce d'étoile" && UnicodeInfo.LowerFirst("Pièce") == "pièce",
                "a Latin word changes its first letter and nothing else", "the ordinary case");
            check(UnicodeInfo.UpperFirst("élan") == "Élan" && UnicodeInfo.UpperFirst("ωραίο") == "Ωραίο" && UnicodeInfo.UpperFirst("мир") == "Мир",
                "an accented, a Greek and a Cyrillic first letter", "no list of scripts: the table says");
            check(UnicodeInfo.UpperFirst("ǆemal") == "ǅemal" && UnicodeInfo.LowerFirst("Ǆemal") == "ǆemal",
                "a digraph takes its TITLECASE as a capital, not its uppercase", "Unicode's first-letter form is « ǅ », not « Ǆ »");
            check(UnicodeInfo.UpperFirst("ßeta") == "Sseta", "a letter whose capital is two letters gives both", "SpecialCasing's unconditional mapping");
            check(UnicodeInfo.UpperFirst("\U00010428x") == "\U00010400x" && UnicodeInfo.LowerFirst("\U00010400X") == "\U00010428X",
                "a letter outside the first plane is read as one, a surrogate pair never cut", "a half pair would be a broken string");
            check(UnicodeInfo.UpperFirst("星の硬貨") == "星の硬貨" && UnicodeInfo.LowerFirst("星の硬貨") == "星の硬貨"
                  && UnicodeInfo.UpperFirst("3 pièces") == "3 pièces" && UnicodeInfo.UpperFirst("") == "" && UnicodeInfo.UpperFirst(null) == null,
                "a script with no case, a digit, an empty text: returned as they are", "nothing to special-case, nothing thrown");
            check(UnicodeInfo.UpperFirst("ıx") == "Ix" && UnicodeInfo.LowerFirst("Ix") == "ix",
                "no language's own rule: dotless i gives I, I gives i", "Turkish is a language's rule, and the mod holds none");
            check(CaseTables.UnicodeVersion == "18.0.0", "the table is of the Unicode every other table of the mod is of",
                "one version for all of them, moved together");
        }
    }
}
