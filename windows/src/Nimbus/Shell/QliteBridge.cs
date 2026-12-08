using System.Diagnostics;
using System.IO;

namespace Nimbus.Shell;

/// <summary>
/// File preview through qlite (a single-instance previewer with PDFium). Nimbus ships it in {app}\qlite; a copy in
/// %LOCALAPPDATA%\qlite is used when the bundled one is missing. When neither exists, callers fall back to Nimbus's own preview.
/// </summary>
public static class QliteBridge
{
    public static string ExecutablePath
    {
        get
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "qlite", "qlite.exe");
            if (File.Exists(bundled)) return bundled;
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var p in new[] { Path.Combine(appData, "Programs", "qlite", "qlite.exe"), Path.Combine(appData, "qlite", "qlite.exe") })
                if (File.Exists(p)) return p;
            return null;
        }
    }

    public static bool IsAvailable => ExecutablePath != null;

    /// <summary>A qlite preview window is on screen.</summary>
    public static bool IsOpen
    {
        get
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("qlite"))
                    using (p) if (p.MainWindowHandle != IntPtr.Zero) return true;
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// Opens (or, with <paramref name="toggle"/>, closes when the same file is already shown) the preview. An open qlite window
    /// switches to the new file itself (WM_COPYDATA). Returns false when qlite is not installed or could not start.
    /// </summary>
    public static bool Preview(string path, bool toggle = true)
    {
        string exe = ExecutablePath;
        if (exe == null || string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path))) return false;
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) };
            if (toggle) psi.ArgumentList.Add("--toggle");
            psi.ArgumentList.Add(path);
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch { return false; }
    }
}
