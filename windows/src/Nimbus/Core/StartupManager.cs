using System.IO;
using Microsoft.Win32;

namespace Nimbus.Core;

/// <summary>
/// "Start with Windows": a shortcut in the user's Startup folder. A shortcut (unlike a Run-key entry)
/// can start minimized.
///
/// The shortcut starts Nimbus.exe, so Task Manager → Startup apps shows "Nimbus" with its icon and publisher.
/// Only when Smart App Control is enforcing (it blocks unsigned programs) does it fall back to starting
/// Nimbus.dll through the signed .NET host, which Windows then lists as ".NET Host".
/// </summary>
public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Nimbus.lnk");

    /// <summary>True when Smart App Control would block an unsigned Nimbus.exe.</summary>
    public static bool SmartAppControlBlocksExe
    {
        get
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CI\Policy");
                return k?.GetValue("VerifiedAndReputablePolicyState") is int state && state != 0; // 1 = on, 2 = evaluating
            }
            catch { return false; }
        }
    }

    /// <summary>What a shortcut to this copy of Nimbus should run: (program, arguments).</summary>
    public static (string Target, string Arguments) LaunchTarget()
    {
        string apphost = Path.Combine(AppContext.BaseDirectory, "Nimbus.exe");
        if (File.Exists(apphost) && !SmartAppControlBlocksExe) return (apphost, "");

        string host = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(host) && Path.GetFileName(host).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return (host, $"\"{typeof(StartupManager).Assembly.Location}\"");
        return (host, "");
    }

    private const string TaskName = "Nimbus";

    // What the app was called before Nimbus: its sign-in entries are taken away so the two never start together.
    private const string LegacyName = "PearUI";

    private static void RemoveLegacyRunValue(RegistryKey runKey)
    {
        try
        {
            if (runKey.GetValue(LegacyName) is string v && v.Contains(LegacyName, StringComparison.OrdinalIgnoreCase))
                runKey.DeleteValue(LegacyName, false);
        }
        catch { }
    }

    /// <summary>
    /// Removes the start-up entries of the PearUI this app used to be: the Run-key value, the sign-in task and the Startup shortcut,
    /// each only when it points to PearUI. True when any was there, i.e. the user had PearUI start with Windows.
    /// </summary>
    public static bool RemoveLegacyPearUIEntries()
    {
        if (PackageIdentity.IsPackaged) return false;
        bool found = false;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k?.GetValue(LegacyName) is string v && v.Contains(LegacyName, StringComparison.OrdinalIgnoreCase))
            {
                k.DeleteValue(LegacyName, false);
                found = true;
            }
        }
        catch { }
        try
        {
            string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), LegacyName + ".lnk");
            if (File.Exists(lnk)) { File.Delete(lnk); found = true; }
        }
        catch { }
        try
        {
            // The task only counts when it starts PearUI (its XML names the program).
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", $"/Query /TN \"{LegacyName}\" /XML")
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            string xml = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            if (p.ExitCode == 0 && xml.Contains(LegacyName, StringComparison.OrdinalIgnoreCase))
            {
                RunSchtasks($"/Delete /TN \"{LegacyName}\" /F");
                found = true;
            }
        }
        catch { }
        return found;
    }
    private const string SerializeKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize";

    /// <summary>
    /// Starts Nimbus as early as possible at sign-in, with high priority. A sign-in task (Task Scheduler) runs
    /// immediately at logon, unlike Startup-folder items which Explorer delays by several seconds. If the task
    /// can't be created, the Startup-folder shortcut is used instead (and Explorer's delay is removed for it).
    /// </summary>
    public static void Apply(bool enabled)
    {
        if (PackageIdentity.IsPackaged) { ApplyPackaged(enabled); return; }
        // Clean up the Run-key entries used by earlier versions.
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            k.DeleteValue("MacUI", false);
            k.DeleteValue("Nimbus", false);
            RemoveLegacyRunValue(k);
        }
        catch { }

        if (!enabled)
        {
            DeleteLogonTask();
            try { if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath); } catch { }
            try { using var k = Registry.CurrentUser.OpenSubKey(SerializeKey, true); k?.DeleteValue("StartupDelayInMSec", false); } catch { }
            return;
        }

        // No Explorer start-up delay for this user's startup items.
        try { using var k = Registry.CurrentUser.CreateSubKey(SerializeKey); k.SetValue("StartupDelayInMSec", 0, RegistryValueKind.DWord); } catch { }

        if (CreateLogonTask())
        {
            try { if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath); } catch { } // never start twice
            return;
        }
        CreateStartupShortcut();
    }

    /// <summary>The start-up task declared in the package manifest (NimbusStartup). Packaged apps cannot create their own entries.</summary>
    private static void ApplyPackaged(bool enabled)
    {
        // The WinRT calls are asynchronous: run them off the UI thread and wait here.
        System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                var task = await Windows.ApplicationModel.StartupTask.GetAsync("NimbusStartup");
                if (enabled) await task.RequestEnableAsync();   // the user can still turn it off in Settings > Apps > Startup
                else task.Disable();
            }
            catch { }
        }).Wait(10000);
    }

    private static string XmlEscape(string s) => System.Security.SecurityElement.Escape(s);

    private static bool CreateLogonTask()
    {
        // Priority 2 (above normal) is the highest Windows lets a non-admin task have; 0-1 need administrator rights.
        foreach (int priority in new[] { 2, 4 })
            if (CreateLogonTask(priority)) return true;
        return false;
    }

    private static bool CreateLogonTask(int priority)
    {
        try
        {
            var (exe, args) = LaunchTarget();
            if (string.IsNullOrEmpty(exe)) return false;
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Author>Guru Swarupa</Author><Description>Starts Nimbus as soon as you sign in.</Description></RegistrationInfo>
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{XmlEscape(user)}</UserId></LogonTrigger></Triggers>
  <Principals><Principal id=""Author""><UserId>{XmlEscape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>{priority}</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{XmlEscape(exe)}</Command>
      <Arguments>{XmlEscape(args)}</Arguments>
      <WorkingDirectory>{XmlEscape(AppContext.BaseDirectory.TrimEnd('\\'))}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";
            string file = Path.Combine(Path.GetTempPath(), "nimbus-logon-task.xml");
            File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
            int code = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F");
            try { File.Delete(file); } catch { }
            return code == 0;
        }
        catch { return false; }
    }

    private static void DeleteLogonTask()
    {
        try { RunSchtasks($"/Delete /TN \"{TaskName}\" /F"); } catch { }
    }

    private static int RunSchtasks(string args)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        });
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit(15000);
        return p.ExitCode;
    }

    private static void CreateStartupShortcut()
    {
        try
        {
            var (exe, args) = LaunchTarget();
            if (string.IsNullOrEmpty(exe)) return;
            string workDir = AppContext.BaseDirectory;

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType);
            dynamic lnk = shell.CreateShortcut(ShortcutPath);
            lnk.TargetPath = exe;
            lnk.Arguments = args;
            lnk.WorkingDirectory = workDir;
            lnk.WindowStyle = 7; // minimized
            string ico = Path.Combine(workDir, "Nimbus.ico");
            if (File.Exists(ico)) lnk.IconLocation = ico;
            lnk.Description = "Nimbus";
            lnk.Save();
        }
        catch { }
    }
}
