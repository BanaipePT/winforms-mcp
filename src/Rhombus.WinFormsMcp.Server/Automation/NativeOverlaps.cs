using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
public static class NativeOverlaps
{
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder value, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder value, int count);
    private sealed record Node(IntPtr Handle, int[] Path, Rectangle Bounds, string Text, string Class);
    public static bool Related(int[] a, int[] b) =>
        a.Take(Math.Min(a.Length, b.Length)).SequenceEqual(b.Take(Math.Min(a.Length, b.Length)));
    public static int Order(int[] a, int[] b) {
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        return a.Length.CompareTo(b.Length);
    }
    public static object Inspect(int pid, IntPtr root, int limit) {
        NativeWindows.RequireProcess(root, pid);
        limit = Math.Clamp(limit, 1, 10);
        var nodes = new List<Node>();
        var seen = new HashSet<IntPtr>();
        GetWindowRect(root, out var r);
        var rootBounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        void Walk(IntPtr parent, int[] path, Rectangle clip) {
            int index = 0;
            for (var hwnd = GetWindow(parent, 5); hwnd != IntPtr.Zero; hwnd = GetWindow(hwnd, 2), index++) {
                if (!seen.Add(hwnd) || nodes.Count >= 300) return;
                if (!IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var rect)) continue;
                var bounds = Rectangle.Intersect(clip, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
                if (bounds.Width < 2 || bounds.Height < 2) continue;
                var text = new StringBuilder(160); GetWindowText(hwnd, text, text.Capacity);
                var cls = new StringBuilder(128); GetClassName(hwnd, cls, cls.Capacity);
                var branch = path.Append(index).ToArray();
                nodes.Add(new(hwnd, branch, bounds, text.ToString(), cls.ToString()));
                if (branch.Length < 12) Walk(hwnd, branch, bounds);
            }
        }
        Walk(root, Array.Empty<int>(), rootBounds);
        var overlaps = new List<(Node Upper, Node Lower, Rectangle Area)>();
        for (int i = 0; i < nodes.Count; i++)
            for (int j = i + 1; j < nodes.Count; j++) {
                var a = nodes[i]; var b = nodes[j];
                if (Related(a.Path, b.Path)) continue;
                var area = Rectangle.Intersect(a.Bounds, b.Bounds);
                if (area.Width < 2 || area.Height < 2) continue;
                overlaps.Add(Order(a.Path, b.Path) < 0 ? (a, b, area) : (b, a, area));
            }
        object Describe(Node n) => new { hwnd = "0x" + n.Handle.ToInt64().ToString("x"), text = n.Text, @class = n.Class };
        return new { success = true, scannedControls = nodes.Count, nativeCoverageLimited = nodes.Count >= 300,
            intersections = overlaps.Count, truncated = overlaps.Count > limit,
            overlaps = overlaps.OrderByDescending(o => (long)o.Area.Width * o.Area.Height).Take(limit).Select(o => new {
                covering = Describe(o.Upper), covered = Describe(o.Lower),
                area = new { x = o.Area.X - rootBounds.X, y = o.Area.Y - rootBounds.Y, width = o.Area.Width, height = o.Area.Height }
            }).ToArray(),
            coverage = "Visible native child windows; parent containment excluded. Intersections may be intentional." };
    }
}
