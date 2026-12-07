using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nimbus.MenuBar;

/// <summary>
/// Status items drawn by other programs. Each program drops a small JSON file into %LOCALAPPDATA%\Nimbus\widgets and the
/// bar shows its text (SwiftBar / Waybar style). Opt-in: nothing is read until it is switched on in Settings.
/// <code>{ "id": "metor", "text": "¥41.41", "tooltip": "AI Quota Monitor", "status": "ok", "onClickCommand": "metor://toggle" }</code>
/// </summary>
public partial class MenuBarWindow
{
    private const int MaxExternalItems = 20;
    private const int MaxExternalFileBytes = 16 * 1024;
    private const int MaxExternalTextLength = 40;
    private const string ExternalPrefix = "ext:";

    /// <summary>Where programs put their status files.</summary>
    public static string ExternalItemsDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nimbus", "widgets");

    /// <summary>
    /// Puts a template, sample.json, in the folder (kept if it is already there). Its text is empty, which Nimbus does not show,
    /// so it is inert until someone fills it in: copy it, give it an id and some text.
    /// </summary>
    public static void EnsureSampleFile()
    {
        try
        {
            Directory.CreateDirectory(ExternalItemsDirectory);
            string path = Path.Combine(ExternalItemsDirectory, "sample.json");
            if (!File.Exists(path)) File.WriteAllText(path, SampleJson, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    private const string SampleJson = """
        {
          "_help": "Template for a menu bar item. Fill in 'text' to show it (an empty text is hidden). Copy this file to make more: each needs its own id.",
          "id": "sample",
          "text": "",
          "tooltip": "Shown when the pointer rests on the item",
          "status": "ok",
          "onClickCommand": "https://example.com"
        }
        """;

    private const string ExampleScriptName = "cpu-example.ps1";

    /// <summary>Opens the folder in Explorer (creating it first). With a file name, that file is selected.</summary>
    public static void OpenExternalItemsFolder(string selectFile = null)
    {
        try
        {
            EnsureSampleFile();
            string arg = selectFile != null ? "/select,\"" + Path.Combine(ExternalItemsDirectory, selectFile) + "\"" : "\"" + ExternalItemsDirectory + "\"";
            Process.Start(new ProcessStartInfo("explorer.exe", arg) { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>
    /// Writes a working example next to the status files: a PowerShell script that shows the CPU load in the bar. An existing
    /// copy is kept (it may have been edited). Returns the file name, or null if the folder cannot be written.
    /// </summary>
    public static string CreateExampleScript()
    {
        try
        {
            EnsureSampleFile();
            string path = Path.Combine(ExternalItemsDirectory, ExampleScriptName);
            if (!File.Exists(path)) File.WriteAllText(path, ExampleScript, new System.Text.UTF8Encoding(true));
            return ExampleScriptName;
        }
        catch { return null; }
    }

    private const string ExampleScript = @"# Nimbus menu bar example: shows the CPU load in the menu bar.
#
# Run it:   powershell -ExecutionPolicy Bypass -File cpu-example.ps1
# Stop it:  close its window (or press Ctrl+C). Delete cpu-example.json and the item goes away.
# Needs ""Show status items from other programs"" turned on in Nimbus Settings.
#
# How it works: write a small JSON file into this folder and Nimbus shows its text in the bar.
#   id              a short name, letters and digits (required)
#   text            what to show, up to 40 characters (required)
#   tooltip         shown when the pointer rests on it
#   status          ok, warn or error (warn is orange, error is red)
#   onClickCommand  a link opened on click, for example https://example.com or myapp://toggle
# Edit this script to show anything: a stock price, a build result, the time in another city.

$dir  = Join-Path $env:LOCALAPPDATA 'Nimbus\widgets'
$file = Join-Path $dir 'cpu-example.json'
New-Item -ItemType Directory -Force -Path $dir | Out-Null

while ($true) {
    $cpu = [int](Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average
    $status = if ($cpu -ge 90) { 'error' } elseif ($cpu -ge 70) { 'warn' } else { 'ok' }
    $item = [ordered]@{
        id             = 'cpu-example'
        text           = ""CPU $cpu%""
        tooltip        = 'Example from Nimbus: CPU load, updated every 5 seconds'
        status         = $status
        onClickCommand = 'https://github.com/suelioalencar/Nimbus'
    }
    # Write to a temporary file first, so Nimbus never reads a half-written one.
    $item | ConvertTo-Json | Set-Content -Path ""$file.tmp"" -Encoding UTF8
    Move-Item -Force ""$file.tmp"" $file
    Start-Sleep -Seconds 5
}
";

    private sealed record ExternalData(string Id, string Text, string Tooltip, string Status, string Command);

    private readonly Dictionary<string, (StatusItem Item, TextBlock Label)> _externalItems = new();
    private readonly Dictionary<string, string> _externalCommands = new();

    /// <summary>Re-reads the folder (called from the status timer). Cheap when switched off or empty.</summary>
    private void UpdateExternalItems()
    {
        if (_statusItems == null) return;
        bool layoutChanged = false;

        var found = S.ExternalStatusItems ? ReadExternalItems() : new Dictionary<string, ExternalData>();

        foreach (var key in _externalItems.Keys.Where(k => !found.ContainsKey(k)).ToList())
        {
            var (item, _) = _externalItems[key];
            RightPanel.Children.Remove(item.Button);
            _statusItems.Remove(item);
            _externalItems.Remove(key);
            _externalCommands.Remove(key);
            layoutChanged = true;
        }

        foreach (var (key, d) in found)
        {
            if (!_externalItems.TryGetValue(key, out var entry))
            {
                var label = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var button = new Button { Style = (Style)FindResource("BarButton"), Content = label, MaxWidth = 220 };
                var item = new StatusItem(key, button, d.Id, "\uE9D9", () => LaunchExternal(key));
                button.Click += (_, _) => LaunchExternal(key);
                WireStatusItem(item);
                _statusItems.Add(item);
                entry = (item, label);
                _externalItems[key] = entry;
                layoutChanged = true;
            }
            entry.Label.Text = d.Text;
            entry.Label.Foreground = d.Status switch
            {
                "warn" or "warning" => new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)),
                "error" or "critical" => new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)),
                _ => (Brush)FindResource("Brush.Text"),
            };
            entry.Item.Button.ToolTip = string.IsNullOrWhiteSpace(d.Tooltip) ? null : d.Tooltip;
            _externalCommands[key] = d.Command;
        }

        if (layoutChanged) ApplyItemLayout();
    }

    private Dictionary<string, ExternalData> ReadExternalItems()
    {
        var result = new Dictionary<string, ExternalData>();
        try
        {
            if (!Directory.Exists(ExternalItemsDirectory)) return result;
            foreach (var file in Directory.EnumerateFiles(ExternalItemsDirectory, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (result.Count >= MaxExternalItems) break;
                var d = ParseExternalFile(file);
                if (d != null) result[ExternalPrefix + d.Id] = d;
            }
        }
        catch { /* the folder is being written to, or unreadable: keep whatever we have next tick */ }
        return result;
    }

    private static ExternalData ParseExternalFile(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (info.Length > MaxExternalFileBytes) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

            string text = Str("text").Trim();
            if (text.Length == 0) return null;
            if (text.Length > MaxExternalTextLength) text = text[..MaxExternalTextLength] + "…";
            string id = SanitizeId(Str("id"));
            if (id.Length == 0) id = SanitizeId(Path.GetFileNameWithoutExtension(file));
            if (id.Length == 0) return null;
            return new ExternalData(id, text, Str("tooltip"), Str("status").ToLowerInvariant(), Str("onClickCommand").Trim());
        }
        catch { return null; }
    }

    private static string SanitizeId(string id) =>
        new string(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').Take(64).ToArray());

    private void LaunchExternal(string key)
    {
        if (_externalCommands.TryGetValue(key, out var cmd)) TryLaunchExternalUri(cmd);
    }

    /// <summary>
    /// Opens a URI, for example <c>metor://toggle</c> or <c>https://…</c>. Only URIs: a program name or a command line is refused,
    /// because the file sits in a folder any program can write to. Schemes that run or open local files are refused too.
    /// </summary>
    internal static bool TryLaunchExternalUri(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (!Uri.TryCreate(command, UriKind.Absolute, out var uri) || !command.Contains("://", StringComparison.Ordinal)) return false;
        if (BlockedSchemes.Contains(uri.Scheme)) return false;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); return true; }
        catch { return false; }
    }

    private static readonly HashSet<string> BlockedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "file", "javascript", "vbscript", "data", "ms-msdt", "search-ms", "search", "ms-officecmd", "ms-appinstaller", "mshta", "ms-cxh", "ms-cxh-full",
    };
}
