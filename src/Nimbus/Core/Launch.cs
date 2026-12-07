using System.Diagnostics;
using System.IO;
using System.Windows;
using Nimbus.Native;

namespace Nimbus.Core;

/// <summary>Helpers to start apps, open URIs and perform power actions.</summary>
public static class Launch
{
    public static void Open(string target, string args = null)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + target + "\"") { UseShellExecute = true });
                return;
            }
            var psi = new ProcessStartInfo(target) { UseShellExecute = true };
            if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
            if (File.Exists(target)) psi.WorkingDirectory = Path.GetDirectoryName(target);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Loc.F("Couldn't open \"{0}\".\n\n{1}", target, ex.Message), "Nimbus", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>The program file an app is started from (null for Store apps, which have none Windows can elevate).</summary>
    public static string AdminExe(string exePath, string aumid = null)
    {
        string exe = exePath ?? (aumid != null ? AppCatalog.ResolveAppsFolderPath(aumid) : null);
        return !string.IsNullOrEmpty(exe) && File.Exists(exe) ? exe : null;
    }

    /// <summary>Starts a program with administrator rights (Windows asks for permission). Cancelling that is not an error.</summary>
    public static void RunAsAdmin(string exe)
    {
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(exe) ?? "" });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }   // the permission prompt was cancelled
        catch (Exception ex)
        {
            MessageBox.Show(Loc.F("Couldn't start \"{0}\" as administrator.\n\n{1}", exe, ex.Message), "Nimbus", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Opens Nimbus Terminal (in <paramref name="directory"/> when given, as a new tab if it is already open); if it can't start, falls back to Command Prompt.</summary>
    public static void Terminal(bool newTab = false, string directory = null)
    {
        try { global::Nimbus.Terminal.TerminalWindow.ShowOrActivate(newTab, directory); }
        catch { try { Process.Start(new ProcessStartInfo("cmd.exe") { UseShellExecute = true }); } catch { } }
    }

    public static void RevealInExplorer(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch { }
    }

    public static void Settings(string page = "") => Open("ms-settings:" + page);

    [System.Runtime.InteropServices.DllImport("powrprof.dll")] private static extern uint GetPwrCapabilities(IntPtr caps);

    /// <summary>Whether this PC has a classic sleep state (S1 to S3) or hibernation. Many laptops only have Modern Standby, which the classic call cannot enter.</summary>
    private static bool HasClassicSleep()
    {
        IntPtr caps = System.Runtime.InteropServices.Marshal.AllocHGlobal(128);
        try
        {
            for (int i = 0; i < 128; i++) System.Runtime.InteropServices.Marshal.WriteByte(caps, i, 0);
            if (GetPwrCapabilities(caps) != 0) return true;   // unknown: just try
            // SYSTEM_POWER_CAPABILITIES: PowerButton, SleepButton, Lid, then SystemS1, S2, S3, S4
            for (int i = 3; i <= 6; i++) if (System.Runtime.InteropServices.Marshal.ReadByte(caps, i) != 0) return true;
            return false;
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(caps); }
    }

    public static void Sleep()
    {
        if (HasClassicSleep()) { Win32.SetSuspendState(false, false, false); return; }
        // Modern Standby has no call that goes there directly: lock the PC (the screen stays on, showing the lock screen),
        // and Windows drops into its low-power state by itself after the idle time set in Windows.
        Lock();
    }

    public static void Lock() => Win32.LockWorkStation();

    /// <summary>Restart, shut down and log out open the full-screen power menu with a countdown (click again to go right away).</summary>
    public static void Restart() => Nimbus.App.Instance.ShowPowerMenu(Nimbus.Shell.PowerAction.Restart);
    public static void ShutDown() => Nimbus.App.Instance.ShowPowerMenu(Nimbus.Shell.PowerAction.ShutDown);
    public static void LogOut() => Nimbus.App.Instance.ShowPowerMenu(Nimbus.Shell.PowerAction.LogOut);

    public static void RestartNow() => Process.Start(new ProcessStartInfo("shutdown", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false });
    public static void ShutDownNow() => Process.Start(new ProcessStartInfo("shutdown", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
    public static void LogOutNow() => Process.Start(new ProcessStartInfo("shutdown", "/l") { CreateNoWindow = true, UseShellExecute = false });
}
