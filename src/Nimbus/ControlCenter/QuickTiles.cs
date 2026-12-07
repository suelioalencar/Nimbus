using Microsoft.Win32;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Themes;
using Windows.Devices.Radios;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace Nimbus.ControlCenter;

/// <summary>What a quick tile shows right now.</summary>
internal readonly record struct TileState(bool On, string Sub, bool Available = true);

/// <summary>
/// One tile in the Control Center's quick row. A toggle has <see cref="ReadAsync"/> and <see cref="SetAsync"/>; a shortcut only has
/// <see cref="Run"/> (it opens something and closes the panel). The user picks which of them show, and in what order (see <see cref="QuickTiles.Chosen"/>).
/// </summary>
internal sealed class QuickTile
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Glyph { get; init; }
    /// <summary>The full name for the tooltip, when the label on the tile has to be short.</summary>
    public string FullName { get; init; }
    public Func<Task<TileState>> ReadAsync { get; init; }
    public Func<bool, Task> SetAsync { get; init; }
    public Action Run { get; init; }
}

internal static class QuickTiles
{
    public static readonly IReadOnlyList<QuickTile> All = new QuickTile[]
    {
        new() { Id = "screenshot", Label = "Screenshot", Glyph = "\uE722", Run = () => _ = SnowAirBridge.LaunchToolAsync("capture", SettingsStore.Current.SnowAirExecutablePath) },
        // Win+Shift+R starts a screen recording in the Snipping Tool (Windows 11 22H2 and later).
        new() { Id = "record", Label = "Record", Glyph = "\uE81D", Run = () => Win32.PressKeys(Win32.VK_LWIN, 0x10, (byte)'R') },
        new() { Id = "airplane", Label = "Airplane", Glyph = "\uE709", ReadAsync = Airplane.ReadAsync, SetAsync = Airplane.SetAsync },
        new() { Id = "hotspot", Label = "Hotspot", Glyph = "\uEC3F", ReadAsync = Hotspot.ReadAsync, SetAsync = Hotspot.SetAsync },
        new() { Id = "darkmode", Label = "Dark Mode", Glyph = "\uE790", ReadAsync = DarkModeTile.ReadAsync, SetAsync = DarkModeTile.SetAsync },
        // Windows keeps Night Light in an undocumented registry value that changes between versions, so this opens its settings page.
        new() { Id = "nightlight", Label = "Night", FullName = "Night Light", Glyph = "\uEC8A", Run = () => Launch.Settings("nightlight") },
        new() { Id = "location", Label = "Location", Glyph = "\uE707", ReadAsync = () => Task.FromResult(Location.Read()), Run = () => Launch.Settings("privacy-location") },
    };

    /// <summary>What a new profile shows.</summary>
    public static readonly string[] Default = { "screenshot", "record", "airplane", "hotspot", "darkmode", "nightlight" };

    public static QuickTile Find(string id) => All.FirstOrDefault(t => t.Id == id);

    /// <summary>The tiles the user chose, in order. Unknown ids (from a newer version) are skipped.</summary>
    public static List<QuickTile> Chosen() =>
        (SettingsStore.Current.ControlCenterTiles ?? Default.ToList()).Select(Find).Where(t => t != null).Distinct().ToList();

    public static void Save(IEnumerable<QuickTile> tiles)
    {
        SettingsStore.Current.ControlCenterTiles = tiles.Select(t => t.Id).ToList();
        SettingsStore.Save();
    }
}

/// <summary>Airplane mode: every radio off, then back on as they were.</summary>
internal static class Airplane
{
    private static readonly HashSet<RadioKind> Controlled = new() { RadioKind.WiFi, RadioKind.Bluetooth, RadioKind.MobileBroadband, RadioKind.FM };
    private static HashSet<RadioKind> _wasOn = new();

    private static async Task<List<Radio>> RadiosAsync()
    {
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return new();
            return (await Radio.GetRadiosAsync()).Where(r => Controlled.Contains(r.Kind)).ToList();
        }
        catch { return new(); }
    }

    public static async Task<TileState> ReadAsync()
    {
        var radios = await RadiosAsync();
        if (radios.Count == 0) return new(false, Loc.T("Unavailable"), false);
        bool on = radios.All(r => r.State != RadioState.On);
        return new(on, on ? Loc.T("On") : Loc.T("Off"));
    }

    public static async Task SetAsync(bool on)
    {
        var radios = await RadiosAsync();
        if (on)
        {
            _wasOn = radios.Where(r => r.State == RadioState.On).Select(r => r.Kind).ToHashSet();
            foreach (var r in radios) await r.SetStateAsync(RadioState.Off);
        }
        else
        {
            // Back to what was on before; after a restart nothing is remembered, so Wi-Fi and Bluetooth come back.
            var back = _wasOn.Count > 0 ? _wasOn : new HashSet<RadioKind> { RadioKind.WiFi, RadioKind.Bluetooth };
            foreach (var r in radios.Where(r => back.Contains(r.Kind))) await r.SetStateAsync(RadioState.On);
        }
    }
}

/// <summary>Mobile hotspot, shared from the connection that has internet.</summary>
internal static class Hotspot
{
    private static NetworkOperatorTetheringManager Manager()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null) return null;
            if (NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile) != TetheringCapability.Enabled) return null;
            return NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
        }
        catch { return null; }
    }

    public static Task<TileState> ReadAsync()
    {
        var m = Manager();
        if (m == null) return Task.FromResult(new TileState(false, Loc.T("Unavailable"), false));
        bool on = m.TetheringOperationalState == TetheringOperationalState.On;
        return Task.FromResult(new TileState(on, on ? Loc.T("On") : Loc.T("Off")));
    }

    public static async Task SetAsync(bool on)
    {
        var m = Manager();
        if (m == null) return;
        try { _ = on ? await m.StartTetheringAsync() : await m.StopTetheringAsync(); }
        catch { /* the tile reads the real state again right after */ }
    }
}

/// <summary>Location services (the master switch in Settings), read only: it takes administrator rights to flip, so the tile opens its page.</summary>
internal static class Location
{
    public static TileState Read()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location");
            bool on = !string.Equals(k?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
            return new(on, on ? Loc.T("On") : Loc.T("Off"));
        }
        catch { return new(false, Loc.T("Settings")); }
    }
}

/// <summary>System and Nimbus Dark Mode toggle.</summary>
internal static class DarkModeTile
{
    public static Task<TileState> ReadAsync()
    {
        bool dark = ThemeManager.IsDark;
        return Task.FromResult(new TileState(dark, dark ? Loc.T("On") : Loc.T("Off")));
    }

    public static Task SetAsync(bool dark)
    {
        SystemStatus.SetSystemDark(dark);
        if (SettingsStore.Current.Theme != "System")
        {
            SettingsStore.Current.Theme = "System";
            SettingsStore.Save();
        }
        ThemeManager.Apply();
        return Task.CompletedTask;
    }
}
