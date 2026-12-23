using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;

public static class GridActions
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
    public static object Execute(AutomationElement element, string action, int[] rows, int[] columns, bool append)
    {
        if (!element.IsEnabled) throw new InvalidOperationException("The grid is disabled.");
        var grid = element.Patterns.Grid.PatternOrDefault ?? throw new InvalidOperationException("GridPattern is required.");
        if (rows.Length == 0 || rows.Length > 20 || rows.Any(r => r < 0 || r >= grid.RowCount.Value))
            throw new ArgumentOutOfRangeException(nameof(rows), "Select 1–20 valid rows.");
        rows = rows.Distinct().Order().ToArray();
        bool rowAction = action is "select-rows" or "delete-rows";
        if (!rowAction && (columns.Length == 0 || columns.Any(c => c < 0 || c >= grid.ColumnCount.Value) ||
            (long)columns.Length * rows.Length > 100))
            throw new ArgumentOutOfRangeException(nameof(columns), "Select up to 100 valid cells.");
        var targets = new List<AutomationElement>();
        foreach (int row in rows) {
            if (rowAction) {
                var cell = grid.GetItem(row, 0);
                var parent = cell.Parent;
                if (parent == null || (parent.Patterns.SelectionItem.PatternOrDefault == null && parent.Patterns.LegacyIAccessible.PatternOrDefault == null))
                    throw new InvalidOperationException("This grid does not expose row selection.");
                // RowAccessibleObject.TakeSelection only changes CurrentCell.
                // The row header implements actual exclusive row selection.
                var header = parent.FindFirstChild();
                var headerLegacy = header?.Patterns.LegacyIAccessible.PatternOrDefault;
                targets.Add(headerLegacy != null && Convert.ToUInt32(headerLegacy.Role.Value) == 26 ? header! : parent);
            } else {
                foreach (int column in columns.Distinct()) targets.Add(grid.GetItem(row, column));
            }
        }
        if (action == "toggle-cells") {
            if (targets.Any(t => t.Patterns.Toggle.PatternOrDefault == null))
                throw new InvalidOperationException("At least one cell does not expose TogglePattern.");
            foreach (var target in targets) target.Patterns.Toggle.Pattern.Toggle();
            return new { success = true, toggled = targets.Count };
        }
        if (action is not ("select-rows" or "select-cells" or "delete-rows"))
            throw new ArgumentException("Unsupported grid action.");
        if (targets.Any(t => t.Patterns.SelectionItem.PatternOrDefault == null && t.Patterns.LegacyIAccessible.PatternOrDefault == null))
            throw new InvalidOperationException("At least one target does not expose SelectionItemPattern.");
        // Focus changes can reset a RowHeaderSelect grid to its current cell.
        // Establish focus before setting the row selection, never afterwards.
        if (action == "delete-rows") element.Focus();
        if (!append) {
            var container = element.Patterns.Selection.PatternOrDefault;
            var previous = container != null ? container.Selection.Value : Array.Empty<AutomationElement>();
            if (container == null)
                NativeGridSelection.Clear((IntPtr)element.Properties.NativeWindowHandle.Value);
            foreach (var old in previous) {
                var modern = old.Patterns.SelectionItem.PatternOrDefault;
                if (modern != null) modern.RemoveFromSelection();
                else {
                    var legacy = old.Patterns.LegacyIAccessible.PatternOrDefault
                        ?? throw new InvalidOperationException("Cannot clear the previous grid selection.");
                    legacy.Select(16);
                }
            }
        }
        bool add = append;
        foreach (var target in targets) {
            var selection = target.Patterns.SelectionItem.PatternOrDefault;
            if (selection != null) {
                if (add) selection.AddToSelection(); else selection.Select();
            } else {
                // TAKEFOCUS on subsequent rows resets native DataGridView
                // selection. ADDSELECTION alone preserves the previous rows.
                target.Patterns.LegacyIAccessible.Pattern.Select(add ? 8 : 2);
                if (rowAction && !add)
                    target.Patterns.LegacyIAccessible.Pattern.Select(8);
            }
            add = true;
        }
        int observed = targets.Count(target => {
            var selection = target.Patterns.SelectionItem.PatternOrDefault;
            if (selection != null) return selection.IsSelected.Value;
            var legacy = target.Patterns.LegacyIAccessible.PatternOrDefault;
            return legacy != null && (Convert.ToUInt32(legacy.State.Value) & 2) != 0;
        });
        if (observed != targets.Count)
            throw new InvalidOperationException($"Selection was not retained: {observed}/{targets.Count} targets.");
        if (action != "delete-rows") return new { success = true, selected = observed, append };
        int before = grid.RowCount.Value;
        // Queue the normal key messages on the target grid. SendKeys from the
        // separate MCP process can otherwise reach an unrelated foreground window.
        var handle = (IntPtr)element.Properties.NativeWindowHandle.Value;
        if (handle == IntPtr.Zero || !PostMessage(handle, 0x0100, (IntPtr)0x2E, (IntPtr)1) ||
            !PostMessage(handle, 0x0101, (IntPtr)0x2E, (IntPtr)unchecked((int)0xC0000001)))
            throw new InvalidOperationException("Could not send Delete to the target grid.");
        var timer = Stopwatch.StartNew();
        while (grid.RowCount.Value == before && timer.ElapsedMilliseconds < 2000) Thread.Sleep(20);
        int after = grid.RowCount.Value;
        return new { success = before - after == rows.Length, before, after, deleted = before - after,
            status = before == after ? "Application rejected deletion or is waiting for confirmation." : "Deletion observed." };
    }
}
