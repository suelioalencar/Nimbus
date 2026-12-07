using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Nimbus.Native;

namespace Nimbus.Core;

/// <summary>
/// Brings back an app that has "closed to the tray". With the Windows taskbar hidden its tray icon cannot be clicked, and the app's only
/// window is parked off-screen, so the Dock and the Background apps list would start the program a second time (which can show a
/// login screen, "already logged in", instead of the app). A click on the tray icon is what the user would have done: this sends it.
///
/// Only Electron apps (QQ, Discord, Slack, VS Code, WhatsApp…) are handled: each has a small hidden window of class
/// "Electron_NotifyIconHostWindow" that receives its tray icon's mouse messages. Other programs are not touched, so they still start as before.
/// </summary>
public static class TrayActivator
{
    private const string HostClass = "Electron_NotifyIconHostWindow";
    private const uint WM_APP = 0x8000, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONDBLCLK = 0x0203;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>True when the running program owns an Electron tray icon host window.</summary>
    public static bool HasTrayHost(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        try
        {
            foreach (var host in FindHosts())
            {
                Win32.GetWindowThreadProcessId(host, out uint pid);
                string path = Win32.GetProcessPath(pid);
                if (path != null && SameProgram(path, exePath)) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Shows and brings forward the program's existing main window, hidden ones included. Chat programs keep their main
    /// window hidden while they run in the tray, and starting the exe again would open a second instance (a login screen
    /// that says "already logged in"). True when a window was found and shown.
    ///
    /// Electron apps that own a tray host suspend Chromium rendering on BrowserWindow.hide(): forcing their hidden HWND
    /// visible with raw ShowWindow(SW_SHOW) leaves the UI frozen, so hidden/off-screen windows are skipped for them and
    /// left to <see cref="RestoreOrFallback"/>.
    /// </summary>
    public static bool TryWakeMainWindow(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        try
        {
            bool skipHidden = HasTrayHost(exePath);
            IntPtr best = IntPtr.Zero;
            long bestScore = 0;
            Win32.EnumWindows((h, _) =>
            {
                Win32.GetWindowThreadProcessId(h, out uint pid);
                if (pid == 0) return true;
                string path = Win32.GetProcessPath(pid);
                if (path == null || !SameProgram(path, exePath)) return true;
                bool visible = Win32.IsWindowVisible(h);
                if (skipHidden && !visible) return true;
                if (Win32.GetTitle(h).Length == 0) return true;
                long style = Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE).ToInt64();
                if ((style & Win32.WS_EX_TOOLWINDOW) != 0) return true;
                if (!Win32.GetWindowRect(h, out var r)) return true;
                long w = r.Right - r.Left, ht = r.Bottom - r.Top;
                if (w < 200 || ht < 150) return true;                 // a status sliver, not a window
                if (skipHidden && !Win32.IsIconic(h))
                {
                    var rect = new System.Drawing.Rectangle(r.Left, r.Top, (int)w, (int)ht);
                    if (!System.Windows.Forms.Screen.FromRectangle(rect).Bounds.IntersectsWith(rect)) return true;
                }
                long score = w * ht * (visible ? 4 : 1);              // a visible window beats a hidden one
                if (score > bestScore) { bestScore = score; best = h; }
                return true;
            }, IntPtr.Zero);

            if (best == IntPtr.Zero) return false;
            Win32.ShowWindow(best, Win32.IsIconic(best) ? Win32.SW_RESTORE : Win32.SW_SHOW);
            Win32.ActivateWindow(best);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// True when the program at <paramref name="exePath"/> has a tray icon host and a click was sent to it: the caller must not start the
    /// program again. False when there is nothing to click (not running, not an Electron app), so the caller opens the program as usual.
    /// </summary>
    public static bool TryRestore(string exePath) => PostTrayClick(exePath, WM_LBUTTONDOWN);

    private static bool PostTrayClick(string exePath, uint mouseMessage)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        try
        {
            bool sent = false;
            foreach (var host in FindHosts())
            {
                Win32.GetWindowThreadProcessId(host, out uint pid);
                string path = Win32.GetProcessPath(pid);
                if (path == null || !SameProgram(path, exePath)) continue;
                // Electron's NotifyIconHost::WndProc handles (WM_APP + 1, wParam = icon_id, lParam = WM_LBUTTONDOWN / WM_LBUTTONDBLCLK);
                // WM_LBUTTONUP is ignored by Electron. Icon IDs start at kBaseIconId = 2 and increment on recreation (QQ uses 3+);
                // unknown IDs are ignored immediately.
                for (int id = 1; id <= 8; id++)
                    sent |= PostMessage(host, WM_APP + 1, new IntPtr(id), new IntPtr(mouseMessage));
            }
            return sent;
        }
        catch { return false; }
    }

    /// <summary>The program files of every running app that has a tray icon host window (Electron apps).</summary>
    public static HashSet<string> HostPrograms()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var host in FindHosts())
            {
                Win32.GetWindowThreadProcessId(host, out uint pid);
                string path = Win32.GetProcessPath(pid);
                if (path != null) set.Add(path);
            }
        }
        catch { }
        return set;
    }

    /// <summary>Does the program have a window on the screen that you could see (not parked off-screen, not a tiny helper)?</summary>
    public static bool HasVisibleWindow(string exePath)
    {
        bool found = false;
        try
        {
            Win32.EnumWindows((hwnd, _) =>
            {
                if (!Win32.IsWindowVisible(hwnd) || Win32.IsIconic(hwnd)) return true;
                if (!Win32.GetWindowRect(hwnd, out var r) || r.Right - r.Left < 200 || r.Bottom - r.Top < 120) return true;
                var screen = System.Windows.Forms.Screen.FromRectangle(new System.Drawing.Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                if (!screen.Bounds.IntersectsWith(new System.Drawing.Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top))) return true;
                Win32.GetWindowThreadProcessId(hwnd, out uint pid);
                string path = Win32.GetProcessPath(pid);
                if (path != null && SameProgram(path, exePath)) { found = true; return false; }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return found;
    }

    /// <summary>
    /// Sends the tray click (see <see cref="TryRestore"/>) and, when no window of the program shows up within three seconds, runs
    /// <paramref name="fallback"/> (starting the program, as before). Returns false, with nothing sent, when the program has no tray host:
    /// the caller then starts it itself.
    /// </summary>
    public static bool RestoreOrFallback(string exePath, Action fallback)
    {
        if (!TryRestore(exePath)) return false;
        var ui = System.Windows.Application.Current?.Dispatcher;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 12; i++)   // look every quarter of a second
            {
                await Task.Delay(250);
                if (HasVisibleWindow(exePath)) return;
                // Some Electron apps only listen to 'double-click' rather than 'click'.
                if (i == 2) PostTrayClick(exePath, WM_LBUTTONDBLCLK);
            }
            if (ui != null && fallback != null) ui.BeginInvoke(fallback);
        });
        return true;
    }

    internal static bool SameProgram(string running, string wanted)
    {
        if (running.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
        // An app's Start menu entry often points at its updater or launcher (Update.exe, Discord.exe) while the program that runs is
        // in the same folder tree: accept the same folder.
        try
        {
            string a = Path.GetDirectoryName(running), b = Path.GetDirectoryName(wanted);
            return a != null && b != null && (a.Equals(b, StringComparison.OrdinalIgnoreCase)
                || a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>The tray host windows of every running Electron app: some are ordinary hidden windows, some are message-only.</summary>
    private static List<IntPtr> FindHosts()
    {
        var hosts = new List<IntPtr>();
        Win32.EnumWindows((hwnd, _) => { if (Win32.GetClass(hwnd) == HostClass) hosts.Add(hwnd); return true; }, IntPtr.Zero);
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(HWND_MESSAGE, h, HostClass, null)) != IntPtr.Zero)
            if (!hosts.Contains(h)) hosts.Add(h);
        return hosts;
    }
}
