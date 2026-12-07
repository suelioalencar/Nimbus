using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Nimbus.Native;

namespace Nimbus.Core;

public sealed record SnowAirTool(
    string Id,
    string Name,
    string Description,
    string Glyph,
    string Category,
    string CliEnterArg,
    int HotkeyMsgId,
    string HotkeyConfigKey,
    string DefaultChord);

/// <summary>
/// Discovers, launches, downloads, and communicates with SnowAir (and SnowAir Lite).
/// </summary>
public static class SnowAirBridge
{
    private const uint WmApp = 0x8000;
    private const uint WmSnowAirSettings = WmApp + 11; // 0x800B
    private const uint WmSnowAirQuit = WmApp + 12;     // 0x800C

    private static readonly HttpClient Http = CreateHttpClient();

    public static event Action StateChanged;

    public static void NotifyChanged() => StateChanged?.Invoke();

    public static readonly IReadOnlyList<SnowAirTool> Tools = new SnowAirTool[]
    {
        new("capture", "Area Capture", "Select region to capture and annotate", "\uE7A8", "Capture & Record", "", 100, "capture", "F1"),
        new("record", "Screen Record", "Record screen to MP4 or GIF", "\uE714", "Capture & Record", "video", 104, "record", "F2"),
        new("ocr", "OCR Text", "Capture screen region and extract text", "\uE8C1", "Capture & Record", "ocr", 0, "", ""),
        new("long", "Scrolling Capture", "Stitch long scrolling screenshots", "\uE8B9", "Capture & Record", "long", 0, "", ""),
        new("pin", "Pin to Screen", "Capture region and float always on top", "\uE718", "Capture & Record", "pin", 0, "", ""),
        new("demo", "Demo Canvas", "Draw live annotations over the screen", "\uEE56", "Capture & Record", "demo", 103, "fullscreen_canvas", "F3"),
        new("capture_fullscreen", "Fullscreen Capture", "Capture entire screen silently", "\uE740", "Capture & Record", null, 101, "capture_fullscreen", ""),
        new("capture_focused_window", "Window Capture", "Capture the active window", "\uE737", "Capture & Record", null, 102, "capture_focused_window", ""),
        new("quick_pin", "Quick Pin", "Pin selected file, text or clipboard item", "\uE840", "Productivity", null, 110, "quick_pin", ""),
        new("quick_translate", "Quick Translate", "Floating translation panel", "\uE774", "Productivity", null, 116, "quick_translate", "Alt+C"),
        new("open_clipboard", "SnowAir Clipboard", "Open SnowAir floating clipboard & capture panel", "\uE77F", "Productivity", null, 115, "open_clipboard", "Alt+V"),
        new("make_collage", "Image Editor", "Collage, merge images and export PDF/PPTX", "\uEB9F", "Productivity", "edit", 113, "make_collage", ""),
        new("rack_toggle", "SnowAir Rack", "Toggle top-edge clothesline shelf", "\uE8F1", "Productivity", null, 112, "rack_toggle", ""),
        new("toggle_pins", "Toggle Pins", "Show or hide all pinned images", "\uE890", "Productivity", null, 105, "toggle_pins", ""),
        new("open_history", "Capture History", "Browse saved screenshots and recordings", "\uE81C", "Productivity", null, 108, "open_history", ""),
    };

    public static SnowAirTool FindTool(string id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : Tools.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    public static List<string> DefaultPinnedTools => new() { "capture", "record", "ocr" };

    public static string ManagedInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nimbus", "SnowAir");

    public static string ManagedExePath =>
        Path.Combine(ManagedInstallDir, "SnowAir-Lite.exe");

    /// <summary>
    /// Crisp 16x16 crystalline 6-pointed snowflake geometry suitable for top-bar Path Fill rendering.
    /// </summary>
    public static Geometry CreateLogoGeometry()
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };

        // Three crossed primary axes (0, 60, 120 deg) centered at (8, 8)
        for (int i = 0; i < 3; i++)
        {
            var bar = new RectangleGeometry(new Rect(7.35, 1.3, 1.3, 13.4), 0.65, 0.65)
            {
                Transform = new RotateTransform(i * 60.0, 8.0, 8.0)
            };
            group.Children.Add(bar);
        }

        // Six pairs of chevron branches along each arm
        for (int i = 0; i < 6; i++)
        {
            var armRotation = new RotateTransform(i * 60.0, 8.0, 8.0);

            var leftBranch = new TransformGroup();
            leftBranch.Children.Add(new RotateTransform(-45.0, 8.0, 4.4));
            leftBranch.Children.Add(armRotation);
            group.Children.Add(new RectangleGeometry(new Rect(7.45, 1.85, 1.1, 2.75), 0.55, 0.55)
            {
                Transform = leftBranch
            });

            var rightBranch = new TransformGroup();
            rightBranch.Children.Add(new RotateTransform(45.0, 8.0, 4.4));
            rightBranch.Children.Add(armRotation);
            group.Children.Add(new RectangleGeometry(new Rect(7.45, 1.85, 1.1, 2.75), 0.55, 0.55)
            {
                Transform = rightBranch
            });
        }

        // Crisp center crystal hexagon aligned with the six arms
        var center = new PathFigure { StartPoint = new Point(8.0, 5.9), IsClosed = true, IsFilled = true };
        for (int i = 1; i < 6; i++)
        {
            double rad = (i * 60.0 - 90.0) * Math.PI / 180.0;
            center.Segments.Add(new LineSegment(new Point(8.0 + 2.1 * Math.Cos(rad), 8.0 + 2.1 * Math.Sin(rad)), true));
        }
        group.Children.Add(new PathGeometry(new[] { center }));

        group.Freeze();
        return group;
    }

    /// <summary>The SnowAir Lite that the Nimbus installer puts next to the app. When it exists, Nimbus always uses it.</summary>
    public static string BundledExePath =>
        Path.Combine(AppContext.BaseDirectory, "SnowAir", "SnowAir-Lite.exe");

    public static bool HasBundled => File.Exists(BundledExePath);

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>The program a Run-key value starts (quoted or not), whether or not the file exists.</summary>
    private static string RunValueTarget(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s.Substring(1, end - 1) : null;
        }
        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exeIdx > 0 ? s.Substring(0, exeIdx + 4) : s;
    }

    /// <summary>
    /// Makes the bundled SnowAir the only one: a SnowAir running from somewhere else is asked to quit (and killed after two
    /// seconds), SnowAir's own start-up entry is removed when it points elsewhere (Nimbus starts it), and the bundled copy is started.
    /// Does nothing when this copy of Nimbus has no bundled SnowAir (a build from source).
    /// </summary>
    public static async Task UseBundledAsync(bool start)
    {
        if (!HasBundled) return;
        string bundled = BundledExePath;

        // SnowAir's own sign-in entry, when it starts a different copy than ours.
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (run != null)
            {
                foreach (string name in run.GetValueNames())
                {
                    if (run.GetValue(name) is not string val) continue;
                    string target = RunValueTarget(val);
                    if (target == null) continue;
                    string file = Path.GetFileName(target);
                    if (!file.StartsWith("snowair", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!SamePath(target, bundled)) run.DeleteValue(name, false);
                }
            }
        }
        catch { }

        // Another SnowAir running outside the app folder.
        try
        {
            var foreign = new List<Process>();
            foreach (var p in Process.GetProcesses())
            {
                bool keep = true;
                try
                {
                    if (p.ProcessName.StartsWith("snowair", StringComparison.OrdinalIgnoreCase))
                    {
                        string exe = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exe) && !SamePath(exe, bundled)) { foreign.Add(p); keep = false; }
                    }
                }
                catch { }
                if (keep) p.Dispose();
            }
            if (foreign.Count > 0)
            {
                QuitSnowAir();   // WM_APP+12 to the running instance
                for (int waited = 0; waited < 2000 && foreign.Any(p => { try { return !p.HasExited; } catch { return false; } }); waited += 100)
                    await Task.Delay(100);
                foreach (var p in foreign)
                {
                    try { if (!p.HasExited) p.Kill(); } catch { }
                    p.Dispose();
                }
                await Task.Delay(300);
            }
        }
        catch { }

        if (start) await EnsureRunningAsync(bundled);
    }

    public static string ResolveExecutablePath(string configuredPath = null)
    {
        if (HasBundled) return BundledExePath;

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string trimmed = configuredPath.Trim().Trim('"');
            if (File.Exists(trimmed)) return trimmed;
        }

        // Running SnowAir process
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (!p.ProcessName.StartsWith("snowair", StringComparison.OrdinalIgnoreCase)) continue;
                    string exe = p.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe)) return exe;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // Next to Nimbus executable
        string baseDir = AppContext.BaseDirectory;
        string[] baseCandidates =
        {
            Path.Combine(baseDir, "SnowAir", "SnowAir-Lite.exe"),
            Path.Combine(baseDir, "SnowAir", "SnowAir.exe"),
            Path.Combine(baseDir, "SnowAir-Lite.exe"),
            Path.Combine(baseDir, "SnowAir.exe"),
        };
        foreach (string c in baseCandidates)
            if (File.Exists(c)) return c;

        // Managed Nimbus install folder
        string[] managedCandidates =
        {
            Path.Combine(ManagedInstallDir, "SnowAir-Lite.exe"),
            Path.Combine(ManagedInstallDir, "SnowAir.exe"),
        };
        foreach (string c in managedCandidates)
            if (File.Exists(c)) return c;

        // Startup registry key
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (runKey?.GetValue("SnowAir") is string regVal)
            {
                string parsed = ExtractExePath(regVal);
                if (parsed != null) return parsed;
            }
        }
        catch { }

        // %APPDATA%\SnowAir\local.json -> state.autoStartExe
        try
        {
            string localJson = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SnowAir", "local.json");
            if (File.Exists(localJson))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(localJson));
                if (doc.RootElement.TryGetProperty("state", out var state)
                    && state.ValueKind == JsonValueKind.Object
                    && state.TryGetProperty("autoStartExe", out var autoExe)
                    && autoExe.ValueKind == JsonValueKind.String)
                {
                    string parsed = ExtractExePath(autoExe.GetString());
                    if (parsed != null) return parsed;
                }
            }
        }
        catch { }

        // Common install directories
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] commonDirs =
        {
            Path.Combine(localAppData, "SnowAir"),
            Path.Combine(localAppData, "Programs", "SnowAir"),
            Path.Combine(programFiles, "SnowAir"),
        };
        foreach (string dir in commonDirs)
        {
            string lite = Path.Combine(dir, "SnowAir-Lite.exe");
            if (File.Exists(lite)) return lite;
            string full = Path.Combine(dir, "SnowAir.exe");
            if (File.Exists(full)) return full;
        }

        return null;
    }

    public static IntPtr FindInstanceWindow() => Win32.FindWindow("SnowAirInstance", null);

    public static bool IsRunning()
    {
        if (FindInstanceWindow() != IntPtr.Zero) return true;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.StartsWith("snowair", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    public static string GetConfiguredShortcut(SnowAirTool tool)
    {
        if (tool == null) return "";
        if (!string.IsNullOrWhiteSpace(tool.HotkeyConfigKey))
        {
            try
            {
                string configPath = FindConfigJsonPath(SettingsStore.Current?.SnowAirExecutablePath);
                if (configPath != null && File.Exists(configPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
                    if (doc.RootElement.TryGetProperty("shortcutKey", out var shortcuts)
                        && shortcuts.ValueKind == JsonValueKind.Object
                        && shortcuts.TryGetProperty(tool.HotkeyConfigKey, out var val)
                        && val.ValueKind == JsonValueKind.String)
                    {
                        string configured = val.GetString();
                        if (!string.IsNullOrWhiteSpace(configured))
                            return configured;
                    }
                }
            }
            catch { }
        }
        return tool.DefaultChord ?? "";
    }

    public static async Task<bool> EnsureRunningAsync(string configuredPath = null, int timeoutMs = 3500)
    {
        if (FindInstanceWindow() != IntPtr.Zero) return true;

        string exe = ResolveExecutablePath(configuredPath);
        if (exe == null) return false;

        try
        {
            Process.Start(new ProcessStartInfo(exe, "--auto-start")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            });
        }
        catch
        {
            return false;
        }

        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            if (FindInstanceWindow() != IntPtr.Zero) return true;
            await Task.Delay(100);
            elapsed += 100;
        }

        return FindInstanceWindow() != IntPtr.Zero;
    }

    public static async Task EnsureRunningIfInstalledAsync(string configuredPath = null)
    {
        try
        {
            if (FindInstanceWindow() != IntPtr.Zero) return;
            if (ResolveExecutablePath(configuredPath) != null)
                await EnsureRunningAsync(configuredPath);
        }
        catch { }
    }

    public static async Task<bool> LaunchToolAsync(string toolId, string configuredPath = null, int preCaptureDelayMs = 80)
    {
        var tool = FindTool(toolId);
        if (tool == null) return false;

        string exe = ResolveExecutablePath(configuredPath);
        if (exe == null) return false;

        if (preCaptureDelayMs > 0 && IsScreenCaptureTool(tool.Id))
            await Task.Delay(preCaptureDelayMs);

        if (tool.CliEnterArg != null && tool.Id != "make_collage")
        {
            string args = tool.CliEnterArg.Length == 0
                ? "--auto-quit=true"
                : $"--auto-quit=true --enter={tool.CliEnterArg}";
            return StartSnowAir(exe, args);
        }

        if (tool.Id == "make_collage" && !IsRunning())
            return StartSnowAir(exe, "--enter=edit");

        if (tool.HotkeyMsgId > 0)
        {
            if (!await EnsureRunningAsync(configuredPath)) return false;

            // Current SnowAir ignores a posted WM_HOTKEY; pressing its own shortcut is what works. A tool SnowAir ships without a shortcut
            // gets one from Nimbus first (written to SnowAir's config, which it only reads on start).
            if (string.IsNullOrWhiteSpace(GetConfiguredShortcut(tool)) && AutoChords.ContainsKey(tool.HotkeyConfigKey ?? ""))
                await AssignMissingShortcutsAsync(configuredPath);
            var keys = ParseChord(GetConfiguredShortcut(tool));
            if (keys != null)
            {
                await Task.Delay(120);
                foreach (var k in keys) Win32.keybd_event(k, 0, 0, UIntPtr.Zero);
                for (int i = keys.Length - 1; i >= 0; i--) Win32.keybd_event(keys[i], 0, 2 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
                return true;
            }

            IntPtr instanceHwnd = FindInstanceWindow();
            if (instanceHwnd == IntPtr.Zero) return false;

            uint uiThreadId = Win32.GetWindowThreadProcessId(instanceHwnd, out _);
            if (uiThreadId == 0) return false;

            IntPtr targetHwnd = IntPtr.Zero;
            EnumThreadWindows(uiThreadId, (hWnd, _) =>
            {
                if (hWnd != instanceHwnd)
                {
                    targetHwnd = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (targetHwnd != IntPtr.Zero)
                return Win32.PostMessage(targetHwnd, Win32.WM_HOTKEY, (IntPtr)tool.HotkeyMsgId, IntPtr.Zero);

            return PostThreadMessage(uiThreadId, Win32.WM_HOTKEY, (IntPtr)tool.HotkeyMsgId, IntPtr.Zero);
        }

        return false;
    }

    public static async Task<bool> OpenSnowAirSettingsAsync(string configuredPath = null)
    {
        if (!await EnsureRunningAsync(configuredPath)) return false;
        IntPtr instanceHwnd = FindInstanceWindow();
        if (instanceHwnd == IntPtr.Zero) return false;
        return Win32.PostMessage(instanceHwnd, WmSnowAirSettings, IntPtr.Zero, IntPtr.Zero);
    }

    public static bool QuitSnowAir()
    {
        IntPtr instanceHwnd = FindInstanceWindow();
        if (instanceHwnd == IntPtr.Zero) return false;
        Win32.PostMessage(instanceHwnd, WmSnowAirQuit, IntPtr.Zero, IntPtr.Zero);
        return true;
    }

    public static void OpenScreenshotsFolder(string configuredPath = null)
    {
        string dir = null;
        try
        {
            string configPath = FindConfigJsonPath(configuredPath);
            if (configPath != null && File.Exists(configPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
                if (doc.RootElement.TryGetProperty("screenshotDir", out var prop)
                    && prop.ValueKind == JsonValueKind.String)
                {
                    string configuredDir = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(configuredDir))
                        dir = configuredDir.Trim();
                }
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "SnowAir");

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    public static async Task<(bool Ok, string Message, string ExePath)> DownloadLatestLiteAsync(
        IProgress<string> progress = null,
        CancellationToken ct = default)
    {
        string tmpPath = ManagedExePath + ".tmp";
        try
        {
            progress?.Report("Checking latest SnowAir release…");
            using var releaseResp = await Http.GetAsync("https://api.github.com/repos/CM-idea/SnowAir/releases/latest", ct);
            if (!releaseResp.IsSuccessStatusCode)
                return (false, $"GitHub returned HTTP {(int)releaseResp.StatusCode}.", null);

            await using var jsonStream = await releaseResp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: ct);
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString() ?? "latest"
                : "latest";

            if (!root.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                return (false, "No release assets found.", null);

            string downloadUrl = null;
            string assetName = null;
            int bestScore = -1;

            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                string url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                int score = name.Contains("SnowAir-Lite", StringComparison.OrdinalIgnoreCase) ? 2
                    : name.Contains("Lite", StringComparison.OrdinalIgnoreCase) ? 1
                    : 0;
                if (score > bestScore)
                {
                    bestScore = score;
                    assetName = name;
                    downloadUrl = url;
                }
            }

            if (downloadUrl == null)
                return (false, "No executable asset found in the latest release.", null);

            Directory.CreateDirectory(ManagedInstallDir);
            if (File.Exists(tmpPath)) File.Delete(tmpPath);

            progress?.Report($"Downloading {assetName}…");
            using var dlResp = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!dlResp.IsSuccessStatusCode)
                return (false, $"Download failed (HTTP {(int)dlResp.StatusCode}).", null);

            long? totalBytes = dlResp.Content.Headers.ContentLength;
            await using (var remote = await dlResp.Content.ReadAsStreamAsync(ct))
            await using (var local = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPercent = -1;
                int read;
                while ((read = await remote.ReadAsync(buffer, ct)) > 0)
                {
                    await local.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (totalBytes > 0)
                    {
                        int pct = (int)(downloaded * 100 / totalBytes.Value);
                        if (pct != lastPercent)
                        {
                            lastPercent = pct;
                            progress?.Report($"Downloading {assetName}… {pct}%");
                        }
                    }
                }
            }

            if (FindInstanceWindow() != IntPtr.Zero)
            {
                QuitSnowAir();
                await Task.Delay(300, ct);
            }

            File.Move(tmpPath, ManagedExePath, overwrite: true);
            return (true, $"Downloaded {tagName}", ManagedExePath);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tmpPath);
            return (false, "Download canceled.", null);
        }
        catch (Exception ex)
        {
            TryDelete(tmpPath);
            return (false, ex.Message, null);
        }
    }

    public static bool IsToolPinned(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return false;
        var pinned = SettingsStore.Current.SnowAirPinnedTools ?? DefaultPinnedTools;
        return pinned.Any(p => string.Equals(p, toolId, StringComparison.OrdinalIgnoreCase));
    }

    public static void ToggleToolPinned(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return;
        var list = SettingsStore.Current.SnowAirPinnedTools != null
            ? new List<string>(SettingsStore.Current.SnowAirPinnedTools)
            : new List<string>(DefaultPinnedTools);

        int idx = list.FindIndex(p => string.Equals(p, toolId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            list.RemoveAt(idx);
        }
        else
        {
            string canonical = FindTool(toolId)?.Id ?? toolId;
            list.Add(canonical);
        }

        SettingsStore.Current.SnowAirPinnedTools = list;
        SettingsStore.Save(raiseEvent: false);
        NotifyChanged();
    }

    // Chords Nimbus gives the SnowAir actions that have none by default. Ctrl+Alt+Shift+F-keys are free on ABNT2 (no AltGr clash) and rarely taken.
    private static readonly Dictionary<string, string> AutoChords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["capture_fullscreen"] = "Ctrl+Alt+Shift+F5",
        ["capture_focused_window"] = "Ctrl+Alt+Shift+F6",
        ["quick_pin"] = "Ctrl+Alt+Shift+F7",
        ["rack_toggle"] = "Ctrl+Alt+Shift+F8",
        ["toggle_pins"] = "Ctrl+Alt+Shift+F9",
        ["open_history"] = "Ctrl+Alt+Shift+F10",
        ["make_collage"] = "Ctrl+Alt+Shift+F11",
    };

    /// <summary>Writes Nimbus's chords for every SnowAir action that has no entry yet (a row the user cleared on purpose stays cleared),
    /// restarting SnowAir around the write so it neither overwrites the file on exit nor misses the change.</summary>
    private static Process[] SnowAirProcesses() =>
        Process.GetProcessesByName("SnowAir-Lite").Concat(Process.GetProcessesByName("SnowAir")).ToArray();

    private static async Task AssignMissingShortcutsAsync(string configuredPath)
    {
        try
        {
            string path = FindConfigJsonPath(configuredPath);
            if (path == null || !File.Exists(path)) return;

            bool wasRunning = IsRunning();
            if (wasRunning)
            {
                QuitSnowAir();
                for (int i = 0; i < 20 && SnowAirProcesses().Length > 0; i++)
                    await Task.Delay(100);
                // Some versions ignore the quit message; end it so it can't rewrite the file with its old shortcuts.
                foreach (var p in SnowAirProcesses()) { try { p.Kill(); p.WaitForExit(2000); } catch { } finally { p.Dispose(); } }
            }

            byte[] raw = File.ReadAllBytes(path);
            System.Text.Encoding enc = raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE ? System.Text.Encoding.Unicode
                : raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF ? System.Text.Encoding.BigEndianUnicode
                : new System.Text.UTF8Encoding(raw.Length >= 3 && raw[0] == 0xEF);
            string text = File.ReadAllText(path);
            var root = System.Text.Json.Nodes.JsonNode.Parse(text) as System.Text.Json.Nodes.JsonObject;
            if (root != null)
            {
                if (root["shortcutKey"] is not System.Text.Json.Nodes.JsonObject keys)
                {
                    keys = new System.Text.Json.Nodes.JsonObject();
                    root["shortcutKey"] = keys;
                }
                bool changed = false;
                foreach (var (id, chord) in AutoChords)
                    if (!keys.ContainsKey(id)) { keys[id] = chord; changed = true; }
                if (changed)
                {
                    File.Copy(path, path + ".nimbus-bak", overwrite: true);
                    File.WriteAllText(path, root.ToJsonString(), enc);
                }
            }

            if (wasRunning)
            {
                await EnsureRunningAsync(configuredPath);
                await Task.Delay(500);   // let it register its hotkeys
            }
        }
        catch { }
    }

    /// <summary>"Ctrl+Shift+A", "Alt+V", "F1" → virtual keys, modifiers first. Null if the chord is empty or unknown.</summary>
    internal static byte[] ParseChord(string chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) return null;
        var list = new List<byte>();
        foreach (var raw in chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string p = raw.ToUpperInvariant();
            byte vk = p switch
            {
                "CTRL" or "CONTROL" => 0x11,
                "ALT" => 0x12,
                "SHIFT" => 0x10,
                "WIN" or "META" or "SUPER" => 0x5B,
                "SPACE" => 0x20, "TAB" => 0x09, "ENTER" or "RETURN" => 0x0D, "ESC" or "ESCAPE" => 0x1B,
                "PRINTSCREEN" or "PRTSC" or "PRINT" or "SNAPSHOT" => 0x2C,
                "INSERT" or "INS" => 0x2D, "DELETE" or "DEL" => 0x2E, "HOME" => 0x24, "END" => 0x23,
                "PAGEUP" or "PGUP" => 0x21, "PAGEDOWN" or "PGDN" => 0x22,
                "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27,
                "`" or "~" => 0xC0, "-" => 0xBD, "=" => 0xBB, "[" => 0xDB, "]" => 0xDD, ";" => 0xBA, "'" => 0xDE, "," => 0xBC, "." => 0xBE, "/" => 0xBF, "\\" => 0xDC,
                _ when p.Length == 1 && char.IsLetterOrDigit(p[0]) => (byte)p[0],
                _ when p.Length >= 2 && p[0] == 'F' && int.TryParse(p[1..], out int f) && f is >= 1 and <= 24 => (byte)(0x6F + f),
                _ when p.StartsWith("NUM") && p.Length == 4 && char.IsDigit(p[3]) => (byte)(0x60 + (p[3] - '0')),
                _ => 0,
            };
            if (vk == 0) return null;
            list.Add(vk);
        }
        return list.Count == 0 ? null : list.ToArray();
    }

    private static bool IsScreenCaptureTool(string toolId) =>
        toolId is "capture" or "record" or "ocr" or "long" or "pin" or "demo"
            or "capture_fullscreen" or "capture_focused_window";

    private static bool StartSnowAir(string exe, string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string FindConfigJsonPath(string configuredPath)
    {
        string exe = ResolveExecutablePath(configuredPath);
        if (exe != null)
        {
            string dir = Path.GetDirectoryName(exe);
            if (!string.IsNullOrEmpty(dir))
            {
                string portable = Path.Combine(dir, "config.json");
                if (File.Exists(portable)) return portable;
            }
        }

        string roaming = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SnowAir",
            "config.json");
        return File.Exists(roaming) ? roaming : null;
    }

    private static string ExtractExePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            if (end > 1) s = s.Substring(1, end - 1);
        }
        else
        {
            int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0) s = s.Substring(0, exeIdx + 4);
        }
        return File.Exists(s) ? s : null;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Nimbus");
        return client;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint dwThreadId, Win32.EnumWindowsProc lpfn, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
}
