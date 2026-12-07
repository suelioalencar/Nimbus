using System.Collections.Generic;
using System.Runtime.InteropServices;
using PearUI.Native;

namespace PearUI.Core;

/// <summary>
/// "Is a full-screen app in front?": games, F11 browsers, full-screen video, presentations.
/// PearUI's Windows-key handling and Hot Corners stay quiet while this is true, so they never
/// pop up on top of a game or a movie.
/// </summary>
public static class FullScreenGuard
{
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    // QUERY_USER_NOTIFICATION_STATE
    private const int QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4;

    private static readonly HashSet<string> CaptureTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "snowair-lite", "snowair", "ScreenClippingHost", "SnippingTool", "ShareX", "Greenshot", "Lightshot", "Flameshot", "PowerToys.MeasureToolUI", "PowerToys.ColorPickerUI",
    };
    private static readonly Dictionary<uint, bool> _captureByPid = new();

    /// <summary>
    /// A screenshot tool's selection overlay covers the whole screen but is not a full-screen app: treating it as one hid the bar and
    /// the Dock while you picked a region, which looked like PearUI closing and starting again.
    /// </summary>
    public static bool IsCaptureOverlay(IntPtr hwnd)
    {
        // Task View / Win+Tab, Alt+Tab and the Start/search flyouts cover the screen too, but they are the shell's own overlays:
        // hiding the bar and the Dock under them only makes the screen jump when they close.
        if (Win32.GetClass(hwnd) is "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "ForegroundStaging"
            or "TaskSwitcherWnd" or "Windows.UI.Core.CoreWindow" or "Shell_InputSwitchTopLevelWindow")
            return true;
        try
        {
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return false;
            lock (_captureByPid)
            {
                if (_captureByPid.TryGetValue(pid, out bool known)) return known;
                bool isTool;
                try { isTool = CaptureTools.Contains(System.Diagnostics.Process.GetProcessById((int)pid).ProcessName); }
                catch { isTool = false; }
                if (_captureByPid.Count > 512) _captureByPid.Clear();
                _captureByPid[pid] = isTool;
                return isTool;
            }
        }
        catch { return false; }
    }

    /// <summary>Does this particular window cover its whole display without a title bar (F11 browser, game, video)?</summary>
    public static bool IsFullScreenWindow(IntPtr hwnd)
    {
        try
        {
            if (IsCaptureOverlay(hwnd)) return false;
            // The desktop and the taskbar cover the whole display without a title bar too, but they are not a full-screen app. Counting the
            // desktop as one hid the Stage Manager strip, banners and other surfaces whenever it was the window in front (after Win+D).
            if (hwnd == Win32.GetShellWindow()) return false;
            string cls = Win32.GetClass(hwnd);
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
            long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
            // A title bar means an ordinary window, unless it belongs to a game: many run full screen with one.
            if ((style & 0x00C00000L) == 0x00C00000L && !GameDetector.IsGameProcess(hwnd)) return false;
            if (!Win32.GetWindowRect(hwnd, out var r)) return false;
            var mon = Win32.GetMonitorInfoFor(hwnd).rcMonitor;
            if (r.Left <= mon.Left && r.Top <= mon.Top && r.Right >= mon.Right && r.Bottom >= mon.Bottom) return true;
            // Exclusive full-screen games report themselves to the shell.
            return hwnd == Win32.GetForegroundWindow() && SHQueryUserNotificationState(out int s) == 0 &&
                   s is QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;
        }
        catch { return false; }
    }

    public static bool IsFullScreenAppActive()
    {
        try
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Win32.GetShellWindow()) return false;
            if (IsCaptureOverlay(fg)) return false;

            // PearUI's own screens (All Apps, the welcome tour…) are not "full-screen apps".
            Win32.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;

            string cls = Win32.GetClass(fg);
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false; // the desktop

            // A borderless window that covers the whole display.
            if (WindowTracker.Instance.IsFullScreenOn(Win32.GetMonitorInfoFor(fg).rcMonitor)) return true;

            // Exclusive full-screen games, presentations, and anything else Windows itself treats as full screen
            // (the same signal it uses to hold back notifications).
            if (SHQueryUserNotificationState(out int state) == 0 &&
                state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE) return true;
        }
        catch { }
        return false;
    }
}
