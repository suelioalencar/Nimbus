using System.IO;
using System.Text.Json;
using Nimbus.Native;
using Nimbus.Shell;

namespace Nimbus.Core;

public class PinnedApp
{
    public string Name { get; set; }
    /// <summary>Path, URI or "shell:AppsFolder\AUMID" used to launch and to get the icon.</summary>
    public string Target { get; set; }
    /// <summary>Optional exe path used to match running windows to this pin.</summary>
    public string ExePath { get; set; }
}

/// <summary>A background/tray app pinned to the menu bar: enough to rebuild a <see cref="BackgroundApp"/>.</summary>
public class PinnedTrayApp
{
    public string Name { get; set; }
    public string Target { get; set; }
    public string IconSource { get; set; }
    public string ExePath { get; set; }
    public string Family { get; set; }
    public bool IsApp { get; set; }
}

/// <summary>A folder in All Apps (Launchpad-style). Apps are referenced by their AppsFolder id.</summary>
public class AppFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Folder";
    public List<string> Apps { get; set; } = new();
}

public class AppSettings
{
    /// <summary>The welcome tour has been completed or skipped (it opens once, on the first start).</summary>
    public bool OnboardingDone { get; set; }

    /// <summary>All Apps folders; null until the starter folders have been created.</summary>
    public List<AppFolder> AppFolders { get; set; }

    // General
    public bool StartWithWindows { get; set; }
    /// <summary>Hide the Windows taskbar so the Dock is the only one. On by default; the taskbar returns when Nimbus quits.</summary>
    public bool HideTaskbar { get; set; } = true;
    /// <summary>The Windows key opens All Apps instead of the Start menu.</summary>
    public bool ReplaceStartMenu { get; set; }
    /// <summary>The language of the text in Nimbus: "System" (follow Windows), "en" or "pt".</summary>
    public string AppLanguage { get; set; } = "System";
    public string Theme { get; set; } = "System";   // System | Light | Dark

    /// <summary>The quick tiles in the Control Center, in order (ids from ControlCenter.QuickTiles); null until the user edits them.</summary>
    public List<string> ControlCenterTiles { get; set; }
    public string Accent { get; set; } = "System";  // System | Blue | Purple | Pink | Red | Orange | Yellow | Green | Graphite
    public bool UseBlur { get; set; } = true;
    /// <summary>How solid the Nimbus Terminal window is (30 = very see-through, 100 = solid).</summary>
    public int TerminalOpacity { get; set; } = 60;
    /// <summary>Drop-down terminal (like Yakuake): Win+T slides it down from the top of the screen and back up.</summary>
    public bool TerminalDropdown { get; set; }
    /// <summary>Slide the drop-down terminal away when you click somewhere else.</summary>
    public bool TerminalDropdownAutoHide { get; set; }
    /// <summary>The shell Nimbus Terminal starts with ("bash", "zsh", "cmd"…). Empty = Bash if installed, otherwise Command Prompt.</summary>
    public string TerminalShell { get; set; } = "";
    /// <summary>Key changes for Nimbus Terminal's own shortcuts (action id → keys). Missing ones use the defaults.</summary>
    public Dictionary<string, string> TerminalKeys { get; set; } = new();
    /// <summary>Look for a newer Nimbus in the background (a few times a day) and offer to update.</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>The release tag (such as v1.3.0) the user chose to skip.</summary>
    public string SkippedUpdate { get; set; } = "";
    public DateTime LastUpdateCheck { get; set; } = DateTime.MinValue;
    /// <summary>The user's keyboard shortcuts (Settings → Shortcuts).</summary>
    public List<ShortcutBinding> Shortcuts { get; set; } = Nimbus.Shell.Shortcuts.Defaults();

    // Menu bar
    public bool MenuBarEnabled { get; set; } = true;
    public bool MenuBarAllDisplays { get; set; } = true;
    /// <summary>Hide the menu bar until the pointer touches the top edge of the screen.</summary>
    public bool MenuBarAutoHide { get; set; }
    /// <summary>With auto-hide on: how long (ms) the pointer must stay at the top edge before the bar appears. Higher = less sensitive.</summary>
    public int MenuBarRevealDelayMs { get; set; } = 120;
    /// <summary>With auto-hide on: width at each top corner where the pointer does not bring the bar back. 0 = the whole edge works.</summary>
    public int MenuBarCornerIgnoreWidth { get; set; }
    /// <summary>Show status items that other programs describe in %LOCALAPPDATA%\Nimbus\widgets\*.json. Off until the user opts in.</summary>
    public bool ExternalStatusItems { get; set; }
    public bool ClockShowSeconds { get; set; }
    public bool ClockShowDate { get; set; } = true;
    public bool Clock24Hour { get; set; }
    /// <summary>A .NET date and time format string for the menu bar clock (for example "yyyy/MM/dd HH:mm"). Empty = use the options above.</summary>
    public string ClockFormat { get; set; } = "";
    /// <summary>The clock sits in the middle of the menu bar instead of at its right end (it goes back there while it doesn't fit).</summary>
    public bool ClockCentered { get; set; }
    public bool ShowBatteryPercent { get; set; } = true;
    /// <summary>More menu bar items (each can be switched off).</summary>
    public bool MenuBarShowBrightness { get; set; } = true;
    public bool MenuBarShowDisks { get; set; } = true;
    /// <summary>A chip with the current input method (中 / 英 / EN…) in the status items; click it to switch an IME between its native mode and letters.</summary>
    public bool MenuBarShowInputSource { get; set; }
    public List<string> MenuBarOrder { get; set; } = new();
    public List<string> MenuBarHidden { get; set; } = new();
    public bool MenuBarShowNotifications { get; set; } = true;
    /// <summary>Windows notifications show in Nimbus's own banners and list instead of Windows' pop-ups.</summary>
    public bool CustomNotifications { get; set; } = true;
    /// <summary>"Sonoma" (default): the banner looks like current macOS (rounder, translucent, no time, two lines of text). "BigSur": the older look.</summary>
    public string NotificationStyle { get; set; } = "Sonoma";
    public bool MenuBarShowPrivacy { get; set; } = true;

    // SnowAir integration
    public bool SnowAirEnabled { get; set; } = true;
    public bool SnowAirShowMenuButton { get; set; } = true;
    public bool SnowAirAutoStart { get; set; } = true;
    public string SnowAirExecutablePath { get; set; } = "";
    public List<string> SnowAirPinnedTools { get; set; } = new() { "capture", "record", "ocr" };

    // OpenPixel integration
    public bool OpenPixelHubEnabled { get; set; } = true;
    public bool OpenPixelLyricsEnabled { get; set; } = true;
    public bool OpenPixelAlbumBackdrop { get; set; } = true;
    public bool OpenPixelVisualizerEnabled { get; set; } = true;
    public string OpenPixelProgressStyle { get; set; } = "Wave";
    public bool OpenPixelMediaLoop { get; set; }
    public bool OpenPixelEasySnapEnabled { get; set; } = true;
    public string OpenPixelEasySnapPreset { get; set; } = "PriorityGrid";
    public bool OpenPixelRadialConverterEnabled { get; set; } = true;
    public string OpenPixelGitHubUser { get; set; } = "";

    // OpenPixel Dynamic Island & Wellness Reminders
    public bool DynamicIslandEnabled { get; set; } = true;
    public bool IslandOnRight { get; set; }
    public bool WellnessRemindersEnabled { get; set; } = true;
    /// <summary>When each reminder is next due, so restarting Nimbus doesn't start every countdown over.</summary>
    public Dictionary<string, DateTime> WellnessNextDue { get; set; } = new();
    public int WellnessWaterMinutes { get; set; } = 45;
    public int WellnessPostureMinutes { get; set; } = 30;
    public int WellnessEyesMinutes { get; set; } = 20;
    public int WellnessStretchMinutes { get; set; } = 60;
    // Island focus timer (Pomodoro): focus / short break / long break lengths in minutes, and how many focus sessions before the long break.
    public int PomodoroFocusMinutes { get; set; } = 25;
    public int PomodoroShortBreakMinutes { get; set; } = 5;
    public int PomodoroLongBreakMinutes { get; set; } = 15;
    public int PomodoroSessionsBeforeLong { get; set; } = 4;

    // GlintBar top bar widgets
    public bool GlintWidgetsEnabled { get; set; } = true;
    public bool GlintShowCpu { get; set; } = true;
    public bool GlintShowRam { get; set; } = true;
    public bool GlintShowNetwork { get; set; } = true;
    public bool GlintShowWeather { get; set; } = true;
    public bool GlintShowCrypto { get; set; } = false;
    public bool GlintShowCurrency { get; set; } = false;
    public bool GlintShowDayProgress { get; set; } = false;
    public bool GlintShowAi { get; set; } = true;
    /// <summary>Widgets pinned to the menu bar itself (ids: cpu, ram, net, weather, crypto, currency, day). The rest live only in the Widget Center.</summary>
    public List<string> GlintPinned { get; set; } = new();
    public string GlintWeatherCity { get; set; } = "";
    public bool GlintWeatherFahrenheit { get; set; } = false;

    // macOS-style icons from macOSicons.com (each person uses their own free API key)
    /// <summary>"Original", "BigSur" (rounded-square tiles) or "WhiteSur" (the WhiteSur icon theme) for every app. New installs start with BigSur.</summary>
    public string IconStyle { get; set; } = "BigSur";
    /// <summary>App icon source → a style of its own (set from the app's right-click menu).</summary>
    public Dictionary<string, string> IconStyleOverrides { get; set; } = new();
    public bool IconStylesMigrated { get; set; }
    /// <summary>Old setting, only read once to carry it over to IconStyle.</summary>
    public bool BigSurIcons { get; set; }
    public bool MacIconsEnabled { get; set; }
    public string MacIconsApiKey { get; set; } = "";
    /// <summary>App icon source → the downloaded icon picked for it.</summary>
    public Dictionary<string, string> MacIconOverrides { get; set; } = new();
    public string MacIconsMonth { get; set; } = "";
    public int MacIconsSearches { get; set; }
    /// <summary>Shake the mouse and the pointer grows so it is easy to find.</summary>
    public bool ShakeToFindCursor { get; set; }   // off unless the user turns it on
    /// <summary>Press Space on a selected file in File Explorer or on the desktop to preview it.</summary>
    public bool QuickLook { get; set; } = true;
    /// <summary>Nimbus receives the tray icons (passing them on to Explorer), so a pinned tray app opens its own flyout.</summary>
    public bool TrayHostEnabled { get; set; } = true;
    /// <summary>Alt+Tab shows the macOS app switcher (one icon per app) instead of the Windows window switcher.</summary>
    public bool MacAppSwitcher { get; set; } = false;
    /// <summary>Ctrl+Shift+Esc opens Activity Monitor (Nimbus's own) instead of the Windows Task Manager.</summary>
    public bool ActivityMonitorForTaskManager { get; set; } = true;
    /// <summary>Retired: Nimbus's Finder was removed in favour of the Windows File Explorer. Always false; a saved true is ignored.</summary>
    public bool FinderOnWinE { get => false; set { } }
    /// <summary>A Finder-style right-click menu in File Explorer and on the desktop.</summary>
    public bool MacContextMenu { get; set; } = true;
    /// <summary>Set once the Win+E "open File Explorer or switch to it" shortcut has been offered to an existing install.</summary>
    public bool ExplorerShortcutAdded { get; set; }
    /// <summary>Alt+1 … Alt+9 and Alt+0 switch to the numbered windows of the current desktop.</summary>
    public bool WindowNumberShortcuts { get; set; } = true;
    /// <summary>Win+1 … Win+0 switch to virtual desktops 1 … 10; Win+Shift+1 … 0 move the window in front to one.</summary>
    public bool VirtualDesktopShortcuts { get; set; } = true;

    // Dock
    public bool DockEnabled { get; set; } = true;
    /// <summary>"Right", "Left", or "Bottom".</summary>
    public string DockPosition { get; set; } = "Right";
    /// <summary>Stretch the Dock across the full screen edge (Ubuntu-style panel) instead of a floating pill.</summary>
    public bool DockFullEdge { get; set; } = true;
    public double DockIconSize { get; set; } = 48;
    /// <summary>
    /// Corner radius of the Dock plate in DIPs. -1 = automatic (the look Nimbus always had). 0 to 50 sets it; a very large value
    /// (the "Capsule" button stores 999) is cut down to half the plate's height, so the ends stay round at any icon size.
    /// Windows rounds the blur behind the Dock by a fixed amount and cannot clip it to another shape, so any radius set here draws the
    /// Dock without the blur (a clean tinted plate, the same at every value). Only the automatic setting keeps the blur.
    /// </summary>
    public double DockCornerRadius { get; set; } = -1;
    public bool DockMagnification { get; set; } = true;
    public double DockMagnifiedSize { get; set; } = 80;
    public bool DockAutoHide { get; set; } = true;
    public bool DockShowRunningApps { get; set; } = true;
    /// <summary>macOS-style recent apps: the last apps you closed stay at the end of the Dock.</summary>
    public bool DockShowRecentApps { get; set; } = false;
    /// <summary>Each open window is its own live thumbnail tile in the Dock (macOS-style), after the pinned apps.</summary>
    public bool DockWindowThumbnails { get; set; } = true;
    public int DockRecentAppsCount { get; set; } = 3;
    public List<PinnedApp> DockRecentApps { get; set; } = new();
    /// <summary>A Mission Control button in the Dock that opens Windows Task View (Win+Tab). Off until the user adds it.</summary>
    public bool DockShowMissionControl { get; set; }
    public List<PinnedApp> PinnedApps { get; set; }

    // Launcher
    public bool LauncherEnabled { get; set; } = true;
    public string LauncherHotkey { get; set; } = "Alt+Space";
    public bool LauncherSearchFiles { get; set; } = true;
    public bool LauncherDoubleShift { get; set; } = true;
    public bool LauncherShowPreview { get; set; } = true;
    public double LauncherZoom { get; set; } = 0.1;

    // All Apps (Launchpad-style grid)
    public bool DockShowAllApps { get; set; } = true;
    /// <summary>In All Apps, folders come before loose apps (until you arrange them yourself).</summary>
    public bool AllAppsFoldersFirst { get; set; } = true;
    /// <summary>The order you gave apps and folders in All Apps (app ids and "folder:" ids). Empty = alphabetical.</summary>
    public List<string> AllAppsOrder { get; set; } = new();
    /// <summary>The order you gave the apps in the background-apps flyout.</summary>
    public List<string> BackgroundAppsOrder { get; set; } = new();
    /// <summary>Background/tray apps pinned to the menu bar as icon buttons.</summary>
    public List<PinnedTrayApp> PinnedTrayApps { get; set; } = new();
    public string AllAppsHotkey { get; set; } = "Alt+F1";

    // Desktop: Stage Manager & Hot Corners
    public bool StageManager { get; set; }
    /// <summary>
    /// The Stage Manager strip slides in only when the pointer is pushed against the left edge of the screen. When off, it also stays
    /// visible whenever the window in front does not reach the strip (on the empty desktop, or while a menu such as the pear menu is open).
    /// </summary>
    public bool StageStripOnlyAtEdge { get; set; } = true;
    /// <summary>Stage Manager leaves the other windows open when you switch apps instead of minimizing them (the strip still lists them).</summary>
    public bool StageKeepWindows { get; set; }
    public string HotCornerTopLeft { get; set; } = "None";
    public string HotCornerTopRight { get; set; } = "None";
    public string HotCornerBottomLeft { get; set; } = "Mission Control";
    public string HotCornerBottomRight { get; set; } = "Desktop";

    // Desktop: Shelf (a place to hold files while you gather them)
    public bool ShelfEnabled { get; set; }
    /// <summary>A thin tab at the right edge of the screen that opens the Shelf when you drag files onto it.</summary>
    public bool ShelfEdgeTab { get; set; } = true;

    // Desktop: widgets
    public bool WidgetsEnabled { get; set; }
    /// <summary>The place the Weather widget shows (a city name). Empty = the widget asks for one. Only the name is sent, to Open-Meteo.</summary>
    public string WeatherCity { get; set; } = "";
    /// <summary>"Auto" follows the region, "Metric" is °C, "Imperial" is °F.</summary>
    public string WeatherUnits { get; set; } = "Auto";
    /// <summary>The widgets on the desktop and where they sit (fractions of the work area, so they survive DPI and resolution changes).</summary>
    public List<Nimbus.Widgets.WidgetPlacement> Widgets { get; set; } = new();

    /// <summary>Which settings migrations have run on this file (see SettingsStore.Migrate). 0 = a file from before versioning.</summary>
    public int SettingsVersion { get; set; }

    // Windows
    public bool WindowControlsEnabled { get; set; } = false;
    /// <summary>"Auto" follows the window's caption buttons. "Left" and "Right" request a fixed side.</summary>
    public string WindowControlsPosition { get; set; } = "Auto";
    /// <summary>
    /// Draw the buttons from inside each app (a small DLL Nimbus loads into ordinary apps), so every window has them, not only the
    /// active one. Needs <see cref="WindowControlsEnabled"/>. Games are never touched.
    /// </summary>
    public bool InjectWindowControls { get; set; } = false;
    /// <summary>Program names (for example "obs64.exe") that never get in-app buttons.</summary>
    public List<string> WindowControlsExcludedApps { get; set; } = new();
    /// <summary>Animate closing and minimising with the window buttons: a fade on close, a genie into the Dock on minimise.</summary>
    public bool WindowAnimations { get; set; } = false;
    /// <summary>
    /// Efficiency mode: "Auto" (while Windows' Energy Saver is on), "On" or "Off". While it is on, Nimbus checks things
    /// less often, refreshes widgets less often, skips window animations, and asks Windows for EcoQoS.
    /// </summary>
    public string EfficiencyMode { get; set; } = "Auto";
    /// <summary>Hide the standard Windows minimize / maximize / close buttons.</summary>
    public bool HideWindowsCaptionButtons { get; set; } = false;
    /// <summary>Keep app windows out of the menu bar / Dock / Stage Manager area.</summary>
    public bool KeepWindowsClear { get; set; } = true;
}

public static class SettingsStore
{
    /// <summary>
    /// Where Nimbus keeps its files. NIMBUS_DATA (for tests and screenshots) points it somewhere else, so a fresh profile can be tried
    /// without touching the real one; PEARUI_DATA, the name this app was known by before Nimbus, still works.
    /// </summary>
    public static readonly string Folder = Environment.GetEnvironmentVariable("NIMBUS_DATA")
        ?? Environment.GetEnvironmentVariable("PEARUI_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nimbus");

    private static bool UsesDefaultFolder =>
        Environment.GetEnvironmentVariable("NIMBUS_DATA") == null && Environment.GetEnvironmentVariable("PEARUI_DATA") == null;
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Current { get; private set; } = new();

    /// <summary>Raised (on the UI thread) after settings were saved.</summary>
    public static event Action Changed;

    /// <summary>
    /// First start of Nimbus on an account that ran PearUI: copies %APPDATA%\PearUI to %APPDATA%\Nimbus (the PearUI folder is left in
    /// place), and the user's own bar widgets from %LOCALAPPDATA%\PearUI\widgets. Logs and the old clipboard history (SnowAir does
    /// that now) are not copied. Nothing is overwritten, and nothing happens once Nimbus has a settings file of its own.
    /// </summary>
    private static void MigrateFromPearUI()
    {
        if (!UsesDefaultFolder) return;
        try
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string oldDir = Path.Combine(roaming, "PearUI");
            if (!File.Exists(FilePath) && Directory.Exists(oldDir))
                CopyTree(oldDir, Folder, skipFiles: new[] { "error.log", "audio.log", "contextmenu.log", "clipboard.dat" }, skipDirs: new[] { "clips" });

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string oldWidgets = Path.Combine(local, "PearUI", "widgets");
            string newWidgets = Path.Combine(local, "Nimbus", "widgets");
            if (Directory.Exists(oldWidgets) && !Directory.Exists(newWidgets))
                CopyTree(oldWidgets, newWidgets, null, null);
        }
        catch { }
    }

    private static void CopyTree(string from, string to, string[] skipFiles, string[] skipDirs)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.EnumerateFiles(from))
        {
            string name = Path.GetFileName(file);
            if (skipFiles != null && skipFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            string target = Path.Combine(to, name);
            try { if (!File.Exists(target)) File.Copy(file, target); } catch { }
        }
        foreach (string dir in Directory.EnumerateDirectories(from))
        {
            string name = Path.GetFileName(dir);
            if (skipDirs != null && skipDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            CopyTree(dir, Path.Combine(to, name), null, null);
        }
    }

    public static void Load()
    {
        MigrateFromPearUI();

        // One-time migration from the app's older name.
        try
        {
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MacUI", "settings.json");
            if (!File.Exists(FilePath) && File.Exists(old))
            {
                Directory.CreateDirectory(Folder);
                File.Copy(old, FilePath);
            }
        }
        catch { }

        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
        }
        catch { Current = new AppSettings(); }

        if (Current.PinnedApps == null)
        {
            Current.PinnedApps = DefaultPins();
            Save(raiseEvent: false);
        }

        Migrate();
    }

    /// <summary>Bump when a default changes in a way that existing settings files must follow (see <see cref="Migrate"/>).</summary>
    private const int CurrentVersion = 107;

    /// <summary>
    /// A new default only reaches people who have no settings file yet: everyone upgrading keeps the value an older version saved.
    /// Each step below runs once per settings file, then the version is stamped so later choices are never overridden.
    /// </summary>
    private static void Migrate()
    {
        if (Current.SettingsVersion >= CurrentVersion) return;

        // v1: the Mac window buttons were off and on the left until 1.5.x; they are now on and on the right, in place of the Windows
        // buttons. Before this version Settings had no switch or position for them, so the old saved values were only ever the old
        // defaults, never a choice.
        if (Current.SettingsVersion < 1)
        {
            Current.WindowControlsEnabled = true;
            Current.WindowControlsPosition = "Right";
            Current.InjectWindowControls = true;
        }

        // v2: Nimbus's own taskbar (the Dock) is the default experience: the Dock is shown and the Windows taskbar is hidden while Nimbus runs.
        // Both were off by default for older installs (HideTaskbar) or could have been switched off (DockEnabled); everyone is moved
        // to the new default once, and can still switch either off afterwards in Settings.
        if (Current.SettingsVersion < 2)
        {
            Current.DockEnabled = true;
            Current.HideTaskbar = true;
        }

        // v3: the old "Right" setting meant replacing Windows' buttons. Follow them on mirrored windows too.
        if (Current.SettingsVersion < 3 && Current.WindowControlsPosition == "Right")
            Current.WindowControlsPosition = "Auto";

        // v100: Restore native Windows window buttons by default and disable Mac window control injection/animations.
        if (Current.SettingsVersion < 100)
        {
            Current.WindowControlsEnabled = false;
            Current.InjectWindowControls = false;
            Current.HideWindowsCaptionButtons = false;
            Current.WindowAnimations = false;
        }

        // v101: Dock defaults to Right edge as a full-edge Ubuntu-style panel.
        if (Current.SettingsVersion < 101)
        {
            Current.DockPosition = "Right";
            Current.DockFullEdge = true;
        }

        // v102: Enable OpenPixel Dynamic Island, Wellness Reminders, and GlintBar default widgets.
        if (Current.SettingsVersion < 102)
        {
            Current.DynamicIslandEnabled = true;
            Current.WellnessRemindersEnabled = true;
            Current.GlintWidgetsEnabled = true;
            Current.GlintShowCpu = true;
            Current.GlintShowRam = true;
            Current.GlintShowNetwork = true;
            Current.GlintShowWeather = true;
        }

        // v103: widgets live in the Widget Center; nothing is pinned to the menu bar until the user pins it.
        if (Current.SettingsVersion < 103)
        {
            Current.GlintPinned = new();
        }

        // v104: Alt+Tab back to the standard Windows switcher.
        if (Current.SettingsVersion < 104)
            Current.MacAppSwitcher = false;

        // v105: open windows show as live thumbnails in the Dock.
        if (Current.SettingsVersion < 105) Current.DockWindowThumbnails = true;
        // v107: the Dock only shows pinned and running apps; recently closed ones no longer linger at its end.
        if (Current.SettingsVersion < 107)
            Current.DockShowRecentApps = false;
        Current.SettingsVersion = CurrentVersion;
        Save(raiseEvent: false);
    }

    public static void Save(bool raiseEvent = true)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, Options));
        }
        catch { }
        if (raiseEvent) Changed?.Invoke();
    }

    private static List<PinnedApp> DefaultPins()
    {
        var list = new List<PinnedApp>();
        void AddPath(string name, string path)
        {
            if (File.Exists(path)) list.Add(new PinnedApp { Name = name, Target = path, ExePath = path });
        }
        void AddAumid(string name, string aumid)
        {
            string t = @"shell:AppsFolder\" + aumid;
            if (ShellIcons.Exists(t)) list.Add(new PinnedApp { Name = name, Target = t });
        }

        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        AddPath("File Explorer", Path.Combine(win, "explorer.exe"));
        string edge = Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe");
        if (!File.Exists(edge)) edge = Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe");
        AddPath("Microsoft Edge", edge);
        AddPath("Google Chrome", Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"));
        AddAumid("Mail", "microsoft.windowscommunicationsapps_8wekyb3d8bbwe!microsoft.windowslive.mail");
        AddAumid("Photos", "Microsoft.Windows.Photos_8wekyb3d8bbwe!App");
        AddAumid("Calculator", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App");
        AddAumid("Notepad", "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App");
        AddAumid("Terminal", "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App");
        AddAumid("Microsoft Store", "Microsoft.WindowsStore_8wekyb3d8bbwe!App");
        AddAumid("Settings", "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel");
        return list;
    }
}
