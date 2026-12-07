using System.Runtime.InteropServices;
using System.Windows.Threading;
using Nimbus.Native;
using Microsoft.Win32;

namespace Nimbus.Core;

/// <summary>
/// Hides the Windows taskbar while Nimbus runs and restores it on exit.
/// The taskbar is switched to auto-hide first so it stops reserving screen space.
/// </summary>
public static class TaskbarController
{
    private static bool _hidden;
    private static int _originalState = -1;
    private static DispatcherTimer _keeper;
    private static int _keepTicks;
    private static IntPtr _showHook;
    private static IntPtr _locHook;
    // Root the delegate in a static field so GC never collects it while the WinEvent hooks are installed.
    private static readonly Win32.WinEventDelegate WinEventProc = OnWinEvent;

    private static IEnumerable<IntPtr> TaskbarWindows()
    {
        var main = Win32.FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) yield return main;
        IntPtr after = IntPtr.Zero;
        while ((after = Win32.FindWindowEx(IntPtr.Zero, after, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            yield return after;
    }

    private static int GetState()
    {
        var abd = new Win32.APPBARDATA { cbSize = Marshal.SizeOf<Win32.APPBARDATA>(), hWnd = Win32.FindWindow("Shell_TrayWnd", null) };
        return (int)Win32.SHAppBarMessage(Win32.ABM_GETSTATE, ref abd).ToInt64();
    }

    private static void SetState(int state)
    {
        var abd = new Win32.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32.APPBARDATA>(),
            hWnd = Win32.FindWindow("Shell_TrayWnd", null),
            lParam = (IntPtr)state,
        };
        Win32.SHAppBarMessage(Win32.ABM_SETSTATE, ref abd);
    }

    private static void HideWindow(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        Win32.ShowWindowAsync(h, Win32.SW_HIDE);
        Win32.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0,
            Win32.SWP_HIDEWINDOW | Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    private static void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (!_hidden || hwnd == IntPtr.Zero || idObject != Win32.OBJID_WINDOW || idChild != 0) return;
        if (eventType == Win32.EVENT_OBJECT_LOCATIONCHANGE && !Win32.IsWindowVisible(hwnd)) return;

        string cls = Win32.GetClass(hwnd);
        if (string.Equals(cls, "Shell_TrayWnd", StringComparison.Ordinal) ||
            string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.Ordinal))
        {
            HideWindow(hwnd);
        }
    }

    private static void InstallHooks()
    {
        const uint flags = Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS;
        if (_showHook == IntPtr.Zero)
            _showHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_SHOW, Win32.EVENT_OBJECT_SHOW, IntPtr.Zero, WinEventProc, 0, 0, flags);
        if (_locHook == IntPtr.Zero)
            _locHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_LOCATIONCHANGE, Win32.EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, WinEventProc, 0, 0, flags);
    }

    private static void Unhook()
    {
        if (_showHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_showHook);
            _showHook = IntPtr.Zero;
        }
        if (_locHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_locHook);
            _locHook = IntPtr.Zero;
        }
    }

    public static void Hide()
    {
        if (_hidden) return;
        _originalState = GetState();
        SaveOriginalState(_originalState);
        SetState(_originalState | Win32.ABS_AUTOHIDE);
        _hidden = true;
        foreach (var h in TaskbarWindows()) HideWindow(h);
        InstallHooks();

        // Safety net for Explorer restarts / missed events + periodic ABS_AUTOHIDE check.
        _keepTicks = 0;
        _keeper ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _keeper.Tick -= Keep;
        _keeper.Tick += Keep;
        _keeper.Start();
    }

    private static void Keep(object s, EventArgs e)
    {
        if (!_hidden) return;
        foreach (var h in TaskbarWindows())
            if (Win32.IsWindowVisible(h)) HideWindow(h);

        if (++_keepTicks >= 20)
        {
            _keepTicks = 0;
            int state = GetState();
            if ((state & Win32.ABS_AUTOHIDE) == 0)
                SetState(state | Win32.ABS_AUTOHIDE);
        }
    }

    public static void Show()
    {
        _keeper?.Stop();
        Unhook();
        if (!_hidden)
        {
            // A previous session may have crashed with the taskbar hidden.
            RestoreIfCrashed();
            return;
        }
        foreach (var h in TaskbarWindows()) Win32.ShowWindow(h, Win32.SW_SHOW);
        if (_originalState >= 0) SetState(_originalState);
        ClearOriginalState();
        _hidden = false;
    }

    // Persist the original state so a crash never leaves the user without a taskbar.
    private const string Key = @"Software\Nimbus";

    private static void SaveOriginalState(int state)
    {
        try { using var k = Registry.CurrentUser.CreateSubKey(Key); k.SetValue("TaskbarOriginalState", state); } catch { }
    }

    private static void ClearOriginalState()
    {
        try { using var k = Registry.CurrentUser.CreateSubKey(Key); k.DeleteValue("TaskbarOriginalState", false); } catch { }
    }

    public static void RestoreIfCrashed()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            if (k?.GetValue("TaskbarOriginalState") is int state)
            {
                foreach (var h in TaskbarWindows()) Win32.ShowWindow(h, Win32.SW_SHOW);
                SetState(state);
                ClearOriginalState();
            }
        }
        catch { }
    }
}
