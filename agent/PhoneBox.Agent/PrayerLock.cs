using System.Runtime.InteropServices;
using System.Text.Json;
#if WINDOWS
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;
#endif

namespace PhoneBox.Agent;

/// <summary>
/// Enforces a timed, non-dismissable PC lock after the prayer sound completes.
/// Persists the lock deadline to disk so restarting the agent does not bypass an active lock.
/// On Windows, combines OS session locking (LockWorkStation + re-lock on unlock) with a
/// multi-monitor topmost full-screen countdown overlay and keyboard shortcut suppression.
/// </summary>
public sealed class PrayerLock : IDisposable
{
    public const int DefaultLockMinutes = 10;
    private const long MaxPersistedLockMs = 2 * 60 * 60 * 1000L; // 2 hours sanity cap

    private readonly string _statePath;
    private readonly ILogger? _log;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private long _untilUtcMs;
    private long _startedUtcMs;
    private string? _prayerName;
    private bool _disposed;

#if WINDOWS
    private Thread? _overlayThread;
    private volatile bool _overlayStop;
    private Action? _overlayClose;
    private SessionSwitchEventHandler? _sessionSwitchHandler;
    private long _lastOsLockMs;
#endif

    internal Func<long> ClockUtcMs { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal Action? TestLockOs { get; set; }
    internal Action<string, long>? TestOverlayStart { get; set; }
    internal Action? TestOverlayStop { get; set; }

    public sealed record LockSnapshot(bool Active, string? Prayer, long? StartedUtcMs, long? UntilUtcMs, int RemainingSec, int TotalSec);
    private sealed record PersistedLock(string Prayer, long StartedUtcMs, long UntilUtcMs);

    public PrayerLock(string dataDir, ILogger? log = null)
    {
        _statePath = Path.Combine(dataDir, "prayer-lock.json");
        _log = log;
    }

    public bool IsLocked
    {
        get
        {
            lock (_gate)
            {
                return _untilUtcMs > ClockUtcMs();
            }
        }
    }

    public LockSnapshot Snapshot()
    {
        lock (_gate)
        {
            var now = ClockUtcMs();
            if (_untilUtcMs <= now) return new(false, null, null, null, 0, 0);
            var remSec = (int)Math.Ceiling((_untilUtcMs - now) / 1000.0);
            var totSec = Math.Max(1, (int)Math.Round((_untilUtcMs - _startedUtcMs) / 1000.0));
            return new(true, _prayerName, _startedUtcMs, _untilUtcMs, Math.Max(0, remSec), totSec);
        }
    }

    /// <summary>Restores an active prayer lock from disk if the agent restarted mid-lock.</summary>
    public void ResumeIfActive()
    {
        PersistedLock? saved = null;
        try
        {
            if (File.Exists(_statePath))
                saved = JsonSerializer.Deserialize<PersistedLock>(File.ReadAllText(_statePath));
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not read prayer lock state");
        }

        if (saved is null) return;
        var now = ClockUtcMs();
        var remaining = saved.UntilUtcMs - now;
        if (remaining <= 0 || remaining > MaxPersistedLockMs)
        {
            ClearPersistedState();
            return;
        }

        _log?.LogInformation("Resuming active prayer lock for {Prayer} ({Sec}s remaining)", saved.Prayer, (int)(remaining / 1000));
        ActivateCore(saved.Prayer, saved.StartedUtcMs, saved.UntilUtcMs, persist: false);
    }

    /// <summary>Activates a non-dismissable PC lock for the given duration.</summary>
    public void Activate(string prayerName, TimeSpan duration)
    {
        var clamped = TimeSpan.FromSeconds(Math.Clamp(duration.TotalSeconds, 5, MaxPersistedLockMs / 1000.0));
        var now = ClockUtcMs();
        var until = now + (long)clamped.TotalMilliseconds;
        ActivateCore(string.IsNullOrWhiteSpace(prayerName) ? "Prayer" : prayerName.Trim(), now, until, persist: true);
    }

    private void ActivateCore(string prayerName, long startedUtcMs, long untilUtcMs, bool persist)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return;
            _prayerName = prayerName;
            _startedUtcMs = startedUtcMs;
            _untilUtcMs = untilUtcMs;
            if (persist) SavePersistedState(new PersistedLock(prayerName, startedUtcMs, untilUtcMs));

            // Stop any prior watchdog loop before starting the updated deadline loop.
            try { _loopCts?.Cancel(); } catch { }
            _loopCts?.Dispose();
            cts = _loopCts = new CancellationTokenSource();
        }

        _log?.LogInformation("Prayer lock activated for {Prayer} until {Until:u}", prayerName, DateTimeOffset.FromUnixTimeMilliseconds(untilUtcMs));
        StartEnforcement(prayerName, untilUtcMs);
        lock (_gate)
        {
            _loopTask = Task.Run(() => WatchdogLoopAsync(cts.Token));
        }
    }

    /// <summary>Called when the OS reports the user unlocked the workstation while the prayer lock is still active.</summary>
    internal void HandleSessionUnlocked()
    {
        if (!IsLocked) return;
        _log?.LogInformation("Workstation unlocked during active prayer lock — re-locking");
#if WINDOWS
        EnsureOverlayRunning();
#endif
        LockOs();
    }

    private void StartEnforcement(string prayerName, long untilUtcMs)
    {
        if (TestOverlayStart is { } testOverlay)
        {
            testOverlay(prayerName, untilUtcMs);
        }
#if WINDOWS
        else
        {
            AttachSessionSwitchWatcher();
            EnsureOverlayRunning();
        }
#endif
        LockOs();
    }

    private void StopEnforcement()
    {
        lock (_gate)
        {
            _untilUtcMs = 0;
            _startedUtcMs = 0;
            _prayerName = null;
        }
        ClearPersistedState();

        if (TestOverlayStop is { } testStop)
        {
            testStop();
        }
#if WINDOWS
        else
        {
            DetachSessionSwitchWatcher();
            StopOverlay();
        }
#endif
        _log?.LogInformation("Prayer lock timer finished — computer unlocked");
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var snap = Snapshot();
                if (!snap.Active)
                {
                    StopEnforcement();
                    return;
                }

                // On Unix (where there is no Windows SessionSwitch event), periodically re-lock while active.
                // On Windows, SessionSwitch handles unlocks immediately and the full-screen overlay blocks input,
                // plus we also re-lock if the desktop has been unlocked for more than 2 seconds.
                if (TestLockOs is not null)
                {
                    // Tests drive HandleSessionUnlocked() explicitly rather than fighting a timer.
                }
                else
                {
#if WINDOWS
                    if (IsDesktopUnlocked() && ClockUtcMs() - _lastOsLockMs >= 2500)
                    {
                        EnsureOverlayRunning();
                        LockOs();
                    }
#else
                    LockOs();
#endif
                }

                var waitMs = Math.Min(1000, Math.Max(100, (int)Math.Min(int.MaxValue, (snap.UntilUtcMs ?? 0) - ClockUtcMs())));
                await Task.Delay(waitMs, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void LockOs()
    {
        if (TestLockOs is { } hook)
        {
            hook();
            return;
        }
#if WINDOWS
        _lastOsLockMs = ClockUtcMs();
#endif
        try
        {
            Shortcuts.LockComputer();
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not lock workstation");
        }
    }

    private void SavePersistedState(PersistedLock state)
    {
        try
        {
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            AppPaths.WriteAllTextPrivate(_statePath, JsonSerializer.Serialize(state));
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not persist prayer lock state");
        }
    }

    private void ClearPersistedState()
    {
        try
        {
            if (File.Exists(_statePath)) File.Delete(_statePath);
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _loopCts?.Cancel(); } catch { }
            _loopCts?.Dispose();
            _loopCts = null;
        }
#if WINDOWS
        DetachSessionSwitchWatcher();
        StopOverlay();
#endif
    }

#if WINDOWS
    private void AttachSessionSwitchWatcher()
    {
        lock (_gate)
        {
            if (_sessionSwitchHandler is not null) return;
            _sessionSwitchHandler = (_, e) =>
            {
                if (e.Reason == SessionSwitchReason.SessionUnlock && IsLocked)
                {
                    // Brief moment so the user sees the countdown overlay, then immediately lock Windows again.
                    _ = Task.Run(async () =>
                    {
                        EnsureOverlayRunning();
                        await Task.Delay(1200);
                        if (IsLocked) LockOs();
                    });
                }
            };
            try { SystemEvents.SessionSwitch += _sessionSwitchHandler; } catch { }
        }
    }

    private void DetachSessionSwitchWatcher()
    {
        SessionSwitchEventHandler? h;
        lock (_gate)
        {
            h = _sessionSwitchHandler;
            _sessionSwitchHandler = null;
        }
        if (h is not null)
        {
            try { SystemEvents.SessionSwitch -= h; } catch { }
        }
    }

    /// <summary>Checks whether the user's interactive desktop is currently unlocked (no Winlogon secure desktop).</summary>
    private static bool IsDesktopUnlocked()
    {
        var desk = OpenInputDesktop(0, false, 0x0001 /* DESKTOP_READOBJECTS */);
        if (desk == IntPtr.Zero) return false; // locked / UAC / Winlogon desktop
        CloseDesktop(desk);
        return true;
    }

    private void EnsureOverlayRunning()
    {
        lock (_gate)
        {
            if (_disposed || _overlayThread is { IsAlive: true }) return;
            _overlayStop = false;
            _overlayThread = new Thread(RunOverlayThread)
            {
                IsBackground = true,
                Name = "prayer-lock-overlay",
            };
            _overlayThread.SetApartmentState(ApartmentState.STA);
            _overlayThread.Start();
        }
    }

    private void StopOverlay()
    {
        _overlayStop = true;
        Action? close;
        lock (_gate)
        {
            close = _overlayClose;
            _overlayClose = null;
        }
        try { close?.Invoke(); } catch { }
    }

    private void RunOverlayThread()
    {
        IntPtr hook = IntPtr.Zero;
        LowLevelKeyboardProc? proc = null;
        var forms = new List<PrayerLockForm>();
        var ctx = new ApplicationContext();

        try
        {
            Application.EnableVisualStyles();
            proc = KeyboardHookCallback;
            hook = InstallKeyboardHook(proc);

            var screens = Screen.AllScreens;
            var primary = Screen.PrimaryScreen ?? screens.FirstOrDefault();
            foreach (var screen in screens)
            {
                var isPrimary = primary is not null && screen.DeviceName == primary.DeviceName;
                var form = new PrayerLockForm(screen, isPrimary, Snapshot);
                forms.Add(form);
                form.Show();
            }

            var uiTimer = new System.Windows.Forms.Timer { Interval = 250 };
            void ShutdownForms()
            {
                uiTimer.Stop();
                uiTimer.Dispose();
                foreach (var f in forms)
                {
                    try { f.ForceClose(); f.Dispose(); } catch { }
                }
                forms.Clear();
                ctx.ExitThread();
            }

            if (forms.Count > 0)
            {
                var invoker = forms[0];
                lock (_gate)
                {
                    _overlayClose = () =>
                    {
                        try
                        {
                            if (!invoker.IsDisposed && invoker.IsHandleCreated)
                                invoker.BeginInvoke(ShutdownForms);
                        }
                        catch { }
                    };
                }
            }

            uiTimer.Tick += (_, _) =>
            {
                var snap = Snapshot();
                if (_overlayStop || !snap.Active)
                {
                    ShutdownForms();
                    return;
                }
                foreach (var f in forms) f.RefreshCountdown(snap);
            };
            uiTimer.Start();

            if (!_overlayStop && IsLocked)
                Application.Run(ctx);
            else
                ShutdownForms();
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Prayer lock overlay error");
        }
        finally
        {
            lock (_gate) { _overlayClose = null; }
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            GC.KeepAlive(proc);
            ctx.Dispose();
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && IsLocked)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = (System.Windows.Forms.Keys)info.vkCode;
            var altDown = (info.flags & 0x20) != 0; // LLKHF_ALTDOWN
            var ctrlDown = (GetAsyncKeyState((int)System.Windows.Forms.Keys.ControlKey) & 0x8000) != 0;

            // Block Start/Win keys, Alt+Tab, Alt+F4, Alt+Esc, Ctrl+Esc while prayer lock is active.
            if (vk is System.Windows.Forms.Keys.LWin or System.Windows.Forms.Keys.RWin
                || (altDown && vk is System.Windows.Forms.Keys.Tab or System.Windows.Forms.Keys.F4 or System.Windows.Forms.Keys.Escape or System.Windows.Forms.Keys.Space)
                || (ctrlDown && vk == System.Windows.Forms.Keys.Escape))
            {
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static IntPtr InstallKeyboardHook(LowLevelKeyboardProc proc)
    {
        var mod = GetModuleHandle(null);
        return SetWindowsHookEx(WH_KEYBOARD_LL, proc, mod, 0);
    }

    private sealed class PrayerLockForm : Form
    {
        private readonly Label _titleLabel;
        private readonly Label _timerLabel;
        private readonly Label _subLabel;
        private readonly Panel _barBg;
        private readonly Panel _barFg;
        private bool _allowClose;

        public void ForceClose()
        {
            _allowClose = true;
            Close();
        }

        public PrayerLockForm(Screen screen, bool isPrimary, Func<LockSnapshot> getSnap)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = screen.Bounds;
            BackColor = Color.FromArgb(10, 14, 22);
            ForeColor = Color.FromArgb(241, 245, 249);
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                BackColor = Color.Transparent,
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 28));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 32));

            _titleLabel = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Font = new Font("Segoe UI", isPrimary ? 26f : 18f, FontStyle.Bold),
                ForeColor = Color.FromArgb(45, 212, 191),
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(0, 0, 0, 12),
            };

            _timerLabel = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Font = new Font("Consolas", isPrimary ? 76f : 48f, FontStyle.Bold),
                ForeColor = Color.White,
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(0, 8, 0, 16),
            };

            _barBg = new Panel
            {
                Width = isPrimary ? 460 : 300,
                Height = 10,
                Anchor = AnchorStyles.None,
                BackColor = Color.FromArgb(30, 41, 59),
            };
            _barFg = new Panel
            {
                Width = 0,
                Height = 10,
                Left = 0,
                Top = 0,
                BackColor = Color.FromArgb(45, 212, 191),
            };
            _barBg.Controls.Add(_barFg);

            _subLabel = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Font = new Font("Segoe UI", isPrimary ? 15f : 12f, FontStyle.Regular),
                ForeColor = Color.FromArgb(148, 163, 184),
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(24, 24, 24, 0),
                Text = "Time to pray. Your computer will unlock automatically when the timer ends.",
            };

            layout.Controls.Add(new Panel { BackColor = Color.Transparent }, 0, 0);
            layout.Controls.Add(_titleLabel, 0, 1);
            layout.Controls.Add(_timerLabel, 0, 2);
            layout.Controls.Add(_barBg, 0, 3);
            layout.Controls.Add(_subLabel, 0, 4);
            Controls.Add(layout);

            RefreshCountdown(getSnap());
        }

        public void RefreshCountdown(LockSnapshot snap)
        {
            var mm = snap.RemainingSec / 60;
            var ss = snap.RemainingSec % 60;
            _titleLabel.Text = $"Prayer Time — {snap.Prayer ?? "Prayer"}";
            _timerLabel.Text = $"{mm:00}:{ss:00}";
            var frac = snap.TotalSec > 0 ? Math.Clamp(1.0 - (double)snap.RemainingSec / snap.TotalSec, 0.0, 1.0) : 1.0;
            _barFg.Width = (int)Math.Round(_barBg.Width * frac);
            if (!TopMost) TopMost = true;
            BringToFront();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose) e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00000008 /* WS_EX_TOPMOST */ | 0x00000080 /* WS_EX_TOOLWINDOW */;
                return cp;
            }
        }
    }

    private const int WH_KEYBOARD_LL = 13;
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
#endif
}
