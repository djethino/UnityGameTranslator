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
        /// <summary>
        /// The pills of a row (<see cref="EditorEdit.Pills"/>: the links, then the places proposed), rebuilt into <paramref name="host"/>.
        /// <paramref name="pressed"/> is told the pill's position in the list given; what a press means is the panel's.
        /// </summary>
        public static void Rebuild(Host host, IReadOnlyList<EditorPill> pills, float availableWidth, Action<int> pressed)
        {
            host.Clear();
            var badges = new List<Badge>();
            foreach (var pill in pills)
                badges.Add(new Badge
                {
                    Text = pill.Text,
                    Tone = pill.Tone,
                    Kind = BadgeKind.Origin,   // (the strip reads the tone and the text; the kind belongs to the badges of a translation)
                    Tip = pill.Tip,
                });
            host.Visible = badges.Count > 0;
            if (badges.Count == 0) return;
            BadgeStrip.CreatePressable(host, "PassagePills", badges, availableWidth, pressed);
        }
    }
}
