using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class NativeComboItems
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int maximum);
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam,
        uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wparam, StringBuilder text,
        uint flags, uint timeout, out IntPtr result);

    public static bool Supports(IntPtr hwnd)
    {
        var name = new StringBuilder(256);
        return hwnd != IntPtr.Zero && GetClassName(hwnd, name, name.Capacity) > 0 &&
            name.ToString().Contains("COMBOBOX", StringComparison.OrdinalIgnoreCase);
    }

    private static long Send(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam)
    {
        if (SendMessageTimeout(hwnd, message, wparam, lparam, 2, 2000, out var result) == IntPtr.Zero)
            throw new InvalidOperationException("The combo box did not respond within 2 seconds.");
        return result.ToInt64();
    }

    public static int Count(IntPtr hwnd) => checked((int)Send(hwnd, 0x0146, IntPtr.Zero, IntPtr.Zero));
    public static string Item(IntPtr hwnd, int index)
    {
        long length = Send(hwnd, 0x0149, (IntPtr)index, IntPtr.Zero);
        if (length < 0 || length > 4096) throw new InvalidOperationException("Invalid or oversized combo box item.");
        var text = new StringBuilder((int)length + 1);
        if (SendMessageTimeout(hwnd, 0x0148, (IntPtr)index, text, 2, 2000, out _) == IntPtr.Zero)
            throw new InvalidOperationException("Could not read the combo box item.");
        return text.ToString();
    }

    public static object Page(IntPtr hwnd, int start, int count)
    {
        if (!Supports(hwnd)) throw new InvalidOperationException("Native item paging requires a standard WinForms combo box.");
        if (start < 0 || count < 0 || count > 20) throw new ArgumentOutOfRangeException(nameof(start));
        int total = Count(hwnd);
        var items = new List<object>();
        for (int i = start; i < Math.Min((long)start + count, total); i++)
            items.Add(new { index = i, text = Item(hwnd, i) });
        int selected = checked((int)Send(hwnd, 0x0147, IntPtr.Zero, IntPtr.Zero));
        return new { success = true, count = total, items, selectedIndex = selected,
            selectedText = selected >= 0 && selected < total ? Item(hwnd, selected) : null,
            nextIndex = start + items.Count < total ? start + items.Count : (int?)null };
    }

    public static string Select(IntPtr hwnd, string? value, int? requestedIndex)
    {
        int total = Count(hwnd);
        int index = requestedIndex ?? -1;
        if (value != null) {
            if (total > 2000) throw new InvalidOperationException("Use an item index for combo boxes with more than 2000 items.");
            for (int i = 0; i < total; i++)
                if (Item(hwnd, i).Equals(value, StringComparison.OrdinalIgnoreCase)) {
                    if (index >= 0) throw new InvalidOperationException("Ambiguous item text. Use an index.");
                    index = i;
                }
        }
        if (index < 0 || index >= total) throw new ArgumentOutOfRangeException(nameof(requestedIndex), "Item not found.");
        if (Send(hwnd, 0x014E, (IntPtr)index, IntPtr.Zero) < 0) throw new InvalidOperationException("Selection failed.");
        var parent = GetParent(hwnd);
        if (!PostMessage(parent, 0x0111, (IntPtr)((GetDlgCtrlID(hwnd) & 0xFFFF) | (1 << 16)), hwnd))
            throw new InvalidOperationException("The application could not be notified of the selection.");
        if (Send(hwnd, 0x0147, IntPtr.Zero, IntPtr.Zero) != index)
            throw new InvalidOperationException("The application did not retain the selected item.");
        return Item(hwnd, index);
    }
}
