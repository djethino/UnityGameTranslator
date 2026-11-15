using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>Which letters a copy of a dynamic font asks its source for (Engine/LinesLetters): never one the source already holds.</summary>
    internal static class LinesLettersChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            string Say(IEnumerable<uint> codes) => string.Concat(codes.Select(c => (char)c));
            var source = new HashSet<uint>("V".Select(c => (uint)c));
            var copy = new HashSet<uint>("Sy".Select(c => (uint)c));
            var wanted = "VSync".Select(c => (uint)c).ToList();

            // 'V' is in the source (the game drew it), 'S' and 'y' are in the copy: only 'n' and 'c' are new to both
            var ask = LinesLetters.ToAsk(wanted, copy.Contains, source.Contains);
            check(Say(ask) == "nc", "a letter the source already holds, or the copy, is not asked of the source", Say(ask));

            // an asking that throws on a letter the font holds (some TMP versions) is never made on one
            var font = new HashSet<uint>(source);
            bool threw = false;
            foreach (uint code in ask) if (!font.Add(code)) threw = true;
            check(!threw && font.IsSupersetOf(wanted.Where(c => !copy.Contains(c))),
                "asking only those letters never meets a letter twice, and the font ends up with every letter the copy lacks", Say(font.OrderBy(c => c)));

            check(LinesLetters.ToAsk(new uint[] { 'a', 'a', 'b' }, _ => false, _ => false).Count == 2,
                "a letter seen twice in one text is asked once", "ab");
            check(LinesLetters.ToAsk(new uint[0], _ => false, _ => false).Count == 0, "nothing wanted, nothing asked", "");
            check(Say(LinesLetters.ToAsk("zyx".Select(c => (uint)c), _ => false, _ => false)) == "zyx", "the order of the text is kept", "zyx");
            bool refused = false;
            try { LinesLetters.ToAsk(null, _ => false, _ => false); } catch (ArgumentNullException) { refused = true; }
            check(refused, "no list of letters is an error, not an empty answer", "ArgumentNullException");
        }
    }
}
