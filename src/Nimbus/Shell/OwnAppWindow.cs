using System.Windows;
using System.Windows.Interop;
using Nimbus.Core;

namespace Nimbus.Shell;

/// <summary>
/// Makes one of Nimbus's own ordinary windows (Settings, About This PC, Activity Monitor) count as an app. Without this the window
/// is not in the Dock, Alt+Tab or Mission Control, and with the Windows taskbar hidden there is nothing to bring it back with once
/// another app is in front of it: it looks as if it disappeared.
/// Stage Manager only takes windows that can be minimized (a window that cannot is taken for a dialog), so these get a minimize
/// box too; they still cannot be resized.
/// </summary>
internal static class OwnAppWindow
{
    public static void Track(Window window, string name)
    {
        window.ResizeMode = ResizeMode.CanMinimize;
        IntPtr registered = IntPtr.Zero;
        string exe = Environment.ProcessPath;
        void Register()
        {
            registered = new WindowInteropHelper(window).Handle;
            WindowTracker.Instance.RegisterOwnWindow(registered, exe, name);
        }
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Register();
        else window.SourceInitialized += (_, _) => Register();
        window.Activated += (_, _) => WindowTracker.Instance.NotifyOwnActivated(new WindowInteropHelper(window).Handle);
        // The first Activated comes before the window has registered itself: say it again once it is drawn.
        window.ContentRendered += (_, _) => { if (window.IsActive) WindowTracker.Instance.NotifyOwnActivated(registered); };
        window.Closed += (_, _) => WindowTracker.Instance.UnregisterOwnWindow(registered);
    }
}
