using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// What was answered for a text, kept so the same text asked again costs a table read — and kept in a way that does
    /// not grow with the numbers a game changes.
    ///
    /// 🔴 A text that holds a number the game changes (a clock, hit points, gold) is a new text at each value and none comes
    /// back: kept under its own text, a thousand values would be a thousand entries for ever (a session of hours: the
    /// ordinary leak). Such a text is kept under its SHAPE — its numbers lifted into slots, the key's own form
    /// (<c>Common.KeyShape</c>) — as the last text asked of that shape with its answer: a thousand values are one entry.
    /// A text with no number is kept under itself, as it was.
    ///
    /// Said to forget by whoever knows the texts are over: the file changing (<see cref="Clear"/>), a scene change, the
    /// reveal of a component moving past a frame (<see cref="Remove"/>) — no ceiling in number, no delay.
    /// Pure by contract: linked by Core.Checks. Not thread-safe: the owner holds its own lock.
    /// </summary>
    internal sealed class ShapedMemo<T>
    {
        private readonly Dictionary<string, T> _whole = new Dictionary<string, T>(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Text, T Value)> _byShape = new Dictionary<string, (string, T)>(StringComparer.Ordinal);

        public int Count => _whole.Count + _byShape.Count;

        public bool TryGet(string text, out T value)
        {
            string shape = Common.KeyShape.Of(text, true, out var numbers);
            if (numbers.Count == 0) return _whole.TryGetValue(text, out value);
            if (_byShape.TryGetValue(shape, out var last) && last.Text == text) { value = last.Value; return true; }
            value = default(T);
            return false;
        }

        public void Set(string text, T value)
        {
            string shape = Common.KeyShape.Of(text, true, out var numbers);
            if (numbers.Count == 0) _whole[text] = value;
            else _byShape[shape] = (text, value);
        }

        /// <summary>This text will not be asked again: forgotten (a shape is forgotten only when it holds this very text).</summary>
        public void Remove(string text)
        {
            string shape = Common.KeyShape.Of(text, true, out var numbers);
            if (numbers.Count == 0) _whole.Remove(text);
            else if (_byShape.TryGetValue(shape, out var last) && last.Text == text) _byShape.Remove(shape);
        }

        public void Clear() { _whole.Clear(); _byShape.Clear(); }
    }
}
