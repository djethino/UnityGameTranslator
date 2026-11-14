using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Items of known width dealt into rows within a width: uGUI has nothing that wraps (a horizontal group runs off the edge, a grid
    /// has cells of one size), so a strip of chips or pills is MEASURED and dealt. Pure by contract (linked by Core.Checks): the rule
    /// is here, the measuring and the building are the component's.
    /// </summary>
    internal static class RowPacking
    {
        /// <summary>
        /// The row each item goes on, from 0. An item starts a new row when it does not fit what is left of the current one; an item
        /// wider than the whole width stands alone on its row rather than being shrunk (still readable, where a squeezed one is not).
        /// </summary>
        public static int[] Rows(IReadOnlyList<float> widths, float available, float gap)
        {
            var rows = new int[widths.Count];
            int row = -1;
            float used = 0f;
            for (int i = 0; i < widths.Count; i++)
            {
                float width = widths[i];
                if (row < 0 || (used > 0f && used + gap + width > available)) { row++; used = 0f; }
                rows[i] = row;
                used += (used > 0f ? gap : 0f) + width;
            }
            return rows;
        }
    }
}
