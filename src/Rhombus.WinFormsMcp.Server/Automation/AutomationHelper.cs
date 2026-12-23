using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.UIA2;
using FlaUI.UIA3;

using Microsoft.Extensions.Logging;

namespace Rhombus.WinFormsMcp.Server.Automation;

/// <summary>
/// Helper class for WinForms UI automation using FlaUI with UIA2 backend.
/// When headless, processes are launched on a hidden desktop (CreateDesktop)
/// for complete UI isolation — no focus stealing, no visible windows.
/// </summary>
public class AutomationHelper : IAutomationHelper {
    private FlaUI.Core.AutomationBase? _automation;
    private readonly Dictionary<string, Process> _launchedProcesses = [];
    private readonly ConcurrentDictionary<int, StringBuilder> _stderrBuffers = new();
    private readonly ConcurrentDictionary<int, StringBuilder> _stdoutBuffers = new();
    private readonly object _lock = new();

    /// <summary>Desktop handle for the hidden desktop (IntPtr.Zero when not headless).</summary>
    private IntPtr _hiddenDesktop;
    private const string HiddenDesktopName = "McpAutomation";

    /// <summary>Maps PID → desktop handle. Headless-launched processes get _hiddenDesktop; attached processes get IntPtr.Zero (default desktop).</summary>
    private readonly ConcurrentDictionary<int, IntPtr> _processDesktops = new();

    /// <summary>Maps PID → HWND found via EnumDesktopWindows (for hidden desktop processes where Process.MainWindowHandle is zero).</summary>
    private readonly ConcurrentDictionary<int, IntPtr> _processWindows = new();

    /// <summary>Maps PID → native process handle from CreateProcess (for exit code access).</summary>
    private readonly ConcurrentDictionary<int, IntPtr> _nativeProcessHandles = new();

    private readonly ILogger<AutomationHelper>? _logger;
    private int? _activeProcessId;

    public bool Headless { get; }

    public AutomationHelper(bool headless = false, ILogger<AutomationHelper>? logger = null) {
        Headless = headless;
        _logger = logger;
        _automation = string.Equals(Environment.GetEnvironmentVariable("WINFORMS_UIA_PROVIDER"), "UIA2", StringComparison.OrdinalIgnoreCase)
            ? new UIA2Automation() : new UIA3Automation();

        if (headless) {
            _hiddenDesktop = NativeMethods.CreateHiddenDesktop(HiddenDesktopName);
            if (_hiddenDesktop == IntPtr.Zero)
                throw new InvalidOperationException(
                    $"Failed to create hidden desktop '{HiddenDesktopName}'. " +
                    "Headless mode requires the CreateDesktop Win32 API.");
            _logger?.LogInformation("Headless mode enabled, created hidden desktop: {Desktop}", HiddenDesktopName);
        }
    }

    /// <summary>
    /// Launch a WinForms application.
    /// When headless, uses CreateProcess to launch on the hidden desktop for complete UI isolation.
    /// When not headless, uses standard Process.Start on the user's visible desktop.
    /// </summary>
    public Process LaunchApp(string path, string? arguments = null, string? workingDirectory = null)
        => LaunchApp(path, arguments, workingDirectory, false);

    public Process LaunchApp(string path, string? arguments, string? workingDirectory, bool isolatedDesktop) {
        _logger?.LogInformation("Launching process: {Path}", path);
        Process process;

        if (Headless || isolatedDesktop) {
            lock (_lock) {
                if (_hiddenDesktop == IntPtr.Zero) {
                    _hiddenDesktop = NativeMethods.CreateHiddenDesktop(HiddenDesktopName);
                    if (_hiddenDesktop == IntPtr.Zero)
                        throw new InvalidOperationException("Could not create an isolated desktop; refusing to launch on the visible desktop.");
                }
            }
            // Build command line: quote the path, append arguments
            var commandLine = string.IsNullOrEmpty(arguments)
                ? $"\"{path}\""
                : $"\"{path}\" {arguments}";

            var result = NativeMethods.LaunchOnDesktop(HiddenDesktopName, commandLine, workingDirectory);
            if (result.Pid < 0)
                throw new InvalidOperationException($"Failed to launch {path} on hidden desktop");

            // Get the Process object while the native handle is still open (prevents zombie cleanup race)
            process = Process.GetProcessById(result.Pid);
            // Keep native handle for exit code access (Process.ExitCode can fail for GetProcessById-obtained objects)
            _nativeProcessHandles[result.Pid] = result.ProcessHandle;
            _processDesktops[result.Pid] = _hiddenDesktop;

            // Capture stderr asynchronously (same pattern as the non-headless path)
            if (result.Stderr != null) {
                var stderrBuffer = new StringBuilder();
                _stderrBuffers[result.Pid] = stderrBuffer;
                var reader = result.Stderr;
                _ = Task.Run(async () => {
                    try {
                        while (true) {
                            var line = await reader.ReadLineAsync();
                            if (line == null)
                                break;
                            stderrBuffer.AppendLine(line);
                        }
                    }
                    catch { }
                    finally { reader.Dispose(); }
                });
            }
        }
        else {
            var psi = new ProcessStartInfo {
                FileName = path,
                Arguments = arguments ?? string.Empty,
                WorkingDirectory = workingDirectory ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Normal
            };

            process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch {path}");
            _processDesktops[process.Id] = IntPtr.Zero; // default desktop

            // Capture stderr asynchronously to avoid deadlocks
            var stderrBuffer = new StringBuilder();
            _stderrBuffers[process.Id] = stderrBuffer;
            process.ErrorDataReceived += (sender, e) => {
                if (e.Data != null)
                    stderrBuffer.AppendLine(e.Data);
            };
            process.BeginErrorReadLine();

            // Drain stdout so child process logs never corrupt the MCP JSON stream.
            var stdoutBuffer = new StringBuilder();
            _stdoutBuffers[process.Id] = stdoutBuffer;
            process.OutputDataReceived += (sender, e) => {
                if (e.Data != null)
                    stdoutBuffer.AppendLine(e.Data);
            };
            process.BeginOutputReadLine();
        }

        try {
            process.WaitForInputIdle(5000);
        }
        catch (InvalidOperationException) // COVERAGE_EXCEPTION: Console apps without GUI throw here
        {
            // Process does not have a graphical interface (e.g., console app)
        }

        lock (_lock) {
            _launchedProcesses[process.Id.ToString()] = process;
            _activeProcessId = process.Id;
        }

        return process;
    }

    /// <summary>
    /// Attach to a running process (on the user's visible desktop).
    /// </summary>
    public Process AttachToProcess(int pid) {
        _logger?.LogInformation("Attaching to process: {Pid}", pid);
        var process = Process.GetProcessById(pid);
        _processDesktops[pid] = IntPtr.Zero; // attached processes are always on the default desktop
        lock (_lock) {
            _launchedProcesses[pid.ToString()] = process;
            _activeProcessId = pid;
        }
        return process;
    }

    /// <summary>
    /// Attach to a running process by name (on the user's visible desktop).
    /// </summary>
    public Process AttachToProcessByName(string name) {
        var processes = Process.GetProcessesByName(name);
        if (processes.Length == 0)
            throw new InvalidOperationException($"No process found with name: {name}");

        var process = processes[0];
        _processDesktops[process.Id] = IntPtr.Zero;
        lock (_lock) {
            _launchedProcesses[process.Id.ToString()] = process;
            _activeProcessId = process.Id;
        }
        return process;
    }

    /// <summary>
    /// Get main window element of a process.
    /// For hidden desktop processes, uses EnumDesktopWindows + SetThreadDesktop to find and access the window.
    /// For default desktop processes, uses Process.MainWindowHandle as before.
    /// </summary>
    public AutomationElement GetWindowElement(int pid, IntPtr handle) {
        NativeWindows.RequireProcess(handle, pid);
        return (_automation ?? throw new ObjectDisposedException(nameof(AutomationHelper))).FromHandle(handle);
    }

    public AutomationElement? GetMainWindow(int pid) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        try {
            var desktop = GetDesktopForProcess(pid);

            if (desktop != IntPtr.Zero) {
                // Hidden desktop: prefer the best non-splash top-level window when multiple UI threads are present.
                return NativeMethods.WithDesktop(desktop, () => {
                    var preferredHwnd = GetOrFindWindowHandle(pid, desktop);
                    var best = FindBestProcessWindowElementOnCurrentDesktop(pid, preferredHwnd);
                    if (best != null)
                        return best;
                    return preferredHwnd != IntPtr.Zero ? _automation.FromHandle(preferredHwnd) : null;
                });
            }

            // Default desktop: prefer non-splash top-level window over Process.MainWindowHandle.
            var process = Process.GetProcessById(pid);
            var preferredDefaultHwnd = process.MainWindowHandle;
            var bestDefaultWindow = FindBestProcessWindowElementOnCurrentDesktop(pid, preferredDefaultHwnd);
            if (bestDefaultWindow != null)
                return bestDefaultWindow;
            return preferredDefaultHwnd != IntPtr.Zero ? _automation.FromHandle(preferredDefaultHwnd) : null;
        }
        catch {
            return null;
        }
    }

    /// <summary>
    /// Get or discover the HWND for a process on a hidden desktop.
    /// Caches the result for subsequent calls.
    /// </summary>
    private IntPtr GetOrFindWindowHandle(int pid, IntPtr desktop) {
        if (_processWindows.TryGetValue(pid, out var cached) && cached != IntPtr.Zero)
            return cached;

        var hwnd = NativeMethods.FindWindowOnDesktop(desktop, pid);
        if (hwnd != IntPtr.Zero)
            _processWindows[pid] = hwnd;
        return hwnd;
    }

    /// <summary>
    /// Find the best top-level process window on the current desktop.
    /// This avoids picking splash/loading windows when apps use multiple UI threads.
    /// </summary>
    private AutomationElement? FindBestProcessWindowElementOnCurrentDesktop(int pid, IntPtr preferredHwnd = default) {
        if (_automation == null)
            return null;

        var windows = EnumerateProcessWindowsOnCurrentDesktop(pid);
        if (windows.Count == 0)
            return null;

        return windows
            .OrderByDescending(w => ScoreWindowCandidate(w, preferredHwnd))
            .FirstOrDefault();
    }

    /// <summary>
    /// Score a window candidate. Higher score means better primary/main window candidate.
    /// </summary>
    private static long ScoreWindowCandidate(AutomationElement window, IntPtr preferredHwnd) {
        long score = 0;

        try {
            if (window.ControlType == ControlType.Window)
                score += 2_000_000;
        }
        catch { }

        try {
            if (!window.IsOffscreen)
                score += 1_000_000;
        }
        catch { }

        string title = string.Empty;
        try {
            title = window.Name ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(title))
                score += 250_000;
        }
        catch { }

        if (IsLikelySplashTitle(title))
            score -= 3_000_000;

        try {
            var rect = window.BoundingRectangle;
            var area = Math.Max(0L, (long)rect.Width * (long)rect.Height);
            score += area;
        }
        catch { }

        if (preferredHwnd != IntPtr.Zero) {
            try {
                var native = new IntPtr(window.Properties.NativeWindowHandle.ValueOrDefault);
                if (native == preferredHwnd)
                    score += 200_000;
            }
            catch { }
        }

        return score;
    }

    private static bool IsLikelySplashTitle(string? title) {
        if (string.IsNullOrWhiteSpace(title))
            return false;

        var normalized = title.Trim().ToLowerInvariant();
        return normalized.Contains("loadbanner")
            || normalized.Contains("loading")
            || normalized.Contains("splash")
            || normalized.Contains("aguarde")
            || normalized.Contains("carregar")
            || normalized.Contains("please wait");
    }

    private static string NormalizeForMatch(string? text) {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);

        foreach (var ch in decomposed) {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    private static int ComputeMenuNameMatchScore(string candidateName, string rawTarget, string normalizedTarget) {
        if (string.IsNullOrWhiteSpace(candidateName))
            return int.MinValue;

        if (string.Equals(candidateName, rawTarget, StringComparison.OrdinalIgnoreCase))
            return 4_000;

        var normalizedCandidate = NormalizeForMatch(candidateName);
        if (string.IsNullOrEmpty(normalizedCandidate))
            return int.MinValue;

        if (string.Equals(normalizedCandidate, normalizedTarget, StringComparison.Ordinal))
            return 3_500;

        if (normalizedCandidate.StartsWith(normalizedTarget, StringComparison.Ordinal))
            return 2_500;

        if (normalizedCandidate.Contains(normalizedTarget, StringComparison.Ordinal))
            return 2_000;

        return int.MinValue;
    }

    private static int GetElementProcessId(AutomationElement element) {
        try {
            return element.Properties.ProcessId.ValueOrDefault;
        }
        catch {
            return 0;
        }
    }

    private static bool IsElementVisible(AutomationElement element) {
        try {
            return !element.IsOffscreen;
        }
        catch {
            return false;
        }
    }

    private static ControlType? TryGetControlType(AutomationElement element) {
        try {
            return element.ControlType;
        }
        catch {
            return null;
        }
    }

    private static bool HasControlType(AutomationElement element, ControlType controlType) {
        var actual = TryGetControlType(element);
        return actual != null && actual == controlType;
    }

    private static bool IsModalWindowCandidate(AutomationElement window, IntPtr mainWindowHandle) {
        var handle = GetNativeWindowHandle(window);
        if (handle == IntPtr.Zero || handle == mainWindowHandle)
            return false;

        try {
            var windowPattern = window.Patterns.Window.PatternOrDefault;
            if (windowPattern != null && windowPattern.IsModal)
                return true;
        }
        catch { }

        try {
            var className = window.ClassName ?? string.Empty;
            if (className.Equals("#32770", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }

        return false;
    }

    private List<AutomationElement> EnumerateProcessWindowsOnCurrentDesktop(int pid) {
        if (_automation == null)
            return [];

        var desktop = GetDesktopForProcess(pid);
        if (desktop != IntPtr.Zero) {
            var result = new List<AutomationElement>();
            foreach (var handle in NativeMethods.FindWindowsOnDesktop(desktop, pid)) {
                try {
                    var window = _automation.FromHandle(handle);
                    if ((HasControlType(window, ControlType.Window) || NativeWindows.IsDialog(handle)) && IsElementVisible(window)) result.Add(window);
                }
                catch { /* A transient popup may close during enumeration. */ }
            }
            return result;
        }

        var condition = new PropertyCondition(_automation.PropertyLibrary.Element.ProcessId, pid);
        var windows = _automation.GetDesktop().FindAllChildren(condition);
        return windows
            .Where(w => HasControlType(w, ControlType.Window) || NativeWindows.IsDialog(GetNativeWindowHandle(w)))
            .ToList();
    }

    private (AutomationElement? Modal, List<AutomationElement> Windows, IntPtr MainHandle) GetProcessWindowSnapshot(int pid) {
        var mainWindow = GetMainWindow(pid);
        var mainHandle = GetNativeWindowHandle(mainWindow);
        var windows = EnumerateProcessWindowsOnCurrentDesktop(pid);
        var modal = windows
            .Where(w => IsModalWindowCandidate(w, mainHandle))
            .OrderByDescending(w => ScoreWindowCandidate(w, mainHandle))
            .FirstOrDefault();
        return (modal, windows, mainHandle);
    }

    private static Dictionary<string, object?> BuildWindowInfo(AutomationElement window, IntPtr mainWindowHandle) {
        var rect = window.BoundingRectangle;
        var className = string.Empty;
        var title = string.Empty;

        try { className = window.ClassName ?? string.Empty; }
        catch { }
        try { title = window.Name ?? string.Empty; }
        catch { }

        return new Dictionary<string, object?> {
            ["title"] = title,
            ["className"] = className,
            ["isVisible"] = IsElementVisible(window),
            ["controlType"] = window.ControlType.ToString(),
            ["isModal"] = IsModalWindowCandidate(window, mainWindowHandle),
            ["nativeWindowHandle"] = GetNativeWindowHandle(window).ToInt64(),
            ["boundingRectangle"] = new Dictionary<string, int> {
                ["x"] = (int)rect.X,
                ["y"] = (int)rect.Y,
                ["width"] = (int)rect.Width,
                ["height"] = (int)rect.Height
            }
        };
    }

    private static IntPtr GetNativeWindowHandle(AutomationElement? element) {
        if (element == null)
            return IntPtr.Zero;
        try {
            return new IntPtr(element.Properties.NativeWindowHandle.ValueOrDefault);
        }
        catch {
            return IntPtr.Zero;
        }
    }

    private IntPtr ResolvePreferredWindowHandle(int pid) {
        var desktop = GetDesktopForProcess(pid);

        if (desktop != IntPtr.Zero) {
            return NativeMethods.WithDesktop(desktop, () => {
                var cachedOrFound = GetOrFindWindowHandle(pid, desktop);
                var best = FindBestProcessWindowElementOnCurrentDesktop(pid, cachedOrFound);
                var bestHandle = GetNativeWindowHandle(best);
                if (bestHandle != IntPtr.Zero) {
                    _processWindows[pid] = bestHandle;
                    return bestHandle;
                }
                return cachedOrFound;
            });
        }

        var processMain = IntPtr.Zero;
        try {
            processMain = Process.GetProcessById(pid).MainWindowHandle;
        }
        catch { }

        var bestDefault = FindBestProcessWindowElementOnCurrentDesktop(pid, processMain);
        var bestDefaultHandle = GetNativeWindowHandle(bestDefault);
        return bestDefaultHandle != IntPtr.Zero ? bestDefaultHandle : processMain;
    }

    /// <summary>
    /// Returns the desktop handle for a tracked process, or IntPtr.Zero for the default desktop.
    /// </summary>
    private IntPtr GetDesktopForProcess(int pid) {
        return _processDesktops.TryGetValue(pid, out var desktop) ? desktop : IntPtr.Zero;
    }

    /// <summary>
    /// Returns true if the given process is running on the hidden desktop.
    /// </summary>
    private bool IsOnHiddenDesktop(int pid) {
        return GetDesktopForProcess(pid) != IntPtr.Zero;
    }

    /// <summary>
    /// Returns true if the given element belongs to a process on the hidden desktop.
    /// </summary>
    private bool IsOnHiddenDesktop(AutomationElement element) {
        try {
            var pid = element.Properties.ProcessId.ValueOrDefault;
            return pid > 0 && IsOnHiddenDesktop(pid);
        }
        catch {
            return false;
        }
    }

    /// <summary>
    /// Throws if the element is on the hidden desktop and the operation requires input simulation.
    /// </summary>
    private void ThrowIfHeadless(AutomationElement element, string operation, string? alternative = null) {
        if (!IsOnHiddenDesktop(element))
            return;
        var msg = $"{operation} requires input simulation and is not available for headless processes (the target element belongs to a process on the hidden desktop).";
        if (alternative != null)
            msg += $" Use {alternative} instead.";
        throw new InvalidOperationException(msg);
    }

    /// <summary>
    /// Find element by AutomationId
    /// </summary>
    public AutomationElement? FindByAutomationId(string automationId, AutomationElement? parent = null, int timeoutMs = 5000) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var condition = new PropertyCondition(_automation.PropertyLibrary.Element.AutomationId, automationId);
        return FindElement(condition, parent, timeoutMs);
    }

    /// <summary>
    /// Find element by Name
    /// </summary>
    public AutomationElement? FindByName(string name, AutomationElement? parent = null, int timeoutMs = 5000) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var condition = new PropertyCondition(_automation.PropertyLibrary.Element.Name, name);
        return FindElement(condition, parent, timeoutMs);
    }

    /// <summary>
    /// Find element by ClassName
    /// </summary>
    public AutomationElement? FindByClassName(string className, AutomationElement? parent = null, int timeoutMs = 5000) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var condition = new PropertyCondition(_automation.PropertyLibrary.Element.ClassName, className);
        return FindElement(condition, parent, timeoutMs);
    }

    /// <summary>
    /// Find element by ControlType
    /// </summary>
    public AutomationElement? FindByControlType(ControlType controlType, AutomationElement? parent = null, int timeoutMs = 5000) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var condition = new PropertyCondition(_automation.PropertyLibrary.Element.ControlType, controlType);
        return FindElement(condition, parent, timeoutMs);
    }

    /// <summary>
    /// Find multiple elements matching condition.
    /// When parent is from a hidden desktop process, UIA queries work because
    /// GetMainWindow already called SetThreadDesktop before returning the element.
    /// </summary>
    public AutomationElement[]? FindAll(ConditionBase condition, AutomationElement? parent = null, int timeoutMs = 5000) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var roots = SearchRoots(parent);
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.ElapsedMilliseconds < timeoutMs) {
            try {
                var elements = roots.SelectMany(root => root.FindAll(TreeScope.Subtree, condition)).ToArray();
                if (elements.Length > 0)
                    return elements;
            }
            catch { }

            Thread.Sleep(100);
        }

        return null;
    }

    /// <summary>
    /// Find element with retry/timeout
    /// </summary>
    private AutomationElement? FindElement(ConditionBase condition, AutomationElement? parent, int timeoutMs) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var roots = SearchRoots(parent);
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.ElapsedMilliseconds < timeoutMs) {
            try {
                foreach (var root in roots) {
                    var element = root.FindFirst(TreeScope.Subtree, condition);
                    if (element != null) return element;
                }
            }
            catch { }

            Thread.Sleep(100);
        }

        return null;
    }

    public object ObserveWindows(int pid) => NativeWindows.Observe(pid, GetDesktopForProcess(pid));

    private List<AutomationElement> SearchRoots(AutomationElement? parent) {
        if (parent != null) return [parent];
        if (_activeProcessId.HasValue && IsOnHiddenDesktop(_activeProcessId.Value))
            return EnumerateProcessWindowsOnCurrentDesktop(_activeProcessId.Value);
        return [_automation!.GetDesktop()];
    }

    /// <summary>
    /// Switch the calling thread to a process's desktop, execute an action, then restore.
    /// No-op for default desktop processes.
    /// </summary>
    public T OnProcessDesktop<T>(int pid, Func<T> action) {
        var desktop = GetDesktopForProcess(pid);
        if (desktop != IntPtr.Zero)
            return NativeMethods.WithDesktop(desktop, action);
        return action();
    }

    /// <summary>
    /// Non-generic overload.
    /// </summary>
    public void OnProcessDesktop(int pid, Action action) {
        var desktop = GetDesktopForProcess(pid);
        if (desktop != IntPtr.Zero)
            NativeMethods.WithDesktop(desktop, action);
        else
            action();
    }

    /// <summary>
    /// Check if element exists
    /// </summary>
    public bool ElementExists(string automationId, AutomationElement? parent = null) {
        return FindByAutomationId(automationId, parent, 1000) != null;
    }

    /// <summary>
    /// Click element using UIA InvokePattern (works on hidden desktops).
    /// Falls back to mouse simulation for double-click or when InvokePattern is unavailable.
    /// </summary>
    public void Click(AutomationElement element, bool doubleClick = false) {
        NativeWindows.RequireInteraction(element);
        if (doubleClick) {
            // No UIA pattern for double-click; requires mouse simulation (default desktop only)
            ThrowIfHeadless(element, "Double-click", "single click_element (which uses UIA InvokePattern)");
            element.DoubleClick();
            return;
        }

        // A synchronous InvokePattern can block UIA while a modal is open.
        // Queue native button clicks so the modal remains inspectable.
        if (NativePointer.TryClickButton(element)) return;
        // Prefer InvokePattern — it's a direct UIA call, works across desktops
        var invokePattern = element.Patterns.Invoke.PatternOrDefault;
        if (invokePattern != null) {
            invokePattern.Invoke();
            return;
        }

        // Try TogglePattern for checkboxes/toggle buttons
        var togglePattern = element.Patterns.Toggle.PatternOrDefault;
        if (togglePattern != null) {
            togglePattern.Toggle();
            return;
        }

        // Try ExpandCollapsePattern for combo boxes/tree nodes
        var expandPattern = element.Patterns.ExpandCollapse.PatternOrDefault;
        if (expandPattern != null) {
            var state = expandPattern.ExpandCollapseState;
            if (state == FlaUI.Core.Definitions.ExpandCollapseState.Collapsed)
                expandPattern.Expand();
            else
                expandPattern.Collapse();
            return;
        }

        // Fallback: mouse simulation (only works on default desktop)
        ThrowIfHeadless(element, "click_element (no UIA pattern available for this control)", "get_property to read state, or set_value to change it");
        element.Click();
    }

    /// <summary>
    /// Type text into element using UIA ValuePattern (works on hidden desktops).
    /// Falls back to SendKeys when ValuePattern is unavailable (default desktop only).
    /// </summary>
    public void TypeText(AutomationElement element, string text, bool clearFirst = false) {
        NativeWindows.RequireInteraction(element);
        var valuePattern = element.Patterns.Value.PatternOrDefault;
        if (valuePattern != null && !valuePattern.IsReadOnly) {
            if (clearFirst) {
                valuePattern.SetValue(text);
            }
            else {
                var current = valuePattern.Value ?? "";
                valuePattern.SetValue(current + text);
            }
            return;
        }

        // Fallback: SendKeys (only works on default/active desktop)
        ThrowIfHeadless(element, "type_text (ValuePattern not available on this control)", "send_keys on a visible process, or set_value if the control supports ValuePattern");
        element.Focus();
        if (clearFirst) {
            System.Windows.Forms.SendKeys.SendWait("^a");
            Thread.Sleep(100);
        }
        System.Windows.Forms.SendKeys.SendWait(text);
    }

    /// <summary>
    /// Set value on element using UIA ValuePattern (works on hidden desktops).
    /// Falls back to SendKeys when ValuePattern is unavailable (default desktop only).
    /// </summary>
    public void SetValue(AutomationElement element, string value) {
        NativeWindows.RequireInteraction(element);
        var beforeValues = CollectValueCandidates(element);
        if (beforeValues.Any(v => ValueMatchesExpected(v, value)))
            return;

        if (TrySetByValuePattern(element, value) && WaitForValueUpdate(element, beforeValues, value))
            return;

        if (TrySetByDateTimePickerPattern(element, value) && WaitForValueUpdate(element, beforeValues, value))
            return;

        if (TrySetEditableDescendantValue(element, value) && WaitForValueUpdate(element, beforeValues, value))
            return;

        if (TrySetByRangeValuePattern(element, value) && WaitForValueUpdate(element, beforeValues, value))
            return;

        // Fallback: SendKeys (only works on default/active desktop)
        ThrowIfHeadless(element, "set_value (UIA patterns did not update control value)");
        element.Focus();
        System.Windows.Forms.SendKeys.SendWait("^a");
        Thread.Sleep(50);
        System.Windows.Forms.SendKeys.SendWait(value);
        Thread.Sleep(80);
        System.Windows.Forms.SendKeys.SendWait("{ENTER}");
        Thread.Sleep(120);

        if (WaitForValueUpdate(element, beforeValues, value))
            return;

        var current = string.Join(" | ", CollectValueCandidates(element).Where(v => !string.IsNullOrWhiteSpace(v)));
        throw new InvalidOperationException(
            $"set_value did not update control value. Requested '{value}'. Current candidates: '{current}'.");
    }

    private static bool TrySetByValuePattern(AutomationElement element, string value) {
        try {
            var valuePattern = element.Patterns.Value.PatternOrDefault;
            if (valuePattern == null || valuePattern.IsReadOnly)
                return false;
            valuePattern.SetValue(value);
            return true;
        }
        catch {
            return false;
        }
    }

    private static bool TrySetByDateTimePickerPattern(AutomationElement element, string value) {
        if (!TryParseComparableDate(value, out var parsedDate))
            return false;

        if (NativeDateTimePicker.TrySet(element, parsedDate, IsTimeOnlyValue(value)))
            return true;

        try {
            var datePicker = element.AsDateTimePicker();
            if (IsTimeOnlyValue(value)) {
                DateTime? current = datePicker.SelectedDate;
                parsedDate = current.GetValueOrDefault(DateTime.Today).Date.Add(parsedDate.TimeOfDay);
            }
            datePicker.SelectedDate = parsedDate;
            return true;
        }
        catch {
            return false;
        }
    }

    private static bool TrySetEditableDescendantValue(AutomationElement element, string value) {
        var descendant = FindEditableDescendant(element);
        if (descendant == null)
            return false;

        return TrySetByValuePattern(descendant, value);
    }

    private static bool TrySetByRangeValuePattern(AutomationElement element, string value) {
        try {
            var rangePattern = element.Patterns.RangeValue.PatternOrDefault;
            if (rangePattern == null || rangePattern.IsReadOnly)
                return false;

            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var parsedValue)
                && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedValue))
                return false;

            var min = rangePattern.Minimum.ValueOrDefault;
            var max = rangePattern.Maximum.ValueOrDefault;
            var clamped = Math.Min(Math.Max(parsedValue, min), max);
            rangePattern.SetValue(clamped);
            return true;
        }
        catch {
            return false;
        }
    }

    private static AutomationElement? FindEditableDescendant(AutomationElement element) {
        try {
            return element
                .FindAllDescendants()
                .FirstOrDefault(c => c.ControlType == ControlType.Edit);
        }
        catch {
            return null;
        }
    }

    private static List<string> CollectValueCandidates(AutomationElement element) {
        var values = new List<string>();
        AppendCandidate(values, TryGetValuePatternValue(element));
        AppendCandidate(values, element.Name);

        var descendant = FindEditableDescendant(element);
        if (descendant != null) {
            AppendCandidate(values, TryGetValuePatternValue(descendant));
            AppendCandidate(values, descendant.Name);
        }

        return values;
    }

    private static string? TryGetValuePatternValue(AutomationElement element) {
        try {
            return element.Patterns.Value.PatternOrDefault?.Value;
        }
        catch {
            return null;
        }
    }

    private static void AppendCandidate(List<string> target, string? candidate) {
        if (string.IsNullOrWhiteSpace(candidate))
            return;
        target.Add(candidate.Trim());
    }

    private static bool WaitForValueUpdate(AutomationElement element, IReadOnlyCollection<string> previousValues, string expectedValue) {
        var sw = Stopwatch.StartNew();
        const int timeoutMs = 900;

        while (sw.ElapsedMilliseconds < timeoutMs) {
            var currentValues = CollectValueCandidates(element);
            if (currentValues.Any(v => ValueMatchesExpected(v, expectedValue)))
                return true;

            var changed = currentValues.Any(v => !previousValues.Contains(v, StringComparer.OrdinalIgnoreCase));
            if (changed && string.IsNullOrWhiteSpace(expectedValue))
                return true;

            Thread.Sleep(75);
        }

        return CollectValueCandidates(element).Any(v => ValueMatchesExpected(v, expectedValue));
    }

    private static bool ValueMatchesExpected(string actualValue, string expectedValue) {
        if (string.Equals(actualValue.Trim(), expectedValue.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        if (TryParseComparableDate(actualValue, out var actualDate)
            && TryParseComparableDate(expectedValue, out var expectedDate)
            && actualDate.Date == expectedDate.Date && !expectedValue.Contains(':'))
            return true;

        if (expectedValue.Contains(':')
            && TryParseComparableDate(actualValue, out actualDate)
            && TryParseComparableDate(expectedValue, out expectedDate))
            return actualDate.TimeOfDay == expectedDate.TimeOfDay
                && (IsTimeOnlyValue(expectedValue) || actualDate.Date == expectedDate.Date);

        if (double.TryParse(actualValue, NumberStyles.Float, CultureInfo.CurrentCulture, out var actualNumber)
            && double.TryParse(expectedValue, NumberStyles.Float, CultureInfo.CurrentCulture, out var expectedNumber)
            && Math.Abs(actualNumber - expectedNumber) < 0.0001)
            return true;

        return false;
    }

    private static bool IsTimeOnlyValue(string value) => System.Text.RegularExpressions.Regex.IsMatch(
        value, @"^\s*\d{1,2}:\d{2}(:\d{2})?(\s*[aApP][mM])?\s*$");

    private static bool TryParseComparableDate(string value, out DateTime date) {
        var styles = DateTimeStyles.AllowWhiteSpaces;
        return DateTime.TryParse(value, CultureInfo.CurrentCulture, styles, out date)
            || DateTime.TryParse(value, CultureInfo.GetCultureInfo("pt-PT"), styles, out date)
            || DateTime.TryParse(value, CultureInfo.InvariantCulture, styles, out date);
    }

    /// <summary>
    /// Get element property, including UIA pattern-based values.
    /// Supported properties: name, automationId, className, controlType, isOffscreen, isEnabled,
    /// value, text, isChecked, toggleState, isSelected, selectedItem, items, itemCount,
    /// boundingRectangle, isExpanded, min, max, current.
    /// </summary>
    public object? GetProperty(AutomationElement element, string propertyName) {
        return propertyName.ToLower() switch {
            "name" => element.Name,
            "automationid" => element.AutomationId,
            "classname" => element.ClassName,
            "controltype" => element.ControlType.ToString(),
            "isoffscreen" => element.IsOffscreen,
            "isenabled" => NativeWindows.IsInteractionEnabled(element),

            // ValuePattern: value / text
            "value" or "text" => GetValuePatternValue(element),

            // TogglePattern: isChecked / toggleState
            "ischecked" or "togglestate" => GetTogglePatternState(element),

            // SelectionItemPattern: isSelected
            "isselected" => GetSelectionItemPatternIsSelected(element),

            // SelectionPattern: selectedItem
            "selecteditem" => GetSelectionPatternSelectedItem(element),

            // Child items: items, itemCount
            "items" => GetChildItemNames(element),
            "itemcount" => GetChildItemCount(element),

            // BoundingRectangle
            "boundingrectangle" => GetBoundingRectangleJson(element),

            // ExpandCollapsePattern: isExpanded
            "isexpanded" => GetExpandCollapseState(element),

            // RangeValuePattern: min, max, current
            "min" => GetRangeValueMin(element),
            "max" => GetRangeValueMax(element),
            "current" => GetRangeValueCurrent(element),

            _ => null
        };
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetValuePatternValue(AutomationElement element) {
        var pattern = element.Patterns.Value;
        if (pattern.IsSupported)
            return pattern.Pattern.Value.ValueOrDefault;

        // Fall back to element Name when ValuePattern is not supported
        return element.Name;
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetTogglePatternState(AutomationElement element) {
        var pattern = element.Patterns.Toggle;
        if (pattern.IsSupported)
            return pattern.Pattern.ToggleState.ValueOrDefault.ToString();

        return "TogglePattern not supported on this element";
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetSelectionItemPatternIsSelected(AutomationElement element) {
        var pattern = element.Patterns.SelectionItem;
        if (pattern.IsSupported)
            return pattern.Pattern.IsSelected.ValueOrDefault;

        return "SelectionItemPattern not supported on this element";
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetSelectionPatternSelectedItem(AutomationElement element) {
        var pattern = element.Patterns.Selection;
        if (pattern.IsSupported) {
            var selection = pattern.Pattern.Selection.ValueOrDefault;
            if (selection != null && selection.Length > 0)
                return selection[0].Name;
            return null;
        }

        return "SelectionPattern not supported on this element";
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetChildItemNames(AutomationElement element) {
        var children = element.FindAllChildren();
        var names = children.Select(c => c.Name ?? "").ToArray();
        return JsonSerializer.Serialize(names);
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetChildItemCount(AutomationElement element) {
        var children = element.FindAllChildren();
        return children.Length;
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetBoundingRectangleJson(AutomationElement element) {
        var rect = element.BoundingRectangle;
        return JsonSerializer.Serialize(new {
            x = rect.X,
            y = rect.Y,
            width = rect.Width,
            height = rect.Height
        });
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetExpandCollapseState(AutomationElement element) {
        var pattern = element.Patterns.ExpandCollapse;
        if (pattern.IsSupported)
            return pattern.Pattern.ExpandCollapseState.ValueOrDefault.ToString();

        return "ExpandCollapsePattern not supported on this element";
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetRangeValueMin(AutomationElement element) {
        var pattern = element.Patterns.RangeValue;
        if (pattern.IsSupported)
            return pattern.Pattern.Minimum.ValueOrDefault;

        return "RangeValuePattern not supported on this element";
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetRangeValueMax(AutomationElement element) {
        var pattern = element.Patterns.RangeValue;
        if (pattern.IsSupported)
            return pattern.Pattern.Maximum.ValueOrDefault;

        return "RangeValuePattern not supported on this element";
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    private static object? GetRangeValueCurrent(AutomationElement element) {
        var pattern = element.Patterns.RangeValue;
        if (pattern.IsSupported)
            return pattern.Pattern.Value.ValueOrDefault;

        return "RangeValuePattern not supported on this element";
    }

    /// <summary>
    /// Take screenshot of element or process window.
    /// Uses PrintWindow (works on hidden desktops and off-screen windows).
    /// Falls back to FlaUI Capture for default desktop elements.
    /// </summary>
    public void TakeScreenshot(string outputPath, AutomationElement? element = null) {
        TakeScreenshot(outputPath, element, pid: null);
    }

    /// <summary>
    /// Take screenshot with optional PID for PrintWindow-based capture.
    /// When pid is provided (or element belongs to a hidden-desktop process), uses PrintWindow.
    /// </summary>
    public void TakeScreenshot(string outputPath, AutomationElement? element, int? pid) {
        try {
            Bitmap? bitmap = null;

            // Try PrintWindow path for any process we know about
            if (element != null && element.Properties.NativeWindowHandle.Value != 0) {
                bitmap = NativeMethods.CaptureWindow((IntPtr)element.Properties.NativeWindowHandle.Value);
                if (bitmap == null) throw new InvalidOperationException("The selected native window could not be rendered.");
            }
            else if (pid != null) {
                bitmap = CaptureProcessWindow(pid.Value);
            }

            var hiddenTarget = pid.HasValue && IsOnHiddenDesktop(pid.Value)
                || element != null && IsOnHiddenDesktop(element);
            if (bitmap == null && hiddenTarget)
                throw new InvalidOperationException("The isolated target could not be rendered; visible desktop capture is disabled for this request.");

            // Try FlaUI Capture for elements on the default desktop
            if (bitmap == null && element != null) {
                try {
                    bitmap = element.Capture();
                }
                catch {
                    // FlaUI Capture failed (e.g., hidden desktop) — try PrintWindow via element's process
                    var processId = element.Properties.ProcessId.ValueOrDefault;
                    if (processId > 0)
                        bitmap = CaptureProcessWindow(processId);
                }
            }

            // Last resort: capture the whole default desktop
            if (bitmap == null && (pid.HasValue || element != null))
                throw new InvalidOperationException("The selected target could not be captured.");
            if (bitmap == null && _automation != null) {
                var desktopElement = _automation.GetDesktop();
                bitmap = desktopElement.Capture();
            }

            if (bitmap != null) {
                bitmap.Save(outputPath, ImageFormat.Png);
                bitmap.Dispose();
            }
        }
        catch (Exception ex) {
            throw new InvalidOperationException($"Failed to take screenshot: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Capture a process's main window using PrintWindow.
    /// Works for both hidden desktop and default desktop processes.
    /// </summary>
    private Bitmap? CaptureProcessWindow(int pid) {
        var hwnd = ResolvePreferredWindowHandle(pid);
        return NativeMethods.CaptureWindow(hwnd);
    }

    /// <summary>
    /// Drag and drop using mouse simulation.
    /// NOTE: Only works on the default (visible) desktop. Not available for headless-launched processes.
    /// </summary>
    public void DragDrop(AutomationElement source, AutomationElement target) {
        ThrowIfHeadless(source, "drag_drop", "click_element and set_value sequences");
        ThrowIfHeadless(target, "drag_drop", "click_element and set_value sequences");

        var sourceBounds = source.BoundingRectangle;
        var targetBounds = target.BoundingRectangle;

        if (sourceBounds.Width == 0 || targetBounds.Width == 0)
            throw new InvalidOperationException("Source or target element has invalid bounding rectangle");

        // Simulate drag-drop using mouse movements
        var sourceCenter = new Point(
            (int)(sourceBounds.X + sourceBounds.Width / 2),
            (int)(sourceBounds.Y + sourceBounds.Height / 2)
        );

        var targetCenter = new Point(
            (int)(targetBounds.X + targetBounds.Width / 2),
            (int)(targetBounds.Y + targetBounds.Height / 2)
        );

        source.Focus();
        System.Windows.Forms.Cursor.Position = sourceCenter;
        Thread.Sleep(100);

        // Simulate mouse down, move, mouse up
        System.Windows.Forms.SendKeys.SendWait("{LDown}");
        System.Windows.Forms.Cursor.Position = targetCenter;
        Thread.Sleep(200);
        System.Windows.Forms.SendKeys.SendWait("{LUp}");
    }

    /// <summary>
    /// Send keyboard keys using SendKeys simulation.
    /// NOTE: Only works on the default (visible) desktop. Not available for headless-launched processes.
    /// Use type_text/set_value (which use UIA ValuePattern) for text input on headless processes.
    /// </summary>
    public void SendKeys(string keys, int? targetPid = null) {
        var resolvedPid = targetPid ?? _activeProcessId;
        if (resolvedPid.HasValue && IsOnHiddenDesktop(resolvedPid.Value) || !resolvedPid.HasValue && Headless)
            throw new InvalidOperationException(
                "send_keys requires input simulation and is not available for headless processes " +
                "(the target process is running on the hidden desktop). " +
                "Use type_text or set_value (which use UIA ValuePattern) for text input on headless processes.");
        System.Windows.Forms.SendKeys.SendWait(keys);
    }

    /// <summary>
    /// Close application
    /// </summary>
    public void CloseApp(int pid, bool force = false) {
        _logger?.LogInformation("Closing process: {Pid}", pid);
        lock (_lock) {
            if (_launchedProcesses.TryGetValue(pid.ToString(), out var process)) {
                try {
                    if (force) {
                        process.Kill();
                    }
                    else {
                        process.CloseMainWindow();
                        process.WaitForExit(5000);
                        if (!process.HasExited)
                            process.Kill();
                    }
                }
                catch { }
                finally {
                    _launchedProcesses.Remove(pid.ToString());
                    if (_activeProcessId == pid)
                        _activeProcessId = null;
                    _stderrBuffers.TryRemove(pid, out _);
                    _stdoutBuffers.TryRemove(pid, out _);
                    _processDesktops.TryRemove(pid, out _);
                    _processWindows.TryRemove(pid, out _);
                    if (_nativeProcessHandles.TryRemove(pid, out var nativeHandle))
                        NativeMethods.CloseNativeHandle(nativeHandle);
                }
            }
        }
    }

    /// <summary>
    /// Wait for element to appear
    /// </summary>
    public async Task<bool> WaitForElementAsync(string automationId, AutomationElement? parent = null, int timeoutMs = 10000) {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs) {
            if (FindByAutomationId(automationId, parent, 500) != null)
                return true;

            await Task.Delay(100);
        }

        return false;
    }

    /// <summary>
    /// Get all child elements
    /// </summary>
    public AutomationElement[]? GetAllChildren(AutomationElement element) {
        try {
            return element.FindAllChildren();
        }
        catch {
            return null;
        }
    }

    /// <summary>
    /// Build a tree of UI automation elements starting from a root element.
    /// </summary>
    public List<Dictionary<string, object?>> GetElementTree(AutomationElement root, int depth = 3, int maxElements = 50, Func<AutomationElement, string>? cacheElement = null) {
        var result = new List<Dictionary<string, object?>>();
        int elementCount = 0;
        BuildElementTree(root, depth, maxElements, cacheElement, result, ref elementCount);
        return result;
    }

    private void BuildElementTree(AutomationElement parent, int remainingDepth, int maxElements, Func<AutomationElement, string>? cacheElement, List<Dictionary<string, object?>> targetList, ref int elementCount) {
        if (remainingDepth <= 0 || elementCount >= maxElements)
            return;

        var children = GetAllChildren(parent);
        if (children == null)
            return;

        foreach (var child in children) {
            if (elementCount >= maxElements)
                break;

            elementCount++;

            var node = new Dictionary<string, object?> {
                ["name"] = TryGetElementProperty(() => child.Name),
                ["controlType"] = TryGetElementProperty(() => child.ControlType.ToString()),
                ["automationId"] = TryGetElementProperty(() => child.AutomationId),
                ["isEnabled"] = TryGetElementProperty(() => (object)NativeWindows.IsInteractionEnabled(child)),
                ["isOffscreen"] = TryGetElementProperty(() => (object)child.IsOffscreen),
            };

            try {
                var rect = child.BoundingRectangle;
                node["boundingRectangle"] = new Dictionary<string, object> {
                    ["x"] = rect.X,
                    ["y"] = rect.Y,
                    ["width"] = rect.Width,
                    ["height"] = rect.Height
                };
            }
            catch {
                node["boundingRectangle"] = null;
            }

            if (cacheElement != null) {
                node["elementId"] = cacheElement(child);
            }

            var childList = new List<Dictionary<string, object?>>();
            if (remainingDepth > 1 && elementCount < maxElements) {
                BuildElementTree(child, remainingDepth - 1, maxElements, cacheElement, childList, ref elementCount);
            }
            node["children"] = childList;

            targetList.Add(node);
        }
    }

    /// <summary>
    /// Get the status of a process including whether it is running, responding, exit code, and captured stderr.
    /// </summary>
    public Dictionary<string, object?> GetProcessStatus(int pid) {
        var result = new Dictionary<string, object?>();

        Process? process = null;
        lock (_lock) {
            _launchedProcesses.TryGetValue(pid.ToString(), out process);
        }

        // If not in our tracked processes, try to get it from the system
        process ??= TryGetProcessById(pid);

        if (process == null) {
            result["isRunning"] = false;
            result["hasExited"] = true;
            result["exitCode"] = null;
            result["responding"] = false;
            result["mainWindowTitle"] = "";
            result["windowCount"] = 0;
            result["hasModalDialog"] = false;
            result["modalDialogTitle"] = "";
            result["modalDialog"] = null;
            result["stderr"] = GetStderr(pid);
            return result;
        }

        bool hasExited;
        try {
            hasExited = process.HasExited;
        }
        catch // COVERAGE_EXCEPTION: Process access can throw if handle is invalid
        {
            hasExited = true;
        }

        result["isRunning"] = !hasExited;
        result["hasExited"] = hasExited;

        if (hasExited) {
            try {
                result["exitCode"] = process.ExitCode;
            }
            catch {
                // Process.ExitCode can fail for processes obtained via GetProcessById.
                // Fall back to native GetExitCodeProcess for CreateProcess-launched processes.
                if (_nativeProcessHandles.TryGetValue(pid, out var nativeHandle))
                    result["exitCode"] = NativeMethods.GetExitCode(nativeHandle);
                else
                    result["exitCode"] = null;
            }
            result["responding"] = false;
            result["mainWindowTitle"] = "";
            result["windowCount"] = 0;
            result["hasModalDialog"] = false;
            result["modalDialogTitle"] = "";
            result["modalDialog"] = null;
        }
        else {
            result["exitCode"] = null;
            try {
                result["responding"] = process.Responding;
            }
            catch // COVERAGE_EXCEPTION: Responding can throw for processes without a UI
            {
                result["responding"] = false;
            }

            var nativeWindows = ListWindows(pid);
            var nativeModal = nativeWindows.FirstOrDefault(window => window.GetValueOrDefault("isModal") is true);
            result["mainWindowTitle"] = ResolveMainWindowTitle(pid, process);
            result["windowCount"] = nativeWindows.Count;
            result["hasModalDialog"] = nativeModal != null;
            result["modalDialogTitle"] = nativeModal?.GetValueOrDefault("title") ?? string.Empty;
            result["modalDialog"] = nativeModal;
        }

        result["stderr"] = GetStderr(pid);
        return result;
    }

    private string ResolveMainWindowTitle(int pid, Process? process) {
        try {
            var mainWindow = GetMainWindow(pid);
            var resolvedTitle = mainWindow?.Name;
            if (!string.IsNullOrWhiteSpace(resolvedTitle))
                return resolvedTitle;
        }
        catch { }

        try {
            return process?.MainWindowTitle ?? "";
        }
        catch {
            return "";
        }
    }

    /// <summary>
    /// Get captured stderr output for a process.
    /// </summary>
    internal string GetStderr(int pid) {
        return _stderrBuffers.TryGetValue(pid, out var buffer) ? buffer.ToString() : "";
    }

    /// <summary>
    /// Select an item in a combo box, list box, or similar selection control.
    /// Handles the expand-find-select pattern automatically.
    /// </summary>
    public string SelectItem(AutomationElement element, string? value = null, int? index = null) {
        NativeWindows.RequireInteraction(element);
        if (value == null && index == null)
            throw new ArgumentException("Either value or index must be provided");

        if (element.ControlType == ControlType.List) {
            var listHandle = (IntPtr)element.Properties.NativeWindowHandle.Value;
            if (NativeListItems.Supports(listHandle))
                return NativeListItems.Select(listHandle, value, index);
        }
        if (element.ControlType == ControlType.ComboBox) {
            var handle = (IntPtr)element.Properties.NativeWindowHandle.Value;
            if (NativeComboItems.Supports(handle))
                return NativeComboItems.Select(handle, value, index);
        }
        // COVERAGE_EXCEPTION: FlaUI pattern interactions require real UI controls
        try {
            // Try to expand the control first (for combo boxes)
            var expandPattern = element.Patterns.ExpandCollapse.PatternOrDefault;
            if (expandPattern != null) {
                expandPattern.Expand();
                Thread.Sleep(200); // Wait for dropdown to appear
            }

            // Get child items
            var children = element.FindAllChildren();
            if (children == null || children.Length == 0)
                throw new InvalidOperationException("No items found in the selection control");

            AutomationElement? targetItem = null;

            if (value != null) {
                // Find by text value
                foreach (var child in children) {
                    try {
                        if (string.Equals(child.Name, value, StringComparison.OrdinalIgnoreCase)) {
                            targetItem = child;
                            break;
                        }
                    }
                    catch { }
                }

                if (targetItem == null)
                    throw new InvalidOperationException($"Item with value '{value}' not found in the selection control");
            }
            else if (index != null) {
                if (index.Value < 0 || index.Value >= children.Length)
                    throw new ArgumentOutOfRangeException(nameof(index), $"Index {index.Value} is out of range. Control has {children.Length} items.");

                targetItem = children[index.Value];
            }

            // Try SelectionItemPattern first
            var selectionPattern = targetItem!.Patterns.SelectionItem.PatternOrDefault;
            if (selectionPattern != null) {
                selectionPattern.Select();
            }
            else {
                // Fall back to scrolling into view and clicking
                var scrollPattern = targetItem.Patterns.ScrollItem.PatternOrDefault;
                if (scrollPattern != null) {
                    scrollPattern.ScrollIntoView();
                    Thread.Sleep(100);
                }
                ThrowIfHeadless(targetItem, "Select item without SelectionItemPattern", "a native combo/list selection or a control with SelectionItemPattern");
                targetItem.Click();
            }

            // Collapse if we expanded
            if (expandPattern != null) {
                try { expandPattern.Collapse(); }
                catch { }
            }

            return targetItem.Name ?? "";
        }
        catch (ArgumentException) { throw; }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex) {
            throw new InvalidOperationException($"Failed to select item: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Navigate and click a menu item in a menu bar or context menu.
    /// </summary>
    public Dictionary<string, object?> ClickMenuItem(string[] menuPath, int? pid = null) {
        var target = pid ?? _activeProcessId;
        return target.HasValue
            ? OnProcessDesktop(target.Value, () => ClickMenuItemCore(menuPath, target))
            : ClickMenuItemCore(menuPath, target);
    }

    private Dictionary<string, object?> ClickMenuItemCore(string[] menuPath, int? pid) {
        if (menuPath == null || menuPath.Length == 0)
            throw new ArgumentException("menuPath must contain at least one menu item name");

        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var resolvedPid = pid ?? _activeProcessId;
        var beforeWindows = resolvedPid != null ? ListWindows(resolvedPid.Value) : null;

        // Always search menus from desktop scope and filter by pid when available.
        // This avoids getting stuck on a child window/form that has no menu bar.
        var hidden = resolvedPid.HasValue && IsOnHiddenDesktop(resolvedPid.Value);
        var searchRoot = hidden ? GetMainWindow(resolvedPid!.Value)
            ?? throw new InvalidOperationException("The isolated process has no main window.") : _automation.GetDesktop();

        var matchedPath = new List<string>(menuPath.Length);
        var currentParent = searchRoot;

        for (int i = 0; i < menuPath.Length; i++) {
            var menuItem = FindMenuItemWithTolerance(currentParent, menuPath[i], i == 0, resolvedPid);
            if (menuItem == null) {
                var available = i == 0
                    ? string.Join(", ", GetTopLevelMenuItemNames(currentParent, resolvedPid))
                    : "(submenu not found)";
                throw new InvalidOperationException(
                    $"Menu item '{menuPath[i]}' not found at level {i} of path [{string.Join(" > ", menuPath)}]. Available at this level: {available}");
            }

            matchedPath.Add(menuItem.Name ?? menuPath[i]);

            if (i < menuPath.Length - 1) {
                var expandPattern = menuItem.Patterns.ExpandCollapse.PatternOrDefault;
                if (expandPattern != null)
                    expandPattern.Expand();
                else {
                    ThrowIfHeadless(menuItem, "Expand menu without ExpandCollapsePattern");
                    menuItem.Click();
                }

                Thread.Sleep(220);
                currentParent = hidden ? menuItem : _automation.GetDesktop();
            }
            else {
                var invokePattern = menuItem.Patterns.Invoke.PatternOrDefault;
                if (invokePattern != null)
                    invokePattern.Invoke();
                else {
                    ThrowIfHeadless(menuItem, "Invoke menu without InvokePattern");
                    menuItem.Click();
                }
            }
        }

        Thread.Sleep(250);

        var result = new Dictionary<string, object?> {
            ["resolvedPid"] = resolvedPid,
            ["matchedPath"] = matchedPath,
            ["clickedPath"] = string.Join(" > ", matchedPath)
        };

        if (resolvedPid != null) {
            var afterWindows = ListWindows(resolvedPid.Value);
            var openedWindows = ComputeOpenedWindows(beforeWindows ?? [], afterWindows);
            var (modalWindow, _, mainHandle) = GetProcessWindowSnapshot(resolvedPid.Value);

            result["openedWindows"] = openedWindows;
            result["hasModalDialog"] = modalWindow != null;
            result["modalDialog"] = modalWindow != null ? BuildWindowInfo(modalWindow, mainHandle) : null;
        }

        return result;
    }

    private static List<Dictionary<string, object?>> ComputeOpenedWindows(
        List<Dictionary<string, object?>> before,
        List<Dictionary<string, object?>> after) {

        var beforeKeys = new HashSet<string>(before.Select(BuildWindowIdentityKey), StringComparer.OrdinalIgnoreCase);
        return after
            .Where(w => !beforeKeys.Contains(BuildWindowIdentityKey(w)))
            .ToList();
    }

    private static string BuildWindowIdentityKey(Dictionary<string, object?> window) {
        static string ReadValue(Dictionary<string, object?> source, string key) =>
            source.TryGetValue(key, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

        return string.Join("|", ReadValue(window, "title"), ReadValue(window, "className"), ReadValue(window, "nativeWindowHandle"));
    }

    private List<string> GetTopLevelMenuItemNames(AutomationElement root, int? targetPid) {
        var names = new List<string>();
        var candidates = GetMenuCandidates(root, topLevelOnly: true, targetPid: targetPid);
        foreach (var candidate in candidates) {
            try {
                var name = candidate.Name;
                if (!string.IsNullOrWhiteSpace(name))
                    names.Add(name);
            }
            catch { }
        }

        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private AutomationElement? FindMenuItemWithTolerance(
        AutomationElement searchRoot,
        string requestedName,
        bool topLevelOnly,
        int? targetPid) {

        var normalizedTarget = NormalizeForMatch(requestedName);
        if (string.IsNullOrEmpty(normalizedTarget))
            return null;

        var deadline = Stopwatch.StartNew();
        const int timeoutMs = 5000;

        while (deadline.ElapsedMilliseconds < timeoutMs) {
            var candidates = GetMenuCandidates(searchRoot, topLevelOnly, targetPid);
            AutomationElement? best = null;
            var bestScore = int.MinValue;

            foreach (var candidate in candidates) {
                string candidateName;
                try { candidateName = candidate.Name ?? string.Empty; }
                catch { continue; }

                var score = ComputeMenuNameMatchScore(candidateName, requestedName, normalizedTarget);
                if (score == int.MinValue)
                    continue;

                if (IsElementVisible(candidate))
                    score += 400;

                if (targetPid != null && GetElementProcessId(candidate) == targetPid.Value)
                    score += 150;

                if (score > bestScore) {
                    bestScore = score;
                    best = candidate;
                }
            }

            if (best != null)
                return best;

            Thread.Sleep(120);
        }

        return null;
    }

    private List<AutomationElement> GetMenuCandidates(AutomationElement root, bool topLevelOnly, int? targetPid) {
        var candidates = new List<AutomationElement>();
        var rootType = TryGetControlType(root);

        if (topLevelOnly && rootType == ControlType.Window) {
            var menuBars = root.FindAllChildren()
                .Where(c => HasControlType(c, ControlType.MenuBar))
                .OrderBy(c => {
                    try { return c.BoundingRectangle.Y; }
                    catch { return int.MaxValue; }
                });

            foreach (var menuBar in menuBars) {
                var items = menuBar.FindAllChildren().Where(c => HasControlType(c, ControlType.MenuItem));
                candidates.AddRange(items);
            }
        }
        else if (rootType == ControlType.MenuItem && !topLevelOnly) {
            candidates.AddRange(root.FindAllDescendants().Where(c => HasControlType(c, ControlType.MenuItem)));
        }
        else if (rootType == ControlType.MenuBar || rootType == ControlType.Menu || rootType == ControlType.MenuItem) {
            candidates.AddRange(root.FindAllChildren().Where(c => HasControlType(c, ControlType.MenuItem)));
        }
        else {
            candidates.AddRange(root.FindAllDescendants().Where(c => HasControlType(c, ControlType.MenuItem)));
        }

        if (targetPid != null)
            candidates = candidates.Where(c => GetElementProcessId(c) == targetPid.Value).ToList();

        return candidates;
    }

    private static Process? TryGetProcessById(int pid) {
        try {
            return Process.GetProcessById(pid);
        }
        catch {
            return null;
        }
    }

    private static object? TryGetElementProperty(Func<object?> getter) {
        try {
            return getter();
        }
        catch {
            return null;
        }
    }

    public void Dispose() {
        lock (_lock) {
            foreach (var process in _launchedProcesses.Values) {
                try {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch { }
            }

            _launchedProcesses.Clear();
            _activeProcessId = null;
            _stderrBuffers.Clear();
            _stdoutBuffers.Clear();
            _processDesktops.Clear();
            _processWindows.Clear();
            foreach (var handle in _nativeProcessHandles.Values)
                NativeMethods.CloseNativeHandle(handle);
            _nativeProcessHandles.Clear();
        }

        _automation?.Dispose();
        _automation = null;

        if (_hiddenDesktop != IntPtr.Zero) {
            NativeMethods.CloseHiddenDesktop(_hiddenDesktop);
            _hiddenDesktop = IntPtr.Zero;
        }
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    public async Task<(bool matched, string? actualValue, long elapsedMs)> WaitForConditionAsync(
        AutomationElement element, string propertyName, string expectedValue,
        string comparison = "equals", int timeoutMs = 10000) {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs) {
            var value = GetProperty(element, propertyName);
            var actual = value?.ToString();

            if (CompareValues(actual, expectedValue, comparison))
                return (true, actual, stopwatch.ElapsedMilliseconds);

            await Task.Delay(100);
        }

        // Final check
        var finalValue = GetProperty(element, propertyName)?.ToString();
        return (CompareValues(finalValue, expectedValue, comparison), finalValue, stopwatch.ElapsedMilliseconds);
    }

    private static bool CompareValues(string? actual, string expected, string comparison) {
        return comparison.ToLower() switch {
            "equals" => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
            "contains" => actual != null && actual.Contains(expected, StringComparison.OrdinalIgnoreCase),
            "not_equals" => !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
            "greater_than" => double.TryParse(actual, out var a) && double.TryParse(expected, out var b) && a > b,
            "less_than" => double.TryParse(actual, out var c) && double.TryParse(expected, out var d) && c < d,
            _ => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
        };
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    public (string previousState, string currentState) Toggle(AutomationElement element, string? desiredState = null) {
        NativeWindows.RequireInteraction(element);
        var togglePattern = element.Patterns.Toggle.PatternOrDefault
            ?? throw new InvalidOperationException("Element does not support TogglePattern (not a checkbox, radio button, or toggle button)");

        var previousState = togglePattern.ToggleState.ValueOrDefault.ToString();

        if (desiredState == null) {
            // Just toggle once
            togglePattern.Toggle();
        }
        else {
            var target = desiredState.ToLower() switch {
                "on" => ToggleState.On,
                "off" => ToggleState.Off,
                "indeterminate" => ToggleState.Indeterminate,
                _ => throw new ArgumentException($"Invalid desiredState '{desiredState}'. Use 'on', 'off', or 'indeterminate'.")
            };

            // Toggle until we reach the desired state (max 3 cycles to handle tri-state)
            for (int i = 0; i < 3; i++) {
                if (togglePattern.ToggleState.ValueOrDefault == target)
                    break;
                togglePattern.Toggle();
            }
        }

        var currentState = togglePattern.ToggleState.ValueOrDefault.ToString();
        return (previousState, currentState);
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    public Dictionary<string, object> Scroll(AutomationElement element, string direction, int amount = 1, string scrollType = "line") {
        var scrollPattern = element.Patterns.Scroll.PatternOrDefault
            ?? throw new InvalidOperationException("Element does not support ScrollPattern (not a scrollable control)");

        var scrollAmount = scrollType.ToLower() == "page"
            ? FlaUI.Core.Definitions.ScrollAmount.LargeIncrement
            : FlaUI.Core.Definitions.ScrollAmount.SmallIncrement;

        var scrollAmountBack = scrollType.ToLower() == "page"
            ? FlaUI.Core.Definitions.ScrollAmount.LargeDecrement
            : FlaUI.Core.Definitions.ScrollAmount.SmallDecrement;

        for (int i = 0; i < amount; i++) {
            switch (direction.ToLower()) {
                case "down":
                    scrollPattern.Scroll(FlaUI.Core.Definitions.ScrollAmount.NoAmount, scrollAmount);
                    break;
                case "up":
                    scrollPattern.Scroll(FlaUI.Core.Definitions.ScrollAmount.NoAmount, scrollAmountBack);
                    break;
                case "right":
                    scrollPattern.Scroll(scrollAmount, FlaUI.Core.Definitions.ScrollAmount.NoAmount);
                    break;
                case "left":
                    scrollPattern.Scroll(scrollAmountBack, FlaUI.Core.Definitions.ScrollAmount.NoAmount);
                    break;
                default:
                    throw new ArgumentException($"Invalid direction '{direction}'. Use up, down, left, or right.");
            }
        }

        return new Dictionary<string, object> {
            ["horizontalPercent"] = scrollPattern.HorizontalScrollPercent.ValueOrDefault,
            ["verticalPercent"] = scrollPattern.VerticalScrollPercent.ValueOrDefault,
            ["horizontallyScrollable"] = scrollPattern.HorizontallyScrollable.ValueOrDefault,
            ["verticallyScrollable"] = scrollPattern.VerticallyScrollable.ValueOrDefault
        };
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    public Dictionary<string, object?> GetTableData(AutomationElement element, int startRow = 0, int rowCount = 50, int[]? columns = null) {
        var pattern = element.Patterns.Grid.PatternOrDefault;
        if (pattern != null) {
            var headers = new List<string>();
            try {
                var header = element.AsDataGridView().Header;
                if (header != null) headers.AddRange(header.Columns.Select(c => c.Name));
            } catch { /* A generic UIA grid may not expose a WinForms header. */ }
            return GridPage.Read(pattern.RowCount.Value, pattern.ColumnCount.Value, startRow, rowCount, columns, headers,
                (r, c) => {
                    var cell = pattern.GetItem(r, c);
                    return cell.Patterns.Value.PatternOrDefault?.Value.Value ?? cell.Name;
                });
        }
        // Try DataGridView first (WinForms-specific), then fall back to Grid (generic UIA)
        try {
            var dgv = element.AsDataGridView();
            var rows = dgv.Rows;
            var header = dgv.Header;

            var headers = new List<string>();
            if (header != null) {
                foreach (var col in header.Columns)
                    headers.Add(col.Text ?? "");
            }

            var totalRows = rows.Length;
            var endRow = Math.Min(startRow + rowCount, totalRows);
            var resultRows = new List<Dictionary<string, object?>>();

            for (int r = startRow; r < endRow; r++) {
                var row = rows[r];
                var cells = row.Cells;
                var cellValues = new List<string?>();

                if (columns != null) {
                    foreach (var colIdx in columns) {
                        if (colIdx < cells.Length)
                            cellValues.Add(cells[colIdx].Value);
                        else
                            cellValues.Add(null);
                    }
                }
                else {
                    foreach (var cell in cells)
                        cellValues.Add(cell.Value);
                }

                resultRows.Add(new Dictionary<string, object?> {
                    ["rowIndex"] = r,
                    ["cells"] = cellValues
                });
            }

            return new Dictionary<string, object?> {
                ["rowCount"] = totalRows,
                ["columnCount"] = headers.Count > 0 ? headers.Count : (rows.Length > 0 ? rows[0].Cells.Length : 0),
                ["headers"] = headers,
                ["rows"] = resultRows
            };
        }
        catch {
            // Fall back to Grid pattern
            return GetTableDataViaGrid(element, startRow, rowCount, columns);
        }
    }

    private Dictionary<string, object?> GetTableDataViaGrid(AutomationElement element, int startRow, int rowCount, int[]? columns) {
        var grid = element.AsGrid();
        var header = grid.Header;
        var rows = grid.Rows;

        var headers = new List<string>();
        if (header != null) {
            foreach (var item in header.Columns)
                headers.Add(item.Name ?? "");
        }

        var totalRows = rows.Length;
        var endRow = Math.Min(startRow + rowCount, totalRows);
        var resultRows = new List<Dictionary<string, object?>>();

        for (int r = startRow; r < endRow; r++) {
            var row = rows[r];
            var cells = row.Cells;
            var cellValues = new List<string?>();

            if (columns != null) {
                foreach (var colIdx in columns) {
                    if (colIdx < cells.Length)
                        cellValues.Add(cells[colIdx].Name ?? cells[colIdx].Properties.Name.ValueOrDefault);
                    else
                        cellValues.Add(null);
                }
            }
            else {
                foreach (var cell in cells)
                    cellValues.Add(cell.Name ?? cell.Properties.Name.ValueOrDefault);
            }

            resultRows.Add(new Dictionary<string, object?> {
                ["rowIndex"] = r,
                ["cells"] = cellValues
            });
        }

        return new Dictionary<string, object?> {
            ["rowCount"] = totalRows,
            ["columnCount"] = headers.Count > 0 ? headers.Count : (rows.Length > 0 ? rows[0].Cells.Length : 0),
            ["headers"] = headers,
            ["rows"] = resultRows
        };
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements which cannot be created in unit tests
    public (string? previousValue, string? newValue) SetTableCell(AutomationElement element, int row, int column, string value) {
        var gridPattern = element.Patterns.Grid.PatternOrDefault;
        if (gridPattern != null) {
            if (row < 0 || row >= gridPattern.RowCount.Value || column < 0 || column >= gridPattern.ColumnCount.Value)
                throw new ArgumentOutOfRangeException(nameof(row), "Cell outside the grid.");
            var target = gridPattern.GetItem(row, column);
            var editable = target.Patterns.Value.PatternOrDefault;
            if (editable == null || editable.IsReadOnly)
                throw new InvalidOperationException("The selected cell does not expose an editable ValuePattern.");
            var before = editable.Value.Value;
            editable.SetValue(value);
            return (before, editable.Value.Value);
        }
        // Try DataGridView first, then Grid
        try {
            var dgv = element.AsDataGridView();
            var rows = dgv.Rows;
            if (row >= rows.Length)
                throw new ArgumentOutOfRangeException(nameof(row), $"Row {row} is out of range (0-{rows.Length - 1})");

            var cells = rows[row].Cells;
            if (column >= cells.Length)
                throw new ArgumentOutOfRangeException(nameof(column), $"Column {column} is out of range (0-{cells.Length - 1})");

            var cell = cells[column];
            var previousValue = cell.Value;

            // Try ValuePattern on the cell
            var valuePattern = cell.Patterns.Value.PatternOrDefault;
            if (valuePattern != null && !valuePattern.IsReadOnly) {
                valuePattern.SetValue(value);
            }
            else {
                // Fall back: click cell to enter edit mode, then set value
                cell.Click();
                Thread.Sleep(200);

                // Find the edit control that appeared
                var editor = cell.FindFirstChild();
                if (editor != null) {
                    var editorValuePattern = editor.Patterns.Value.PatternOrDefault;
                    if (editorValuePattern != null)
                        editorValuePattern.SetValue(value);
                }
            }

            return (previousValue, value);
        }
        catch (ArgumentOutOfRangeException) { throw; }
        catch {
            return SetTableCellViaGrid(element, row, column, value);
        }
    }

    // COVERAGE_EXCEPTION: Window management requires live UIA elements
    public Dictionary<string, object?> ManageWindow(int pid, string action, int? width = null, int? height = null, int? x = null, int? y = null) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var mainWindow = GetMainWindow(pid)
            ?? throw new InvalidOperationException($"Could not find main window for process {pid}");

        var window = mainWindow.AsWindow();
        var windowPattern = mainWindow.Patterns.Window.PatternOrDefault;
        var transformPattern = mainWindow.Patterns.Transform.PatternOrDefault;

        switch (action.ToLower()) {
            case "maximize":
                if (windowPattern != null)
                    windowPattern.SetWindowVisualState(FlaUI.Core.Definitions.WindowVisualState.Maximized);
                else
                    throw new InvalidOperationException("Window does not support WindowPattern");
                break;
            case "minimize":
                if (windowPattern != null)
                    windowPattern.SetWindowVisualState(FlaUI.Core.Definitions.WindowVisualState.Minimized);
                else
                    throw new InvalidOperationException("Window does not support WindowPattern");
                break;
            case "restore":
                if (windowPattern != null)
                    windowPattern.SetWindowVisualState(FlaUI.Core.Definitions.WindowVisualState.Normal);
                else
                    throw new InvalidOperationException("Window does not support WindowPattern");
                break;
            case "resize":
                if (transformPattern != null && transformPattern.CanResize.ValueOrDefault)
                    transformPattern.Resize(width ?? 800, height ?? 600);
                else
                    throw new InvalidOperationException("Window does not support resizing via TransformPattern");
                break;
            case "move":
                if (transformPattern != null && transformPattern.CanMove.ValueOrDefault)
                    transformPattern.Move(x ?? 0, y ?? 0);
                else
                    throw new InvalidOperationException("Window does not support moving via TransformPattern");
                break;
            case "close":
                window.Close();
                break;
            default:
                throw new ArgumentException($"Invalid action '{action}'. Use maximize, minimize, restore, resize, move, or close.");
        }

        // Return current state
        var rect = mainWindow.BoundingRectangle;
        var state = windowPattern?.WindowVisualState.ValueOrDefault.ToString() ?? "unknown";
        return new Dictionary<string, object?> {
            ["windowState"] = state,
            ["boundingRectangle"] = new Dictionary<string, int> {
                ["x"] = (int)rect.X,
                ["y"] = (int)rect.Y,
                ["width"] = (int)rect.Width,
                ["height"] = (int)rect.Height
            }
        };
    }

    // COVERAGE_EXCEPTION: Window enumeration requires live processes
    public List<Dictionary<string, object?>> ListWindows(int pid) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var desktop = GetDesktopForProcess(pid);
        if (desktop != IntPtr.Zero)
            return NativeWindows.ListOnDesktop(pid, desktop, GetOrFindWindowHandle(pid, desktop));

        return OnProcessDesktop(pid, () => {
            var mainHandle = GetNativeWindowHandle(GetMainWindow(pid));
            var scored = EnumerateProcessWindowsOnCurrentDesktop(pid)
                .Select(win => (Score: ScoreWindowCandidate(win, mainHandle), Window: win))
                .OrderByDescending(x => x.Score)
                .ToList();

            var output = new List<Dictionary<string, object?>>(scored.Count);
            for (var i = 0; i < scored.Count; i++) {
                var info = BuildWindowInfo(scored[i].Window, mainHandle);
                info["score"] = scored[i].Score;
                info["windowIndex"] = i;
                output.Add(info);
            }

            return output;
        });
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements
    public string RaiseEvent(AutomationElement element, string eventName) {
        NativeWindows.RequireInteraction(element);
        switch (eventName.ToLower()) {
            case "invoke":
                var invokePattern = element.Patterns.Invoke.PatternOrDefault
                    ?? throw new InvalidOperationException("Element does not support InvokePattern");
                invokePattern.Invoke();
                return "Invoked";
            case "toggle":
                var togglePattern = element.Patterns.Toggle.PatternOrDefault
                    ?? throw new InvalidOperationException("Element does not support TogglePattern");
                togglePattern.Toggle();
                return $"Toggled to {togglePattern.ToggleState.ValueOrDefault}";
            case "expand":
                var expandPattern = element.Patterns.ExpandCollapse.PatternOrDefault
                    ?? throw new InvalidOperationException("Element does not support ExpandCollapsePattern");
                expandPattern.Expand();
                return "Expanded";
            case "collapse":
                var collapsePattern = element.Patterns.ExpandCollapse.PatternOrDefault
                    ?? throw new InvalidOperationException("Element does not support ExpandCollapsePattern");
                collapsePattern.Collapse();
                return "Collapsed";
            case "select":
                var selectionPattern = element.Patterns.SelectionItem.PatternOrDefault
                    ?? throw new InvalidOperationException("Element does not support SelectionItemPattern");
                selectionPattern.Select();
                return "Selected";
            case "scroll_into_view":
                var scrollItemPattern = element.Patterns.ScrollItem.PatternOrDefault
                    ?? throw new InvalidOperationException("Element does not support ScrollItemPattern");
                scrollItemPattern.ScrollIntoView();
                return "Scrolled into view";
            default:
                throw new ArgumentException(
                    $"Unknown event '{eventName}'. Supported: invoke, toggle, expand, collapse, select, scroll_into_view");
        }
    }

    // COVERAGE_EXCEPTION: UIA event handlers require live automation and COM management
    public async Task<(bool fired, string? eventDetails, long elapsedMs)> ListenForEventAsync(
        AutomationElement? element, string eventType, int timeoutMs = 10000) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        // UIA event registration has COM threading requirements that make it fragile.
        // We use a polling-based approach instead, which is more reliable:
        // - focus_changed: poll FocusedElement
        // - structure_changed: poll child count
        // - property_changed: use wait_for_condition instead (recommend to caller)
        var stopwatch = Stopwatch.StartNew();

        switch (eventType.ToLower()) {
            case "focus_changed": {
                    var initialFocused = _automation.FocusedElement();
                    var initialName = initialFocused?.Name ?? "";
                    var initialId = initialFocused?.AutomationId ?? "";

                    while (stopwatch.ElapsedMilliseconds < timeoutMs) {
                        await Task.Delay(100);
                        try {
                            var current = _automation.FocusedElement();
                            var currentName = current?.Name ?? "";
                            var currentId = current?.AutomationId ?? "";
                            if (currentName != initialName || currentId != initialId)
                                return (true, $"Focus changed to: {currentName} ({current?.ControlType})", stopwatch.ElapsedMilliseconds);
                        }
                        catch { /* element may be gone */ }
                    }
                    return (false, null, stopwatch.ElapsedMilliseconds);
                }

            case "structure_changed": {
                    var root = element ?? _automation.GetDesktop();
                    int initialCount;
                    try { initialCount = root.FindAllChildren().Length; }
                    catch { initialCount = 0; }

                    while (stopwatch.ElapsedMilliseconds < timeoutMs) {
                        await Task.Delay(100);
                        try {
                            var currentCount = root.FindAllChildren().Length;
                            if (currentCount != initialCount)
                                return (true, $"Child count changed from {initialCount} to {currentCount}", stopwatch.ElapsedMilliseconds);
                        }
                        catch { /* element may be gone */ }
                    }
                    return (false, null, stopwatch.ElapsedMilliseconds);
                }

            case "property_changed":
                // Property changes are better served by wait_for_condition
                return (false, "Use wait_for_condition for property change detection — it provides comparison operators and specific property targeting", 0);

            default:
                throw new ArgumentException(
                    $"Unknown event type '{eventType}'. Supported: focus_changed, structure_changed, property_changed");
        }
    }

    // COVERAGE_EXCEPTION: Context menu operations require live UIA elements
    public AutomationElement? OpenContextMenu(AutomationElement element) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        var pid = element.Properties.ProcessId.ValueOrDefault;

        if (IsOnHiddenDesktop(pid)) {
            // Hidden desktop: use WM_CONTEXTMENU message (works across desktops)
            var hwnd = (IntPtr)element.Properties.NativeWindowHandle.ValueOrDefault;
            if (hwnd == IntPtr.Zero) {
                // Element doesn't have its own HWND — try the parent window
                hwnd = GetOrFindWindowHandle(pid, GetDesktopForProcess(pid));
            }
            if (hwnd != IntPtr.Zero) {
                NativeMethods.SendContextMenuMessage(hwnd);
                Thread.Sleep(300);
            }
        }
        else {
            // Default desktop: try mouse right-click (most reliable for visible windows)
            element.RightClick();
            Thread.Sleep(300);
        }

        // Find the context menu that appeared
        var menuCondition = new PropertyCondition(
            _automation.PropertyLibrary.Element.ControlType,
            FlaUI.Core.Definitions.ControlType.Menu);

        // Search on the correct desktop
        AutomationElement[]? menus = null;
        if (IsOnHiddenDesktop(pid)) {
            menus = OnProcessDesktop(pid, () => {
                var desktop = _automation!.GetDesktop();
                return desktop.FindAllChildren(menuCondition);
            });
        }
        else {
            var desktop = _automation.GetDesktop();
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 2000) {
                menus = desktop.FindAllChildren(menuCondition);
                if (menus.Length > 0)
                    break;
                Thread.Sleep(100);
            }
        }

        if (menus != null && menus.Length > 0)
            return menus[^1]; // Return the most recently opened menu

        return null;
    }

    // COVERAGE_EXCEPTION: Clipboard requires STA thread and live Windows session
    public string? GetClipboardText() {
        string? result = null;
        var thread = new Thread(() => {
            try {
                if (System.Windows.Forms.Clipboard.ContainsText())
                    result = System.Windows.Forms.Clipboard.GetText();
            }
            catch { /* clipboard may be locked */ }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(3000);
        return result;
    }

    // COVERAGE_EXCEPTION: Clipboard requires STA thread and live Windows session
    public void SetClipboardText(string text) {
        var thread = new Thread(() => {
            try {
                System.Windows.Forms.Clipboard.SetText(text);
            }
            catch { /* clipboard may be locked */ }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(3000);
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements
    public string? GetTooltipText(AutomationElement element) {
        // Try HelpText property first (most common for tooltips)
        try {
            var helpText = element.Properties.HelpText.ValueOrDefault;
            if (!string.IsNullOrEmpty(helpText))
                return helpText;
        }
        catch { /* not available */ }

        // Try LegacyIAccessible description
        var legacyPattern = element.Patterns.LegacyIAccessible.PatternOrDefault;
        if (legacyPattern != null) {
            try {
                var description = legacyPattern.Description.ValueOrDefault;
                if (!string.IsNullOrEmpty(description))
                    return description;
            }
            catch { /* not available */ }
        }

        // Try finding a tooltip child/popup
        try {
            element.Focus();
            Thread.Sleep(500); // Wait for tooltip to appear

            if (_automation == null)
                return null;
            var desktop = _automation.GetDesktop();
            var tooltipCondition = new PropertyCondition(
                _automation.PropertyLibrary.Element.ControlType,
                FlaUI.Core.Definitions.ControlType.ToolTip);
            var tooltip = desktop.FindFirstChild(tooltipCondition);
            if (tooltip != null)
                return tooltip.Name;
        }
        catch { /* tooltip search failed */ }

        return null;
    }

    // COVERAGE_EXCEPTION: Pattern-based methods require live UIA elements
    public AutomationElement[]? FindAllMatching(string? automationId = null, string? name = null,
        string? className = null, string? controlType = null, AutomationElement? parent = null, int timeoutMs = 5000) {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        ConditionBase condition;
        if (automationId != null)
            condition = new PropertyCondition(_automation.PropertyLibrary.Element.AutomationId, automationId);
        else if (name != null)
            condition = new PropertyCondition(_automation.PropertyLibrary.Element.Name, name);
        else if (className != null)
            condition = new PropertyCondition(_automation.PropertyLibrary.Element.ClassName, className);
        else if (controlType != null) {
            var ct = Enum.Parse<ControlType>(controlType, true);
            condition = new PropertyCondition(_automation.PropertyLibrary.Element.ControlType, ct);
        }
        else
            throw new ArgumentException("At least one search criterion (automationId, name, className, controlType) is required");

        return FindAll(condition, parent, timeoutMs);
    }

    // COVERAGE_EXCEPTION: Focus operations require live UIA desktop
    public AutomationElement? GetFocusedElement() {
        if (_automation == null)
            throw new ObjectDisposedException(nameof(AutomationHelper));

        try {
            return _automation.FocusedElement();
        }
        catch {
            return null;
        }
    }

    private (string? previousValue, string? newValue) SetTableCellViaGrid(AutomationElement element, int row, int column, string value) {
        var grid = element.AsGrid();
        var rows = grid.Rows;
        if (row >= rows.Length)
            throw new ArgumentOutOfRangeException(nameof(row), $"Row {row} is out of range (0-{rows.Length - 1})");

        var cells = rows[row].Cells;
        if (column >= cells.Length)
            throw new ArgumentOutOfRangeException(nameof(column), $"Column {column} is out of range (0-{cells.Length - 1})");

        var cell = cells[column];
        var previousValue = cell.Name;

        var valuePattern = cell.Patterns.Value.PatternOrDefault;
        if (valuePattern != null && !valuePattern.IsReadOnly) {
            valuePattern.SetValue(value);
        }

        return (previousValue, value);
    }
}
