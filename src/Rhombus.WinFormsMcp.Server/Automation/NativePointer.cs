using System;
using System.Runtime.InteropServices;
using System.Text;
using FlaUI.Core.AutomationElements;

public static class NativePointer
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int maximum);
    public static bool TryClickButton(AutomationElement element)
    {
        NativeWindows.RequireInteraction(element);
        if (element.ControlType != FlaUI.Core.Definitions.ControlType.Button || !element.IsEnabled) return false;
        var handle = (IntPtr)element.Properties.NativeWindowHandle.ValueOrDefault;
        var name = new StringBuilder(128);
        if (handle == IntPtr.Zero || GetClassName(handle, name, name.Capacity) == 0 ||
            !name.ToString().Contains("BUTTON", StringComparison.OrdinalIgnoreCase)) return false;
        if (!PostMessage(handle, 0x00F5, IntPtr.Zero, IntPtr.Zero)) throw new InvalidOperationException("Button click was rejected.");
        return true;
    }
    public static object Apply(AutomationElement element, int x, int y, int? toX, int? toY)
    {
        NativeWindows.RequireInteraction(element);
        if (!element.IsEnabled) throw new InvalidOperationException("The control is disabled.");
        var bounds = element.BoundingRectangle;
        var handle = (IntPtr)element.Properties.NativeWindowHandle.ValueOrDefault;
        if (handle == IntPtr.Zero) throw new InvalidOperationException("A native control handle is required.");
        int endX = toX ?? x, endY = toY ?? y;
        void Check(int px, int py) {
            if (px < 0 || py < 0 || px >= bounds.Width || py >= bounds.Height || px > 32767 || py > 32767)
                throw new ArgumentOutOfRangeException(nameof(x), "Use client coordinates inside the control.");
        }
        Check(x, y); Check(endX, endY);
        IntPtr Point(int px, int py) => (IntPtr)((py << 16) | (px & 0xFFFF));
        element.Focus();
        if (!PostMessage(handle, 0x0201, (IntPtr)1, Point(x, y))) throw new InvalidOperationException("MouseDown was rejected.");
        if (toX.HasValue || toY.HasValue)
            PostMessage(handle, 0x0200, (IntPtr)1, Point(endX, endY));
        if (!PostMessage(handle, 0x0202, IntPtr.Zero, Point(endX, endY))) throw new InvalidOperationException("MouseUp was rejected.");
        return new { success = true, queued = true, from = new { x, y }, to = new { x = endX, y = endY } };
    }
}
