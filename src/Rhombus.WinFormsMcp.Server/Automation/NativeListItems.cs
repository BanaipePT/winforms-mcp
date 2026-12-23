using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class NativeListItems
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int maximum);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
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
        if (hwnd == IntPtr.Zero || GetClassName(hwnd, name, name.Capacity) <= 0 ||
            !name.ToString().Contains("LISTBOX", StringComparison.OrdinalIgnoreCase))
            return false;
        int style = GetWindowLong(hwnd, -16);
        return (style & (0x0010 | 0x0020)) == 0 || (style & 0x0040) != 0;
    }

    private static long Send(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam)
    {
        if (SendMessageTimeout(hwnd, message, wparam, lparam, 2, 2000, out var result) == IntPtr.Zero)
            throw new InvalidOperationException("The list box did not respond within 2 seconds.");
        return result.ToInt64();
    }

    private static bool IsMultiple(IntPtr hwnd) => (GetWindowLong(hwnd, -16) & (0x0008 | 0x0800)) != 0;
    private static int Count(IntPtr hwnd) => checked((int)Send(hwnd, 0x018B, IntPtr.Zero, IntPtr.Zero));
    private static string Item(IntPtr hwnd, int index)
    {
        long length = Send(hwnd, 0x018A, (IntPtr)index, IntPtr.Zero);
        if (length < 0 || length > 4096) throw new InvalidOperationException("Invalid or oversized list item.");
        var text = new StringBuilder((int)length + 1);
        if (SendMessageTimeout(hwnd, 0x0189, (IntPtr)index, text, 2, 2000, out _) == IntPtr.Zero)
            throw new InvalidOperationException("Could not read the list item.");
        return text.ToString();
    }

    public static object Page(IntPtr hwnd, int start, int count)
    {
        if (!Supports(hwnd)) throw new InvalidOperationException("Native paging requires a standard list box.");
        if (start < 0 || count < 0 || count > 20) throw new ArgumentOutOfRangeException(nameof(start));
        int total = Count(hwnd);
        var items = new List<object>();
        bool multiple = IsMultiple(hwnd);
        int selected = multiple ? -1 : checked((int)Send(hwnd, 0x0188, IntPtr.Zero, IntPtr.Zero));
        for (int i = start; i < Math.Min((long)start + count, total); i++)
            items.Add(new { index = i, text = Item(hwnd, i),
                selected = multiple ? Send(hwnd, 0x0187, (IntPtr)i, IntPtr.Zero) > 0 : selected == i });
        int selectedCount = multiple
            ? checked((int)Send(hwnd, 0x0190, IntPtr.Zero, IntPtr.Zero)) : selected >= 0 ? 1 : 0;
        return new { success = true, count = total, items, selectedCount,
            nextIndex = start + items.Count < total ? start + items.Count : (int?)null };
    }

    public static string Select(IntPtr hwnd, string? value, int? requestedIndex, bool append = false)
    {
        if (!Supports(hwnd)) throw new InvalidOperationException("Native list selection requires a standard list box.");
        if (append && !IsMultiple(hwnd)) throw new InvalidOperationException("Appending requires a multiple-selection list.");
        int total = Count(hwnd);
        int index = requestedIndex ?? -1;
        if (value != null) {
            if (total > 2000) throw new InvalidOperationException("Use an index for lists with more than 2000 items.");
            index = -1;
            for (int i = 0; i < total; i++)
                if (Item(hwnd, i).Equals(value, StringComparison.OrdinalIgnoreCase)) {
                    if (index >= 0) throw new InvalidOperationException("Ambiguous item text. Use an index.");
                    index = i;
                }
        }
        if (index < 0 || index >= total) throw new ArgumentOutOfRangeException(nameof(requestedIndex), "Item not found.");
        if (IsMultiple(hwnd)) {
            int expected = append ? checked((int)Send(hwnd, 0x0190, IntPtr.Zero, IntPtr.Zero)) +
                (Send(hwnd, 0x0187, (IntPtr)index, IntPtr.Zero) > 0 ? 0 : 1) : 1;
            if ((!append && Send(hwnd, 0x0185, IntPtr.Zero, (IntPtr)(-1)) < 0) ||
                 Send(hwnd, 0x0185, (IntPtr)1, (IntPtr)index) < 0)
                throw new InvalidOperationException("Could not replace the list selection.");
            if (Send(hwnd, 0x0190, IntPtr.Zero, IntPtr.Zero) != expected ||
                Send(hwnd, 0x0187, (IntPtr)index, IntPtr.Zero) != 1)
                throw new InvalidOperationException("The list did not retain a single selected item.");
        }
        else if (Send(hwnd, 0x0186, (IntPtr)index, IntPtr.Zero) != index) {
            throw new InvalidOperationException("Could not select the list item.");
        }
        if (!PostMessage(GetParent(hwnd), 0x0111, (IntPtr)((GetDlgCtrlID(hwnd) & 0xFFFF) | (1 << 16)), hwnd))
            throw new InvalidOperationException("The application could not be notified of the selection.");
        return Item(hwnd, index);
    }
}
