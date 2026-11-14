using System;
using UnityGameTranslator.Core;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>Items dealt into rows by what they measure (<see cref="RowPacking"/>): the rule the badge strip and the pills share.</summary>
    internal static class RowPackingChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            bool Is(float[] widths, float available, float gap, params int[] expected)
            {
                var rows = RowPacking.Rows(widths, available, gap);
                if (rows.Length != expected.Length) return false;
                for (int i = 0; i < rows.Length; i++) if (rows[i] != expected[i]) return false;
                return true;
            }
            check(Is(new float[0], 100, 5), "nothing to deal makes no row", "an empty strip leaves no band");
            check(Is(new float[] { 30, 30, 30 }, 100, 5, 0, 0, 0), "items that fit stand on one row", "30 + 5 + 30 + 5 + 30 = 100");
            check(Is(new float[] { 30, 30, 31 }, 100, 5, 0, 0, 1), "the item that does not fit what is left starts the next row", "101 > 100");
            check(Is(new float[] { 30, 200, 30 }, 100, 5, 0, 1, 2), "an item wider than the width stands alone on its row, never shrunk", "the one before and the one after each get their own row");
            check(Is(new float[] { 200, 30, 30 }, 100, 5, 0, 1, 1), "and the first item may be the wide one", "the rest follow on the next row");
            check(Is(new float[] { 60, 40, 60, 40 }, 105, 5, 0, 0, 1, 1), "rows are filled in order, never reordered to fit better", "a narrow item never jumps back to an earlier row");
            check(Is(new float[] { 0, 0, 0 }, 10, 5, 0, 0, 0), "items of no width never open a row of their own", "nothing measured, nothing to wrap");
        }
    }
}
