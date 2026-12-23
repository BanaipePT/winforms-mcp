using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using FlaUI.Core.AutomationElements;

namespace Rhombus.WinFormsMcp.Server.Automation;

internal static class NativeDateTimePicker {
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
        public readonly DateTime Date => new(Year, Month, Day, Hour, Minute, Second, Milliseconds);
        public static SystemTime From(DateTime date) => new() {
            Year = (ushort)date.Year, Month = (ushort)date.Month, Day = (ushort)date.Day,
            DayOfWeek = (ushort)date.DayOfWeek, Hour = (ushort)date.Hour, Minute = (ushort)date.Minute,
            Second = (ushort)date.Second, Milliseconds = (ushort)date.Millisecond
        };
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public IntPtr Window; public UIntPtr Id; public int Code; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DateTimeChanged { public Header Header; public uint Flags; public SystemTime Time; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int maximum);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam,
        uint flags, uint timeout, out UIntPtr result);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, nuint size, uint allocation, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, nuint size, uint release);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] bytes, nuint count, out nuint written);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] bytes, nuint count, out nuint read);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    public static bool TrySet(AutomationElement element, DateTime requested, bool timeOnly) {
        var hwnd = (IntPtr)element.Properties.NativeWindowHandle.ValueOrDefault;
        var name = new StringBuilder(256);
        if (hwnd == IntPtr.Zero || GetClassName(hwnd, name, name.Capacity) == 0
            || !name.ToString().Contains("SysDateTimePick32", StringComparison.OrdinalIgnoreCase)) return false;
        if (!element.IsEnabled) throw new InvalidOperationException("The date/time control is disabled.");
        GetWindowThreadProcessId(hwnd, out var pid);
        var process = OpenProcess(0x0038, false, pid);
        if (process == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        IntPtr remote = IntPtr.Zero;
        try {
            var size = (nuint)Marshal.SizeOf<SystemTime>();
            var notificationSize = (nuint)Marshal.SizeOf<DateTimeChanged>();
            remote = VirtualAllocEx(process, IntPtr.Zero, notificationSize, 0x3000, 0x04);
            if (remote == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            var bytes = new byte[(int)size];
            SystemTime Read() {
                if (SendMessageTimeout(hwnd, 0x1001, IntPtr.Zero, remote, 2, 2000, out var result) == IntPtr.Zero
                    || result != UIntPtr.Zero || !ReadProcessMemory(process, remote, bytes, size, out var read) || read != size)
                    throw new InvalidOperationException("Cannot read the native date/time value.");
                return MemoryMarshal.Read<SystemTime>(bytes);
            }
            var original = Read().Date;
            if (timeOnly) requested = original.Date.Add(requested.TimeOfDay);
            var value = SystemTime.From(requested);
            MemoryMarshal.Write(bytes.AsSpan(), in value);
            if (!WriteProcessMemory(process, remote, bytes, size, out var written) || written != size
                || SendMessageTimeout(hwnd, 0x1002, IntPtr.Zero, remote, 2, 2000, out var accepted) == IntPtr.Zero
                || accepted == UIntPtr.Zero)
                throw new InvalidOperationException("The date/time control rejected the requested value.");
            if (Read().Date != requested) throw new InvalidOperationException("The date/time value did not match the request.");
            // DTM_SETSYSTEMTIME changes native state but does not notify WinForms.
            // Deliver WinForms' reflected notification directly to the control so
            // its managed Value and ValueChanged agree with the displayed value.
            var id = GetDlgCtrlID(hwnd);
            var notification = new DateTimeChanged {
                Header = new Header { Window = hwnd, Id = (UIntPtr)(uint)id, Code = -759 },
                Flags = 0, Time = value
            };
            var notice = new byte[(int)notificationSize];
            MemoryMarshal.Write(notice.AsSpan(), in notification);
            if (!WriteProcessMemory(process, remote, notice, notificationSize, out written) || written != notificationSize
                || SendMessageTimeout(hwnd, 0x204E, (IntPtr)id, remote, 2, 10000, out _) == IntPtr.Zero)
                throw new InvalidOperationException("Could not notify the application of the date/time change.");
            if (Read().Date != requested) throw new InvalidOperationException("The application did not retain the requested date/time.");
            return true;
        }
        finally {
            if (remote != IntPtr.Zero) VirtualFreeEx(process, remote, 0, 0x8000);
            CloseHandle(process);
        }
    }
}
