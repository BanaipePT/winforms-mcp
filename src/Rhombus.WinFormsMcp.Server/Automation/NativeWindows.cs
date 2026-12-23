using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using FlaUI.Core.AutomationElements;

public static class NativeWindows
{
    private delegate bool EnumCallback(IntPtr hwnd, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumDesktopWindows(IntPtr desktop, EnumCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder value, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder value, int count);

    public static void RequireProcess(IntPtr hwnd, int pid) {
        GetWindowThreadProcessId(hwnd, out var actual);
        if (actual != pid || !IsWindowVisible(hwnd)) throw new ArgumentException("Window handle is not visible or does not belong to this process.");
    }

    public static bool IsDialog(IntPtr hwnd) {
        var name = new StringBuilder(128);
        GetClassName(hwnd, name, name.Capacity);
        return name.ToString() == "#32770";
    }

    public static List<Dictionary<string, object?>> ListOnDesktop(int pid, IntPtr desktop, IntPtr main) {
        var result = new List<Dictionary<string, object?>>();
        foreach (var hwnd in Rhombus.WinFormsMcp.Server.Automation.NativeMethods.FindWindowsOnDesktop(desktop, pid)) {
            if (!IsWindowVisible(hwnd)) continue;
            var title = new StringBuilder(512); GetWindowText(hwnd, title, title.Capacity);
            var cls = new StringBuilder(256); GetClassName(hwnd, cls, cls.Capacity);
            if (title.Length == 0 && !cls.ToString().StartsWith("WindowsForms", StringComparison.Ordinal)) continue;
            var owner = GetWindow(hwnd, 4);
            var enabled = IsWindowEnabled(hwnd);
            GetWindowRect(hwnd, out var rect);
            result.Add(new Dictionary<string, object?> {
                ["title"] = title.ToString(), ["className"] = cls.ToString(), ["controlType"] = "Window",
                ["isVisible"] = true, ["isEnabled"] = enabled,
                ["isModal"] = enabled && owner != IntPtr.Zero && !IsWindowEnabled(owner),
                ["nativeWindowHandle"] = hwnd.ToInt64(), ["ownerHandle"] = owner.ToInt64(), ["discovery"] = "native",
                ["boundingRectangle"] = new Dictionary<string, int> { ["x"] = rect.Left, ["y"] = rect.Top,
                    ["width"] = rect.Right - rect.Left, ["height"] = rect.Bottom - rect.Top },
                ["score"] = (hwnd == main ? 2_000_000L : 0L) + (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top)
            });
        }
        return result.OrderByDescending(row => (long)row["score"]!).ToList();
    }

    public static bool IsInteractionEnabled(AutomationElement element) {
        if (!element.IsEnabled) return false;
        var hwnd = (IntPtr)element.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd == IntPtr.Zero) return true;
        var root = GetAncestor(hwnd, 2);
        for (var current = hwnd; current != IntPtr.Zero; current = GetParent(current)) {
            if (!IsWindowEnabled(current)) return false;
            if (current == root) break;
        }
        return true;
    }

    public static void RequireInteraction(AutomationElement element) {
        if (!IsInteractionEnabled(element))
            throw new InvalidOperationException("The control or its containing window is disabled. Inspect and handle the active modal dialog first.");
    }

    public static object Observe(int pid, IntPtr desktop = default) {
        var result = new List<object>();
        var foreground = GetForegroundWindow();
        EnumCallback visit = (hwnd, _) => {
            GetWindowThreadProcessId(hwnd, out var actual);
            if (actual != pid || !IsWindowVisible(hwnd)) return true;
            var title = new StringBuilder(256); GetWindowText(hwnd, title, title.Capacity);
            var cls = new StringBuilder(128); GetClassName(hwnd, cls, cls.Capacity);
            var owner = GetWindow(hwnd, 4);
            bool modal = owner != IntPtr.Zero && !IsWindowEnabled(owner);
            result.Add(new { hwnd = "0x" + hwnd.ToInt64().ToString("x"), title = title.ToString(),
                owner = owner == IntPtr.Zero ? null : "0x" + owner.ToInt64().ToString("x"),
                enabled = IsWindowEnabled(hwnd), active = hwnd == foreground, modal,
                kind = cls.ToString() == "#32770" ? "messagebox" : modal ? "modal" : owner != IntPtr.Zero ? "owned" : "main" });
            return result.Count < 20;
        };
        if (desktop != IntPtr.Zero) EnumDesktopWindows(desktop, visit, IntPtr.Zero);
        else EnumWindows(visit, IntPtr.Zero);
        return new { success = true, windows = result };
    }
}
