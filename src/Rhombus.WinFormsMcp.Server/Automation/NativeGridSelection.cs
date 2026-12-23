using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Accessibility;

public static class NativeGridSelection
{
    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);

    public static void Clear(IntPtr hwnd)
    {
        var iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
        Marshal.ThrowExceptionForHR(AccessibleObjectFromWindow(hwnd, 0xFFFFFFFC, ref iid, out var grid));
        if (grid.accSelection is not IAccessible selection)
            throw new InvalidOperationException("The grid does not expose a native selection collection.");
        int count = selection.accChildCount;
        if (count > 5000) throw new InvalidOperationException("The native selection exceeds the 5000-cell clear budget.");
        var cells = new List<IAccessible>();
        for (int i = 1; i <= count; i++) {
            if (selection.get_accChild(i) is not IAccessible cell)
                throw new InvalidOperationException("Cannot resolve a selected native cell.");
            cells.Add(cell);
        }
        foreach (var cell in cells) cell.accSelect(16, 0);
    }
}
