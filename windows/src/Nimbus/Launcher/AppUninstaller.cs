using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Nimbus.Core;

namespace Nimbus.Launcher;

/// <summary>
/// Starts an app's own uninstaller, the one Windows lists in Settings → Apps → Installed apps (read from the registry's
/// Uninstall keys). Store apps, and apps whose uninstaller cannot be found, open that Settings page instead.
/// </summary>
public static class AppUninstaller
{
    private sealed record Entry(string Name, string Command, string Location, string Icon);

    public static void Uninstall(AppEntry app)
    {
        try
        {
            bool packaged = app.Aumid != null && app.Aumid.Contains('!') && !app.Aumid.Contains('\\');
            if (!packaged)
            {
                string exe = Launch.AdminExe(app.ExePath, app.Aumid);
                var entry = Find(app.Name, exe);
                if (entry != null && Run(entry.Command)) return;
            }
        }
        catch { }
        Launch.Settings("appsfeatures");
    }

    private static Entry Find(string name, string exe)
    {
        var entries = ReadAll();
        string exeDir = exe != null ? Path.GetDirectoryName(exe) : null;

        // Best: the uninstaller's entry points at this program (its icon) or at the folder it is in.
        if (exe != null)
        {
            var byIcon = entries.FirstOrDefault(e => e.Icon != null && string.Equals(e.Icon, exe, StringComparison.OrdinalIgnoreCase));
            if (byIcon != null) return byIcon;
            var byFolder = entries
                .Where(e => e.Location != null && e.Location.Length > 3
                            && (exeDir + "\\").StartsWith(e.Location.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Location.Length)
                .FirstOrDefault();
            if (byFolder != null) return byFolder;
        }

        // Then by name: the same name, or one that starts with it ("ZapFast" → "ZapFast 1.2.3").
        string n = Normalize(name);
        if (n.Length == 0) return null;
        return entries.FirstOrDefault(e => Normalize(e.Name) == n)
            ?? entries.Where(e => Normalize(e.Name).StartsWith(n, StringComparison.Ordinal)).OrderBy(e => e.Name.Length).FirstOrDefault();
    }

    private static string Normalize(string s) =>
        new string((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static List<Entry> ReadAll()
    {
        var list = new List<Entry>();
        void Read(RegistryKey root, RegistryView view)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(root == Registry.CurrentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (key == null) return;
                foreach (string sub in key.GetSubKeyNames())
                {
                    try
                    {
                        using var k = key.OpenSubKey(sub);
                        string display = k?.GetValue("DisplayName") as string;
                        string command = k?.GetValue("UninstallString") as string;
                        if (string.IsNullOrWhiteSpace(display) || string.IsNullOrWhiteSpace(command)) continue;
                        if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                        string location = (k.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                        string icon = (k.GetValue("DisplayIcon") as string)?.Trim();
                        if (icon != null)
                        {
                            int comma = icon.LastIndexOf(',');
                            if (comma > 2 && !icon[(comma + 1)..].Contains('\\')) icon = icon[..comma];
                            icon = icon.Trim().Trim('"');
                        }
                        list.Add(new Entry(display, command.Trim(), string.IsNullOrEmpty(location) ? null : location, icon));
                    }
                    catch { }
                }
            }
            catch { }
        }
        Read(Registry.CurrentUser, RegistryView.Registry64);
        Read(Registry.LocalMachine, RegistryView.Registry64);
        Read(Registry.LocalMachine, RegistryView.Registry32);
        return list;
    }

    /// <summary>Runs an UninstallString ("C:\…\unins000.exe" /x, MsiExec.exe /X{…}, …). Windows asks for permission when it needs it.</summary>
    private static bool Run(string command)
    {
        string file, args;
        string c = command.Trim();
        if (c.StartsWith('"'))
        {
            int end = c.IndexOf('"', 1);
            if (end < 0) return false;
            file = c[1..end];
            args = c[(end + 1)..].Trim();
        }
        else
        {
            int exe = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe > 0) { file = c[..(exe + 4)]; args = c[(exe + 4)..].Trim(); }
            else
            {
                int space = c.IndexOf(' ');
                file = space > 0 ? c[..space] : c;
                args = space > 0 ? c[(space + 1)..] : "";
            }
        }
        try
        {
            Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true });
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return true; }   // permission prompt cancelled
        catch (Exception ex)
        {
            MessageBox.Show(Loc.F("Couldn't start the uninstaller.\n\n{0}", ex.Message), "Nimbus", MessageBoxButton.OK, MessageBoxImage.Warning);
            return true;
        }
    }
}
