using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Nimbus.Core;

/// <summary>
/// Turns the camera or the microphone off (or back on) for every app. Windows only honours this when it is changed through its own Settings page
/// (writing the setting straight into the registry does not reach apps that are already running), so the Settings page is opened out of sight
/// for a second or two, its two switches are flipped, and the page is closed again. Only a brief blink of it may show.
/// </summary>
internal static class DeviceAccess
{
    private static int _busy;

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    private const uint NoSize = 0x1, NoZOrder = 0x4, NoActivate = 0x10;

    /// <summary>Moves the Settings window far off screen, so only a blink of it is ever seen (its switches still work from there).</summary>
    private static void HideAway(AutomationElement win)
    {
        try { SetWindowPos(new IntPtr(win.Current.NativeWindowHandle), IntPtr.Zero, -32000, -32000, 0, 0, NoSize | NoZOrder | NoActivate); }
        catch { }
    }

    /// <summary>"webcam" or "microphone" (the names Windows uses for its privacy settings).</summary>
    public static bool IsOff(string kind) => PrivacyUsage.AccessOff(kind);

    /// <summary>Applies the change; true when Windows' own Settings page did it.</summary>
    public static Task<bool> SetOffAsync(string kind, bool off, IntPtr returnTo = default) => Task.Run(() => Apply(kind, off, returnTo));

    private static AutomationElement SettingsWindow() =>
        AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
            new PropertyCondition(AutomationElement.ClassNameProperty, "ApplicationFrameWindow"),
            new PropertyCondition(AutomationElement.NameProperty, "Settings")));

    /// <summary>Gives the focus back to the window you were in (opening Settings takes it away).</summary>
    private static void GiveFocusBack(IntPtr window)
    {
        try { if (window != IntPtr.Zero && Nimbus.Native.Win32.IsWindow(window)) Nimbus.Native.Win32.ActivateWindow(window); }
        catch { }
    }

    private static bool Apply(string kind, bool off, IntPtr returnTo)
    {
        string name = kind == "webcam" ? "Camera" : "Microphone";
        string page = kind == "webcam" ? "ms-settings:privacy-webcam" : "ms-settings:privacy-microphone";
        string userSwitch = $"SystemSettings_CapabilityAccess_{name}_UserGlobal_ToggleSwitch";       // Let apps access your ...
        string desktopSwitch = $"SystemSettings_CapabilityAccess_{name}_ClassicGlobal_ToggleSwitch";  // Let desktop apps access your ...
        if (Interlocked.Exchange(ref _busy, 1) == 1) return false;
        bool openedByUs = false;
        try
        {
            openedByUs = SettingsWindow() == null;
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
            if (openedByUs)
            {
                // Hide the page the moment it exists. (A Settings window you already had open is left alone.)
                for (int i = 0; i < 80; i++)
                {
                    Thread.Sleep(50);
                    var win = SettingsWindow();
                    if (win != null) { HideAway(win); GiveFocusBack(returnTo); break; }
                }
            }

            AutomationElement user = null;
            for (int i = 0; i < 40 && user == null; i++)
            {
                Thread.Sleep(250);
                user = Find(userSwitch);
            }
            if (user == null) { PrivacyUsage.SetAccess(kind, !off); return false; }   // another language or a different Settings page: at least write the setting

            bool allowed = !off;
            Set(user, allowed);
            Set(Find(desktopSwitch), allowed);
            Thread.Sleep(900);

            if (openedByUs)
            {
                try { (SettingsWindow()?.GetCurrentPattern(WindowPattern.Pattern) as WindowPattern)?.Close(); } catch { }
            }
            return true;
        }
        catch { return false; }
        finally { GiveFocusBack(returnTo); Interlocked.Exchange(ref _busy, 0); }
    }

    private static AutomationElement Find(string automationId)
    {
        try
        {
            var win = SettingsWindow();
            return win?.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        }
        catch { return null; }
    }

    private static void Set(AutomationElement el, bool on)
    {
        if (el == null) return;
        try
        {
            if (el.GetCurrentPattern(TogglePattern.Pattern) is TogglePattern t && (t.Current.ToggleState == ToggleState.On) != on) t.Toggle();
        }
        catch { }
    }
}
