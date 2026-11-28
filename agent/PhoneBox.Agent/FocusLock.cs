using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// Force Focus Mode: locks the desktop to a captured set of allowed windows (for example, Brave + VS Code side by side)
/// for a chosen duration. While active on Windows, blocks switching to other windows, blocks Alt+F4 / Ctrl+Shift+W /
/// Win / Alt+Tab / Alt+Esc / Ctrl+Esc, disables SC_CLOSE, and swallows mouse clicks on the top-right close (X) button
/// of locked windows (including Chromium/Electron custom titlebars) until the timer expires or Focus Mode is turned off.
/// </summary>
public sealed class FocusLock : BackgroundService
{
    public const int DefaultMinutes = 25;
    public const int MaxMinutes = 480;

    private readonly ConfigStore _cfg;
    private readonly ILogger<FocusLock> _log;
    private readonly Lock _gate = new();

    private bool _active;
    private long _startedUtcMs;
    private long _untilUtcMs;
    private bool _blockTaskbar = true;
    private List<WindowInfo> _lockedWindows = [];
    private HashSet<long> _allowedHwnds = [];
    private long _lastAllowedHwnd;
    private int _blockedSwitches;
    private int _blockedCloses;

#if WINDOWS
    private Thread? _hookThread;
    private uint _hookThreadId;
    private volatile bool _stopHooks;
    private bool _swallowingCloseClick;
    private readonly HashSet<nint> _disabledCloseHwnds = [];
#endif

    public sealed record WindowInfo(string Hwnd, string Title, string App, bool Minimized);

    public sealed record FocusSnapshot(
        bool Active,
        bool Supported,
        long? StartedUtcMs,
        long? UntilUtcMs,
        int RemainingSec,
        int TotalSec,
        int BlockedSwitches,
        int BlockedCloses,
        bool BlockTaskbar,
        IReadOnlyList<WindowInfo> Windows);

    public sealed record ActionResult(bool Ok, string? Error, FocusSnapshot State);

    internal Func<long> ClockUtcMs { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal Func<IReadOnlyList<WindowInfo>>? TestListWindows { get; set; }
    internal Func<long>? TestGetForegroundHwnd { get; set; }
    internal Action<long>? TestBringToFront { get; set; }
    internal Action<long>? TestMinimizeWindow { get; set; }
    internal Func<long, bool>? TestIsWindow { get; set; }
    internal Action<IReadOnlyList<long>>? TestHooksStarted { get; set; }
    internal Action? TestHooksStopped { get; set; }

    public FocusLock(ConfigStore cfg, ILogger<FocusLock> log)
    {
        _cfg = cfg;
        _log = log;
    }

    public bool IsSupported =>
#if WINDOWS
        true;
#else
        TestListWindows is not null;
#endif

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _active && _untilUtcMs > ClockUtcMs();
            }
        }
    }

    public FocusSnapshot Snapshot()
    {
        lock (_gate)
        {
            var now = ClockUtcMs();
            if (!_active || _untilUtcMs <= now)
            {
                return new(false, IsSupported, null, null, 0, 0, 0, 0, _blockTaskbar, []);
            }
            var rem = (int)Math.Ceiling((_untilUtcMs - now) / 1000.0);
            var tot = Math.Max(1, (int)Math.Round((_untilUtcMs - _startedUtcMs) / 1000.0));
            return new(true, IsSupported, _startedUtcMs, _untilUtcMs, Math.Max(0, rem), tot,
                _blockedSwitches, _blockedCloses, _blockTaskbar, _lockedWindows.ToList());
        }
    }

    public IReadOnlyList<WindowInfo> ListOpenWindows()
    {
        if (TestListWindows is { } hook) return hook();
#if WINDOWS
        return EnumDesktopWindows();
#else
        return [];
#endif
    }

    public ActionResult Start(int minutes, string? hwndsCsv, bool? blockTaskbar = null)
    {
        if (!IsSupported)
            return new(false, "Force focus mode is supported on Windows.", Snapshot());

        if (!_cfg.Get().Widgets(enabledPagesOnly: true).Any(w => w.Type == "focus-lock"))
            return new(false, "Add a Focus lock widget to an enabled page first.", Snapshot());

        var clampedMin = Math.Clamp(minutes, 1, MaxMinutes);
        var open = ListOpenWindows();

        List<WindowInfo> selected;
        if (!string.IsNullOrWhiteSpace(hwndsCsv))
        {
            var wanted = hwndsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
            selected = open.Where(w => wanted.Contains(w.Hwnd)).ToList();
        }
        else
        {
            // Default: lock all currently visible (non-minimized) desktop windows (e.g. Brave + VS Code side by side).
            selected = open.Where(w => !w.Minimized).ToList();
            if (selected.Count == 0) selected = open.Take(4).ToList();
        }

        if (selected.Count == 0)
            return new(false, "No open windows found to lock.", Snapshot());

        var parsedHwnds = new HashSet<long>();
        foreach (var w in selected)
            if (long.TryParse(w.Hwnd, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) && h != 0)
                parsedHwnds.Add(h);

        if (parsedHwnds.Count == 0)
            return new(false, "No valid windows selected.", Snapshot());

        var now = ClockUtcMs();
        var until = now + clampedMin * 60_000L;
        var fg = GetForegroundHwndSafe();
        var initialFocus = parsedHwnds.Contains(fg) ? fg : parsedHwnds.First();

        lock (_gate)
        {
            _active = true;
            _startedUtcMs = now;
            _untilUtcMs = until;
            _blockTaskbar = blockTaskbar ?? true;
            _lockedWindows = selected;
            _allowedHwnds = parsedHwnds;
            _lastAllowedHwnd = initialFocus;
            _blockedSwitches = 0;
            _blockedCloses = 0;
        }

        _log.LogInformation("Force focus mode started for {Minutes}m locking {Count} window(s): {Apps}",
            clampedMin, selected.Count, string.Join(", ", selected.Select(w => w.App).Distinct()));

        StartEnforcement(parsedHwnds.ToList());
        return new(true, null, Snapshot());
    }

    public FocusSnapshot Stop(string reason = "turned off")
    {
        bool wasActive;
        lock (_gate)
        {
            wasActive = _active;
            _active = false;
            _startedUtcMs = 0;
            _untilUtcMs = 0;
            _lockedWindows = [];
            _allowedHwnds = [];
            _lastAllowedHwnd = 0;
            _blockedSwitches = 0;
            _blockedCloses = 0;
        }

        if (wasActive)
        {
            StopEnforcement();
            _log.LogInformation("Force focus mode ended ({Reason})", reason);
        }
        return Snapshot();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (IsActive)
                {
                    EnforceTick();
                    await Task.Delay(150, ct);
                }
                else
                {
                    bool expired;
                    lock (_gate) expired = _active && _untilUtcMs <= ClockUtcMs();
                    if (expired) Stop("timer expired");
                    await Task.Delay(500, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Stop("agent stopping");
        }
    }

    /// <summary>Single foreground-enforcement tick (internal so unit tests can drive it deterministically).</summary>
    internal void EnforceTick()
    {
        HashSet<long> allowed;
        long lastAllowed;
        long until;
        lock (_gate)
        {
            if (!_active) return;
            until = _untilUtcMs;
            allowed = new HashSet<long>(_allowedHwnds);
            lastAllowed = _lastAllowedHwnd;
        }

        if (ClockUtcMs() >= until)
        {
            Stop("timer expired");
            return;
        }

        // Remove handles of windows that no longer exist; if none remain, exit focus mode cleanly.
        var alive = allowed.Where(IsWindowAliveSafe).ToList();
        if (alive.Count == 0)
        {
            Stop("locked windows closed");
            return;
        }
        if (alive.Count != allowed.Count)
        {
            lock (_gate)
            {
                _allowedHwnds = alive.ToHashSet();
                _lockedWindows = _lockedWindows.Where(w =>
                    long.TryParse(w.Hwnd, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) && _allowedHwnds.Contains(h)).ToList();
                if (!_allowedHwnds.Contains(_lastAllowedHwnd))
                    _lastAllowedHwnd = alive[0];
                lastAllowed = _lastAllowedHwnd;
            }
            allowed = alive.ToHashSet();
        }

        var fg = GetForegroundHwndSafe();
        if (fg == 0) return;

        if (allowed.Contains(fg))
        {
            lock (_gate) _lastAllowedHwnd = fg;
            return;
        }

        // Allow transient owned dialogs/popups belonging to a locked window (e.g. Save dialog, browser menu).
        if (IsOwnedByAllowed(fg, allowed)) return;

        // Unauthorized window took focus -> push it away and snap back to the last allowed window!
        lock (_gate) _blockedSwitches++;
        if (!IsShellWindowSafe(fg))
            MinimizeWindowSafe(fg);

        var target = allowed.Contains(lastAllowed) ? lastAllowed : alive[0];
        BringToFrontSafe(target);
    }

    /// <summary>Evaluates whether a click at (x, y) lies inside a window's top-right close (X) button zone.</summary>
    internal static bool IsPointInCloseButton(int x, int y, int left, int top, int right, int bottom, double dpiScale = 1.0)
    {
        if (right <= left || bottom <= top) return false;
        var closeWidth = (int)Math.Round(54.0 * dpiScale);
        var closeHeight = (int)Math.Round(42.0 * dpiScale);
        return x >= right - closeWidth && x <= right && y >= top && y <= top + closeHeight;
    }

    private long GetForegroundHwndSafe()
    {
        if (TestGetForegroundHwnd is { } hook) return hook();
#if WINDOWS
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return 0;
        var root = GetAncestor(fg, GA_ROOT);
        return (root != IntPtr.Zero ? root : fg).ToInt64();
#else
        return 0;
#endif
    }

    private bool IsWindowAliveSafe(long hwnd)
    {
        if (TestIsWindow is { } hook) return hook(hwnd);
#if WINDOWS
        return hwnd != 0 && IsWindow((nint)hwnd);
#else
        return true;
#endif
    }

    private bool IsOwnedByAllowed(long hwnd, HashSet<long> allowed)
    {
#if WINDOWS
        if (TestGetForegroundHwnd is not null) return false;
        var h = (nint)hwnd;
        var owner = GetWindow(h, GW_OWNER);
        while (owner != IntPtr.Zero)
        {
            var rootOwner = GetAncestor(owner, GA_ROOT);
            var check = (rootOwner != IntPtr.Zero ? rootOwner : owner).ToInt64();
            if (allowed.Contains(check)) return true;
            owner = GetWindow(owner, GW_OWNER);
        }
        return false;
#else
        return false;
#endif
    }

    private bool IsShellWindowSafe(long hwnd)
    {
#if WINDOWS
        if (TestGetForegroundHwnd is not null) return false;
        var cls = GetWindowClassName((nint)hwnd);
        return cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "NotifyIconOverflowWindow";
#else
        return false;
#endif
    }

    private void MinimizeWindowSafe(long hwnd)
    {
        if (TestMinimizeWindow is { } hook) { hook(hwnd); return; }
#if WINDOWS
        if (hwnd != 0) ShowWindowAsync((nint)hwnd, SW_MINIMIZE);
#endif
    }

    private void BringToFrontSafe(long hwnd)
    {
        if (TestBringToFront is { } hook) { hook(hwnd); return; }
#if WINDOWS
        if (hwnd == 0) return;
        var h = (nint)hwnd;
        if (IsIconic(h)) ShowWindowAsync(h, SW_RESTORE);
        try { if (KeySender.NudgeInput()) AllowSetForegroundWindow(-1); } catch { }
        SetForegroundWindow(h);
#endif
    }

    private void StartEnforcement(IReadOnlyList<long> hwnds)
    {
        if (TestHooksStarted is { } hook) { hook(hwnds); return; }
#if WINDOWS
        DisableCloseButtons(hwnds);
        StartHookThread();
#endif
    }

    private void StopEnforcement()
    {
        if (TestHooksStopped is { } hook) { hook(); return; }
#if WINDOWS
        StopHookThread();
        RestoreCloseButtons();
#endif
    }

    public override void Dispose()
    {
        Stop("disposed");
        base.Dispose();
    }

#if WINDOWS
    private void DisableCloseButtons(IReadOnlyList<long> hwnds)
    {
        lock (_gate)
        {
            foreach (var raw in hwnds)
            {
                var h = (nint)raw;
                if (!IsWindow(h)) continue;
                var menu = GetSystemMenu(h, false);
                if (menu != IntPtr.Zero)
                {
                    EnableMenuItem(menu, SC_CLOSE, MF_BYCOMMAND | MF_GRAYED | MF_DISABLED);
                    _disabledCloseHwnds.Add(h);
                }
            }
        }
    }

    private void RestoreCloseButtons()
    {
        List<nint> list;
        lock (_gate)
        {
            list = _disabledCloseHwnds.ToList();
            _disabledCloseHwnds.Clear();
        }
        foreach (var h in list)
        {
            try
            {
                if (!IsWindow(h)) continue;
                var menu = GetSystemMenu(h, false);
                if (menu != IntPtr.Zero)
                    EnableMenuItem(menu, SC_CLOSE, MF_BYCOMMAND | MF_ENABLED);
            }
            catch { }
        }
    }

    private void StartHookThread()
    {
        StopHookThread();
        _stopHooks = false;
        _hookThread = new Thread(RunHookLoop)
        {
            IsBackground = true,
            Name = "focus-lock-hooks",
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
    }

    private void StopHookThread()
    {
        _stopHooks = true;
        var tid = _hookThreadId;
        if (tid != 0) PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _hookThread = null;
        _hookThreadId = 0;
    }

    private void RunHookLoop()
    {
        _hookThreadId = GetCurrentThreadId();
        IntPtr kbHook = IntPtr.Zero;
        IntPtr mouseHook = IntPtr.Zero;
        LowLevelHookProc kbProc = KeyboardHookCallback;
        LowLevelHookProc mouseProc = MouseHookCallback;

        try
        {
            var mod = GetModuleHandle(null);
            kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, kbProc, mod, 0);
            mouseHook = SetWindowsHookEx(WH_MOUSE_LL, mouseProc, mod, 0);

            while (!_stopHooks && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Focus lock hook loop error");
        }
        finally
        {
            if (kbHook != IntPtr.Zero) UnhookWindowsHookEx(kbHook);
            if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
            GC.KeepAlive(kbProc);
            GC.KeepAlive(mouseProc);
            _hookThreadId = 0;
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && IsActive)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = (System.Windows.Forms.Keys)info.vkCode;
            var altDown = (info.flags & 0x20) != 0; // LLKHF_ALTDOWN
            var ctrlDown = (GetAsyncKeyState((int)System.Windows.Forms.Keys.ControlKey) & 0x8000) != 0;
            var shiftDown = (GetAsyncKeyState((int)System.Windows.Forms.Keys.ShiftKey) & 0x8000) != 0;

            // Block Alt+F4 (close window) and Ctrl+Shift+W (close browser/VS Code window) and Alt+Space (window system menu)
            if ((altDown && vk is System.Windows.Forms.Keys.F4 or System.Windows.Forms.Keys.Space)
                || (ctrlDown && shiftDown && vk == System.Windows.Forms.Keys.W))
            {
                if ((int)wParam is WM_KEYDOWN or WM_SYSKEYDOWN)
                    lock (_gate) _blockedCloses++;
                return (IntPtr)1;
            }

            // Block window-switching shortcuts: Win keys, Alt+Tab, Alt+Esc, Ctrl+Esc
            if (vk is System.Windows.Forms.Keys.LWin or System.Windows.Forms.Keys.RWin
                || (altDown && vk is System.Windows.Forms.Keys.Tab or System.Windows.Forms.Keys.Escape)
                || (ctrlDown && vk == System.Windows.Forms.Keys.Escape))
            {
                if ((int)wParam is WM_KEYDOWN or WM_SYSKEYDOWN)
                    lock (_gate) _blockedSwitches++;
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && IsActive)
        {
            var msg = (int)wParam;
            if (msg is WM_LBUTTONDOWN or WM_LBUTTONUP or WM_RBUTTONDOWN or WM_RBUTTONUP or WM_MBUTTONDOWN or WM_MBUTTONUP)
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                var pt = info.pt;

                if (msg == WM_LBUTTONUP && _swallowingCloseClick)
                {
                    _swallowingCloseClick = false;
                    return (IntPtr)1;
                }

                var under = WindowFromPoint(pt);
                var root = under != IntPtr.Zero ? GetAncestor(under, GA_ROOT) : IntPtr.Zero;
                var target = root != IntPtr.Zero ? root : under;

                if (target != IntPtr.Zero)
                {
                    // Optionally block taskbar clicks (prevents switching apps or right-click -> Close window)
                    bool blockBar;
                    HashSet<long> allowed;
                    lock (_gate)
                    {
                        blockBar = _blockTaskbar;
                        allowed = new HashSet<long>(_allowedHwnds);
                    }

                    if (blockBar && IsShellWindowSafe(target.ToInt64()))
                    {
                        if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN)
                            lock (_gate) _blockedSwitches++;
                        return (IntPtr)1;
                    }

                    // Block clicks on the top-right close (X) button of any locked window (including Brave / VS Code custom titlebars!)
                    if (allowed.Contains(target.ToInt64()) && msg is WM_LBUTTONDOWN or WM_LBUTTONUP)
                    {
                        if (IsCursorOnCloseButton(target, pt))
                        {
                            if (msg == WM_LBUTTONDOWN)
                            {
                                _swallowingCloseClick = true;
                                lock (_gate) _blockedCloses++;
                            }
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool IsCursorOnCloseButton(nint hwnd, POINT pt)
    {
        // 1. Check standard Win32 non-client hit test first (fast timeout so we never stall the hook)
        var lParam = (nint)((pt.y << 16) | (pt.x & 0xFFFF));
        if (SendMessageTimeout(hwnd, WM_NCHITTEST, IntPtr.Zero, lParam, SMTO_ABORTIFHUNG, 30, out var hit) != IntPtr.Zero
            && hit.ToInt64() == HTCLOSE)
        {
            return true;
        }

        // 2. Check top-right caption X button zone using exact visible DWM frame bounds (handles Brave / Chrome / VS Code!)
        if (!TryGetVisibleRect(hwnd, out var rect)) return false;
        double dpiScale = 1.0;
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            if (dpi >= 72) dpiScale = dpi / 96.0;
        }
        catch { }

        return IsPointInCloseButton(pt.x, pt.y, rect.Left, rect.Top, rect.Right, rect.Bottom, dpiScale);
    }

    private static bool TryGetVisibleRect(nint hwnd, out RECT rect)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0
            && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return true;
        }
        return GetWindowRect(hwnd, out rect);
    }

    private static List<WindowInfo> EnumDesktopWindows()
    {
        var result = new List<WindowInfo>();
        var ownPid = Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
            var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

            // Skip DWM-cloaked UWP/system background windows
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var cls = GetWindowClassName(hwnd);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow")
                return true;

            var len = GetWindowTextLength(hwnd);
            if (len <= 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (title.Length == 0) return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == ownPid) return true;

            var app = "";
            try { using var p = Process.GetProcessById((int)pid); app = p.ProcessName; } catch { }
            if (string.IsNullOrWhiteSpace(app)) app = title;

            result.Add(new WindowInfo(hwnd.ToInt64().ToString(CultureInfo.InvariantCulture), title, app, IsIconic(hwnd)));
            return true;
        }, IntPtr.Zero);

        // Visible (non-minimized) windows first, then minimized ones.
        return result.OrderBy(w => w.Minimized).ToList();
    }

    private static string GetWindowClassName(nint hwnd)
    {
        var sb = new StringBuilder(128);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_QUIT = 0x0012;
    private const int HTCLOSE = 20;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SC_CLOSE = 0xF060;
    private const uint MF_BYCOMMAND = 0x0000;
    private const uint MF_ENABLED = 0x0000;
    private const uint MF_GRAYED = 0x0001;
    private const uint MF_DISABLED = 0x0002;
    private const uint GA_ROOT = 2;
    private const uint GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint uCmd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int nIndex);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern nint GetSystemMenu(nint hwnd, bool bRevert);
    [DllImport("user32.dll")] private static extern bool EnableMenuItem(nint hMenu, uint uIDEnableItem, uint uEnable);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(nint hwnd, uint msg, IntPtr wParam, nint lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
#endif
}
