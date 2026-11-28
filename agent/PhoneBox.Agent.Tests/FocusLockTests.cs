using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public class FocusLockTests
{
    private static (ConfigStore Store, string Dir) MakeConfig(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"phonebox-focus-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, json);
        return (new ConfigStore(path), dir);
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void LocksVisibleWindowsBlocksUnauthorizedSwitchAndEndsOnStopOrExpiry()
    {
        var (cfg, dir) = MakeConfig("""
        {
          "pages": [{
            "id": "work",
            "title": "Work",
            "enabled": true,
            "widgets": [{ "id": "fl-1", "type": "focus-lock", "options": { "defaultMinutes": 25 } }]
          }]
        }
        """);

        try
        {
            long now = 1_700_000_000_000L;
            long foreground = 101;
            var brought = new List<long>();
            var minimized = new List<long>();
            var hooksOn = 0;
            var hooksOff = 0;

            using var focus = new FocusLock(cfg, NullLogger<FocusLock>.Instance)
            {
                ClockUtcMs = () => now,
                TestListWindows = () =>
                [
                    new("101", "Brave Browser", "brave", false),
                    new("102", "Visual Studio Code", "Code", false),
                    new("103", "Discord", "Discord", true),
                ],
                TestGetForegroundHwnd = () => foreground,
                TestBringToFront = h => { brought.Add(h); foreground = h; },
                TestMinimizeWindow = h => minimized.Add(h),
                TestIsWindow = _ => true,
                TestHooksStarted = _ => hooksOn++,
                TestHooksStopped = () => hooksOff++,
            };

            // Starting without explicit hwnds automatically locks all visible side-by-side windows (Brave + VS Code)
            var started = focus.Start(30, null, blockTaskbar: true);
            Assert.True(started.Ok);
            Assert.True(started.State.Active);
            Assert.Equal(2, started.State.Windows.Count);
            Assert.Equal(1800, started.State.TotalSec);
            Assert.Equal(1, hooksOn);

            // Switching between Brave (101) and VS Code (102) is allowed
            foreground = 102;
            focus.EnforceTick();
            Assert.Empty(minimized);
            Assert.Empty(brought);

            // Switching to Discord (103) is blocked -> Discord minimized, focus snapped back to VS Code (102)
            foreground = 103;
            focus.EnforceTick();
            Assert.Equal([103L], minimized);
            Assert.Equal([102L], brought);
            Assert.Equal(1, focus.Snapshot().BlockedSwitches);

            // Turning off focus mode releases hooks cleanly
            var stopped = focus.Stop("turned off");
            Assert.False(stopped.Active);
            Assert.Equal(1, hooksOff);

            // Restart and verify timer expiry auto-unlocks
            Assert.True(focus.Start(10, "101,102").Ok);
            now += 10 * 60_000L + 1000L;
            focus.EnforceTick();
            Assert.False(focus.IsActive);
            Assert.Equal(2, hooksOff);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void CloseButtonHitTestCoversTopRightXAcrossDpiScales()
    {
        // Window rect [0, 0, 1000, 800] at 100% DPI -> X button is near x=975, y=16
        Assert.True(FocusLock.IsPointInCloseButton(975, 16, 0, 0, 1000, 800, 1.0));
        // Minimize/maximize buttons to the left of X are not treated as X
        Assert.False(FocusLock.IsPointInCloseButton(900, 16, 0, 0, 1000, 800, 1.0));
        // Body of window is not X
        Assert.False(FocusLock.IsPointInCloseButton(975, 200, 0, 0, 1000, 800, 1.0));
        // Scaled 150% DPI window (close button ~81px wide x 63px tall)
        Assert.True(FocusLock.IsPointInCloseButton(930, 50, 0, 0, 1000, 800, 1.5));
    }

    [Fact]
    public void MinimizeButtonHitTestBlocksMinimizeAndLeavesMaximizeWorking()
    {
        // Window rect [0, 0, 1000, 800] at 100% DPI:
        // Close X: [946..1000], Maximize: [904..946], Minimize -: [852..904]
        Assert.True(FocusLock.IsPointInMinimizeButton(880, 16, 0, 0, 1000, 800, 1.0));
        // Maximize button in the middle must stay clickable
        Assert.False(FocusLock.IsPointInMinimizeButton(925, 16, 0, 0, 1000, 800, 1.0));
        Assert.False(FocusLock.IsPointInCloseButton(925, 16, 0, 0, 1000, 800, 1.0));
        // Scaled 150% DPI window -> Minimize zone is ~[778..856], y <= 63
        Assert.True(FocusLock.IsPointInMinimizeButton(810, 40, 0, 0, 1000, 800, 1.5));
    }

    [Fact]
    public void AutoRestoresMinimizedAllowedWindowsAllowsSameAppWindowsAndCyclesBetweenAllowed()
    {
        var (cfg, dir) = MakeConfig("""
        {
          "pages": [{
            "id": "work",
            "title": "Work",
            "enabled": true,
            "widgets": [{ "id": "fl-1", "type": "focus-lock", "options": { "defaultMinutes": 25 } }]
          }]
        }
        """);

        try
        {
            long foreground = 101;
            var minimizedSet = new HashSet<long>();
            var restored = new List<long>();
            var brought = new List<long>();
            var forcedMin = new List<long>();
            var processByHwnd = new Dictionary<long, string>
            {
                [101] = "brave",
                [102] = "Code",
                [104] = "brave",   // second window of an already-allowed program!
                [105] = "Discord", // disallowed program
            };

            using var focus = new FocusLock(cfg, NullLogger<FocusLock>.Instance)
            {
                TestListWindows = () =>
                [
                    new("101", "Brave — Docs", "brave", false),
                    new("102", "VS Code", "Code", false),
                ],
                TestGetForegroundHwnd = () => foreground,
                TestBringToFront = h => { brought.Add(h); foreground = h; },
                TestMinimizeWindow = h => forcedMin.Add(h),
                TestIsMinimized = h => minimizedSet.Contains(h),
                TestRestoreWindow = h => { restored.Add(h); minimizedSet.Remove(h); },
                TestGetWindowProcessName = h => processByHwnd.TryGetValue(h, out var name) ? name : null,
                TestGetWindowTitle = h => h == 104 ? "Brave — Second Window" : null,
                TestIsWindow = _ => true,
                TestHooksStarted = _ => { },
                TestHooksStopped = () => { },
            };

            Assert.True(focus.Start(25, "101,102").Ok);

            // 1. Minimize loophole: if an allowed window gets minimized, EnforceTick immediately restores it!
            minimizedSet.Add(101);
            focus.EnforceTick();
            Assert.Contains(101L, restored);
            Assert.DoesNotContain(101L, minimizedSet);

            // 2. Switching between allowed windows via CycleAllowedWindow (Alt+Tab) and SwitchTo works smoothly
            Assert.True(focus.CycleAllowedWindow(reverse: false));
            Assert.Equal(102L, foreground);
            Assert.True(focus.SwitchTo("101").Ok);
            Assert.Equal(101L, foreground);
            Assert.False(focus.SwitchTo("105").Ok);

            // 3. Opening a second window of an allowed app (Brave #104) is automatically admitted, not blocked
            foreground = 104;
            focus.EnforceTick();
            Assert.Empty(forcedMin);
            Assert.Contains(focus.Snapshot().Windows, w => w.Hwnd == "104");

            // 4. Opening a disallowed app (Discord #105) is still blocked & minimized
            foreground = 105;
            focus.EnforceTick();
            Assert.Equal([105L], forcedMin);
            Assert.Equal(104L, foreground);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void LanAllowsFocusEndpointsAndRequiresWidgetToStart()
    {
        Assert.True(Lan.AllowedOverLan(new PathString("/api/focus")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/focus/windows")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/focus/start")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/focus/stop")));

        var (cfg, dir) = MakeConfig("""{"pages":[{"id":"home","title":"Home","enabled":true,"widgets":[{"id":"c","type":"clock"}]}]}""");
        try
        {
            using var focus = new FocusLock(cfg, NullLogger<FocusLock>.Instance)
            {
                TestListWindows = () => [new("101", "Brave", "brave", false)],
            };
            var res = focus.Start(15, null);
            Assert.False(res.Ok);
        }
        finally { Cleanup(dir); }
    }
}
