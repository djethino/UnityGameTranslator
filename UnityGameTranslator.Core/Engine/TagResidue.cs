using System.Text.RegularExpressions;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// An EMPTY element — a tag immediately followed by its own closing tag, nothing between — at the very end or the very start of a
    /// text, the residue of an animation that uncovered the text by moving a tag along it (`Can you help?<color=#00000000></color>`): not a
    /// word of the game, and a text with it and the same text without it are one text. Pure.
    ///
    /// 🔴 **No tag and no game is named**: an element is what XML-like markup says it is, whatever its name or its attributes. Only edges:
    /// an empty element in the middle of a text separates two words of it and is not touched.
    /// </summary>
    internal static class TagResidue
    {
        private const string Element = @"<([^<>/\s=]+)(?:[\s=][^<>]*)?></\1>";
        private static readonly Regex AtHead = new Regex(@"\A(?:" + Element + @")+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex AtTail = new Regex(@"(?:" + Element + @")+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>The text cannot hold an empty element: asked first by whoever calls on every text.</summary>
        public static bool CannotHold(string text) => string.IsNullOrEmpty(text) || text.IndexOf("></", System.StringComparison.Ordinal) < 0;

        /// <summary>
        /// The text without the empty elements at its edges, and what they were. False when there are none, or when nothing else is left
        /// (a text that is only an empty element has no words to be the same as).
        /// </summary>
        public static bool Split(string text, out string head, out string bare, out string tail)
        {
            head = tail = string.Empty;
            bare = text;
            if (CannotHold(text)) return false;

            int start = 0, end = text.Length;
            var h = AtHead.Match(text);
            if (h.Success) { head = h.Value; start = h.Length; }
            var t = AtTail.Match(text, start);
            if (t.Success) { tail = t.Value; end = t.Index; }
            if (end <= start) { head = tail = string.Empty; return false; }
            if (head.Length == 0 && tail.Length == 0) return false;

            bare = text.Substring(start, end - start);
            return true;
        }

        /// <summary>The text itself, or without its empty elements at the edges.</summary>
        public static string Core(string text) => Split(text, out _, out string bare, out _) ? bare : text;

        /// <summary>The words dressed again with the edges a text had.</summary>
        public static string Dress(string words, string head, string tail) => head + words + tail;
    }
}
