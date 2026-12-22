using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core.Engine
{
    /// <summary>
    /// What each text component would hold without the mod, beside what it holds now — so a game that
    /// reads its text back can be given its own (the « Return original text to the game » setting).
    ///
    /// 🔴 Kept at the door the text is WRITTEN through, never rebuilt: a game compares what it reads
    /// with its own line character for character, and the router's idea of a source is a
    /// reconstruction for an assembled text.
    ///
    /// ⚠ The original is handed back only while the component still holds exactly what was written for
    /// it. Anything else on it came by a door the mod does not see, and is the game's own business.
    /// ⚠ Pure: no Unity — held by GameTextPairsChecks. Main thread only, like the writes it follows.
    /// </summary>
    internal sealed class GameTextPairs
    {
        private struct Pair { public string Original, Shown; }

        private readonly Dictionary<long, Pair> _byId = new Dictionary<long, Pair>();

        internal int Count => _byId.Count;

        /// <summary>The game wrote <paramref name="game"/>, and <paramref name="shown"/> is what went to the component.</summary>
        internal void GameWrote(long id, string game, string shown) => Keep(id, game, shown);

        /// <summary>
        /// The mod wrote by itself — a late translation, a reflow, a restoration — over
        /// <paramref name="before"/>. Whatever the component stood for, it still stands for.
        /// </summary>
        internal void ModWrote(long id, string before, string shown) => Keep(id, ForGame(id, before), shown);

        /// <summary>What a game reading <paramref name="held"/> on this component is given.</summary>
        internal string ForGame(long id, string held) =>
            held != null && _byId.TryGetValue(id, out var pair) && string.Equals(pair.Shown, held, StringComparison.Ordinal)
                ? pair.Original : held;

        internal void Forget(long id) => _byId.Remove(id);

        private void Keep(long id, string original, string shown)
        {
            // Nothing between the two: the component speaks for itself.
            if (original == null || shown == null || string.Equals(original, shown, StringComparison.Ordinal)) _byId.Remove(id);
            else _byId[id] = new Pair { Original = original, Shown = shown };
        }
    }
}
