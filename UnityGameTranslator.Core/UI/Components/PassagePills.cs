using System;
using System.Collections.Generic;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.UI.Components
{
    /// <summary>
    /// One pill for each passage of the sentence that comes from a term (<see cref="LinePassage"/>): its words, pressable. A pill is a
    /// chip of the strip the status card uses (<see cref="BadgeStrip.CreatePressable"/>), measured at its own font and dealt to as many lines as
    /// the room asks (<see cref="RowPacking"/>) — a long sentence with many links wraps, it is never cut. The panel that holds it knows
    /// what a press means; this only draws and says WHICH pill.
    /// </summary>
    internal static class PassagePills
    {
        /// <summary>The words a pill shows are cut here: a passage of a whole sentence would be a pill the size of the row.</summary>
        private const int LongestWords = 24;

        /// <summary>The tooltip of a pill: the site's word for a place that is a link (<c>editor.line_linked</c>, held to <c>spec/wording.json</c> by a check).</summary>
        internal const string LinkedTip = "Linked";

        /// <summary>
        /// The pills of a preview, rebuilt into <paramref name="host"/>. <paramref name="selected"/> is the passage that is open (its
        /// pill is lit), or -1. <paramref name="pressed"/> is told the passage's index in <see cref="LinePreview.Passages"/>.
        /// </summary>
        public static void Rebuild(Host host, LinePreview preview, int selected, float availableWidth, Action<int> pressed)
        {
            host.Clear();
            var badges = new List<Badge>();
            var indices = new List<int>();
            foreach (var passage in preview.Passages)
            {
                string words = EditorEdit.Words(preview, passage);
                if (words.Length > LongestWords) words = words.Substring(0, LongestWords - 1) + "…";
                badges.Add(new Badge
                {
                    Text = string.IsNullOrEmpty(words) ? passage.Term ?? "?" : words,
                    Tone = passage.Index == selected ? BadgeTone.Good : passage.View.Pending ? BadgeTone.Attention : BadgeTone.Plain,
                    Kind = BadgeKind.Origin,   // (the strip reads the tone and the text; the kind belongs to the badges of a translation)
                    Tip = LinkedTip,
                });
                indices.Add(passage.Index);
            }
            host.Visible = badges.Count > 0;
            if (badges.Count == 0) return;
            BadgeStrip.CreatePressable(host, "PassagePills", badges, availableWidth, i => pressed(indices[i]));
        }
    }
}
