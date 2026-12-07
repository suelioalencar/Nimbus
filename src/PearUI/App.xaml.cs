using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using PearUI.ControlCenter;
using PearUI.Core;
using PearUI.Dock;
using PearUI.Launcher;
using PearUI.MenuBar;
using PearUI.Native;
using PearUI.Settings;
using PearUI.Themes;
using PearUI.WindowControls;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PearUI;

public partial class App : Application
{
    public static App Instance => (App)Current;

    private const string MutexName = "PearUI.SingleInstance.v1";
    private const string QuitEventName = "PearUI.Quit.v1";
    private const string ShowEventName = "PearUI.ShowSettings.v1";

    private Mutex _mutex;
    private EventWaitHandle _quitEvent, _showEvent;
    private HotkeyManager _hotkeys;
    private int _launcherHotkeyId;
    private Forms.NotifyIcon _tray;

    private readonly List<MenuBarWindow> _menuBars = new();
    private DockWindow _dock;
    private LauncherWindow _launcher;
    private ControlCenterWindow _controlCenter;
    private SettingsWindow _settings;
    private TrafficLightsWindow _trafficLights;
    private AllApps.AllAppsWindow _allApps;
    private Shell.HotCorners _hotCorners;
    private WindowFitter _windowFitter;
    private Shell.StartMenuBlocker _startBlocker;
    private WindowControls.CaptionButtonHider _captionHider;
    private WindowControls.WindowHookInjector _hookInjector;
    private int _allAppsHotkeyId;
    private int _radialHotkeyId, _colorPickerHotkeyId, _wallpaperHotkeyId;
    private OpenPixel.DynamicIslandWindow _island;
    private bool _glassApplied;

    private AppSettings _applied;
    private DispatcherTimer _displayDebounce;
    private bool _quitting;

    public bool LauncherHotkeyOk { get; private set; } = true;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    protected override void OnStartup(StartupEventArgs e)
    {
        Motion.Init();   // animations at the monitor's refresh rate, not 60 fps
        base.OnStartup(e);
        // Started via "dotnet PearUI.dll": detach from (and thereby close) the host's console window.
        FreeConsole();
        // Used by install.ps1: save the pear logo as an .ico for the Start Menu shortcut, then exit.
        int iconArg = Array.FindIndex(e.Args, a => a.Equals("--write-icon", StringComparison.OrdinalIgnoreCase));
        if (iconArg >= 0 && iconArg + 1 < e.Args.Length)
        {
            try { WritePngIco(e.Args[iconArg + 1], new[] { 256, 128, 96, 64, 48, 40, 32, 24, 20, 16 }); }
            catch { }
            Shutdown();
            return;
        }

        // Used by install.ps1: macOS-style Windows Terminal + Command Prompt as default, then exit.
        if (e.Args.Any(a => a.Equals("--setup-terminal", StringComparison.OrdinalIgnoreCase)))
        {
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "pearui-terminal-setup.txt"), TerminalSetup.Apply()); } catch { }
            Shutdown();
            return;
        }

        // Used by the uninstaller: make sure the Windows taskbar is visible again, then exit.
        if (e.Args.Any(a => a.Equals("--restore-taskbar", StringComparison.OrdinalIgnoreCase)))
        {
            try { TaskbarController.RestoreIfCrashed(); } catch { }
            Shutdown();
            return;
        }

        // "info" command of PearUI Terminal: print the system summary and exit.
        if (e.Args.Any(a => a.Equals("--info", StringComparison.OrdinalIgnoreCase)))
        {
            try { SystemInfo.Print(); } catch { }
            Shutdown();
            return;
        }

        // Elevated helper: apply service changes chosen in Settings → Performance, then exit.
        int si = Array.FindIndex(e.Args, a => a.Equals("--services", StringComparison.OrdinalIgnoreCase));
        int di = Array.FindIndex(e.Args, a => a.Equals("--debloat", StringComparison.OrdinalIgnoreCase));
        if (si >= 0 || di >= 0)
        {
            if (si >= 0 && si + 1 < e.Args.Length) { try { OptionalServices.ApplyFromArgs(e.Args[si + 1]); } catch { } }
            if (di >= 0 && di + 1 < e.Args.Length) { try { Debloat.ApplyFromArgs(e.Args[di + 1]); } catch { } }
            Shutdown();
            return;
        }

        bool quitRequested = e.Args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(true, MutexName, out bool first);
        if (!first && e.Args.Any(a => a.Equals("--restarted", StringComparison.OrdinalIgnoreCase)))
        {
            // Relaunched by the previous copy, which is still shutting down: wait for its lock.
            try { first = _mutex.WaitOne(10000); } catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            // Another instance is running: forward the request and exit.
            try { EventWaitHandle.OpenExisting(quitRequested ? QuitEventName : ShowEventName).Set(); } catch { }
            Shutdown();
            return;
        }
        if (quitRequested) { Shutdown(); return; }

        // Get the shell up first while everything else is still loading at sign-in.
        try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.High; } catch { }

        _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ThreadPool.RegisterWaitForSingleObject(_quitEvent, (_, _) => Dispatcher.BeginInvoke(Quit), null, -1, false);
        ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.BeginInvoke(() => ShowSettings()), null, -1, false);

        DispatcherUnhandledException += (_, ex) => { Log(ex.Exception); ex.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => { Log(ex.ExceptionObject as Exception); Cleanup(); };
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log(ex.Exception); ex.SetObserved(); };
        SessionEnding += (_, _) => Cleanup();

        // Every start-up step runs on its own: one that fails is written to error.log (with its name) and the rest still run, so a
        // problem in one part can't leave PearUI running with no menu bar and no Dock.
        Guard("restore the taskbar", TaskbarController.RestoreIfCrashed);
        Guard("load settings", SettingsStore.Load);
        Guard("migrate icons", MacIcons.Migrate);
        Guard("language", Loc.Init);
        Guard("theme", ThemeManager.Initialize);
        Guard("efficiency mode", Efficiency.Start);   // before anything reads its polling intervals
        Guard("window tracker", () => WindowTracker.Instance.Start());
        Guard("app list", () =>
        {
            _ = AppCatalog.Instance.LoadAsync();
            AppCatalog.Instance.Loaded += () => Dispatcher.BeginInvoke(() => WindowTracker.Instance.Refresh());
            // Warm every icon in the background so the Dock, All Apps and search show them instantly.
            ShellIcons.Prefetch(SettingsStore.Current.PinnedApps.Select(p => AppCatalog.Instance.IconFor(p.Target)), ShellIcons.PixelsFor(SettingsStore.Current.DockMagnifiedSize * 1.25));
            AppCatalog.Instance.Loaded += () => ShellIcons.Prefetch(AppCatalog.Instance.Apps.Select(a => a.IconSource), ShellIcons.PixelsFor(96));
        });

        // With WhiteSur or Mixed icons, newly installed apps (and new matches) get their icon without opening Settings.
        AppCatalog.Instance.Loaded += async () =>
        {
            IconStyles.Rekey();
            ShellIcons.InvalidateAll();
            MacIcons.RaiseChanged();
            if (IconStyles.Global is not (IconStyles.WhiteSur or IconStyles.Mixed)) return;
            try { await WhiteSurIcons.BuildAllAsync(null); MacIcons.RaiseChanged(); } catch { }
        };
        _hotkeys = new HotkeyManager();
        Guard("glass check", () => _glassApplied = Backdrop.BlurAvailable);
        Guard("popups", CreatePopups);
        Guard("tray icon", CreateTray);
        Guard("hot corners", () =>
        {
            _hotCorners = new Shell.HotCorners { Interval = Efficiency.Interval(Poll.HotCorners) };
            Efficiency.Changed += () => { if (_hotCorners != null) _hotCorners.Interval = Efficiency.Interval(Poll.HotCorners); };
        });
        Guard("window fitter", () => _windowFitter = new WindowFitter());
        // Native Windows 11 Minimize/Maximize/Close buttons remain untouched on every window.
        Guard("window animations", WindowControls.WindowAnimator.Warm);
        Guard("window animation pictures", WindowControls.WindowAnimator.StartPriming);

        SettingsStore.Changed += () => Dispatcher.BeginInvoke(() => ApplySettings(false));
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(OnDisplaysChanged);
        // Transparency effects toggled in Windows (or by battery saver): rebuild surfaces in the right mode.
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(CheckGlassMode);
        ApplySettings(true);
        Guard("snowair", () =>
        {
            if (SettingsStore.Current.SnowAirEnabled && SettingsStore.Current.SnowAirAutoStart)
                _ = SnowAirBridge.EnsureRunningIfInstalledAsync(SettingsStore.Current.SnowAirExecutablePath);
        });
        Guard("universal file index", () =>
        {
            if (SettingsStore.Current.LauncherEnabled && SettingsStore.Current.LauncherSearchFiles)
                Launcher.UniversalFileIndex.Instance.Start();
        });
        Guard("stage manager", () => { if (SettingsStore.Current.StageManager) StageManager.StageManager.Instance.SetEnabled(true); });

        // First start: greet the user once the menu bar and Dock are up.
        if (!SettingsStore.Current.OnboardingDone)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
            t.Tick += (_, _) => { t.Stop(); if (!SettingsStore.Current.OnboardingDone) ShowOnboarding(); };
            t.Start();
        }

        Guard("update checks", StartUpdateChecks);
        Guard("memory trimmer", MemoryTrimmer.Start);

        // The High priority above is for sign-in only: once everything has loaded, go back to Normal, as Explorer runs.
        var settle = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(30) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal; } catch { }
        };
        settle.Start();

        // "PearUI.exe --terminal": also open the Terminal once everything is up.
        if (e.Args.Any(a => a.Equals("--terminal", StringComparison.OrdinalIgnoreCase)))
            Dispatcher.BeginInvoke(() => Launch.Terminal(), DispatcherPriority.ApplicationIdle);
    }

    private void CreatePopups()
    {
        _launcher?.Close();
        _controlCenter?.Close();
        _allApps?.Close();
        _launcher = new LauncherWindow();
        _controlCenter = new ControlCenterWindow();
        _allApps = new AllApps.AllAppsWindow();
        AppCatalog.Instance.Loaded += () => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(_allApps.Prewarm));
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(_allApps.Prewarm));
    }

    /// <summary>Glass windows and see-through fallback windows are different window types: recreate on change.</summary>
    private void CheckGlassMode()
    {
        bool glass = Backdrop.BlurAvailable;
        if (glass == _glassApplied || _quitting) return;
        _glassApplied = glass;
        ThemeManager.Apply();
        CreatePopups();
        RebuildMenuBars();
        RebuildDock();
        if (StageManager.StageManager.Instance.Enabled)
        {
            StageManager.StageManager.Instance.SetEnabled(false);
            StageManager.StageManager.Instance.SetEnabled(true);
        }
        if (SettingsStore.Current.ShelfEnabled)
        {
            Shell.ShelfWindow.Stop();
            Shell.ShelfWindow.Start();
        }
        Widgets.WidgetHost.Instance.Rebuild();
    }

    // ===================== settings =====================
    private void ApplySettings(bool initial)
    {
        var s = SettingsStore.Current;
        var a = _applied;
        bool changed(Func<AppSettings, object> f) => initial || !Equals(f(a), f(s));

        Guard("apply theme", ThemeManager.Apply);
        if (!initial && changed(x => x.UseBlur)) { CheckGlassMode(); a = Clone(s); }

        Guard("stage manager setting", () =>
        {
            if (changed(x => x.StageManager)) StageManager.StageManager.Instance.SetEnabled(s.StageManager);

        });
        Guard("notifications", () =>
        {
            // Notifications in PearUI's own look (Windows' own banners are turned off while this is on).
            if (changed(x => x.CustomNotifications))
            {
                if (s.CustomNotifications) { Core.NotificationService.Instance.Start(); MenuBar.NotificationBanners.Start(); }
                else { MenuBar.NotificationBanners.Stop(); Core.NotificationService.Instance.Stop(); }
            }

        });
        Guard("start menu key", () =>
        {
            if (changed(x => x.ReplaceStartMenu))
            {
                _startBlocker?.Dispose();
                // Always on: it also serves the user's own shortcuts. The flag only says whether the Windows key opens All Apps.
                _startBlocker = new Shell.StartMenuBlocker(s.ReplaceStartMenu);
            }
        });
        Guard("shortcuts", () =>
        {
            // Existing installs get the clipboard shortcut once (unless the key is already taken or they removed it later).
            if (!s.ClipboardShortcutAdded)
            {
                s.ClipboardShortcutAdded = true;
                s.Shortcuts ??= new();
                if (!s.Shortcuts.Any(b => b.Action == "clipboard" || string.Equals(b.Keys, "Win+Shift+V", StringComparison.OrdinalIgnoreCase)))
                    s.Shortcuts.Add(new Shell.ShortcutBinding { Keys = "Win+Shift+V", Action = "clipboard" });
                SettingsStore.Save(raiseEvent: false);
            }
            if (!s.ExplorerShortcutAdded)
            {
                s.ExplorerShortcutAdded = true;
                s.Shortcuts ??= new();
                if (!s.Shortcuts.Any(b => b.Action == "explorer" || string.Equals(b.Keys, "Win+E", StringComparison.OrdinalIgnoreCase)))
                    s.Shortcuts.Add(new Shell.ShortcutBinding { Keys = "Win+E", Action = "explorer" });
                SettingsStore.Save(raiseEvent: false);
            }
            Shell.Shortcuts.Reload();

        });
        Guard("start with Windows", () =>
        {
            if (changed(x => x.StartWithWindows)) StartupManager.Apply(s.StartWithWindows);

        });
        Guard("taskbar", () =>
        {
            if (changed(x => x.HideTaskbar))
            {
                if (s.HideTaskbar) TaskbarController.Hide(); else TaskbarController.Show();
            }

        });
        Guard("desktop right-click menu", () =>
        {
            if (changed(x => x.MacContextMenu))
            {
                if (s.MacContextMenu) Shell.MacContextMenu.Instance.Start(); else Shell.MacContextMenu.Instance.Stop();
            }

        });
        Guard("quick look", () =>
        {
            if (changed(x => x.QuickLook))
            {
                if (s.QuickLook) Shell.QuickLook.Instance.Start(); else Shell.QuickLook.Instance.Stop();
            }

        });
        Guard("shelf", () =>
        {
            // The Shelf reads the edge-tab setting when it starts, so either change restarts it (the saved list is kept).
            if (changed(x => x.ShelfEnabled) || changed(x => x.ShelfEdgeTab))
            {
                Shell.ShelfWindow.Stop();
                if (s.ShelfEnabled) Shell.ShelfWindow.Start();
            }

        });
        // Every time: the host compares the saved list with its windows itself (cheap when nothing changed), and also
        // follows the clock format and the language.
        Guard("widgets", Widgets.WidgetHost.Instance.Apply);

        Guard("app switcher", () =>
        {
            if (changed(x => x.MacAppSwitcher) || changed(x => x.ActivityMonitorForTaskManager))
            {
                // one keyboard hook serves both: Alt+Tab (the Mac switcher) and Ctrl+Shift+Esc (Activity Monitor)
                if (s.MacAppSwitcher || s.ActivityMonitorForTaskManager) Shell.AppSwitcher.Instance.Start(); else Shell.AppSwitcher.Instance.Stop();
            }

        });
        Guard("shake to find cursor", () =>
        {
            if (changed(x => x.ShakeToFindCursor))
            {
                if (s.ShakeToFindCursor) Shell.CursorFinder.Instance.Start(); else Shell.CursorFinder.Instance.Stop();
            }

        });
        if (changed(x => x.MenuBarEnabled) || changed(x => x.MenuBarAllDisplays) || changed(x => x.MenuBarAutoHide)) Guard("menu bar", RebuildMenuBars);

        if (changed(x => x.DockEnabled) || changed(x => x.DockIconSize) || changed(x => x.DockMagnification)
            || changed(x => x.DockMagnifiedSize) || changed(x => x.DockAutoHide) || changed(x => x.DockCornerRadius)
            || changed(x => x.DockPosition) || changed(x => x.DockFullEdge))
            Guard("dock", RebuildDock);
        else
            Guard("dock items", () => _dock?.RebuildItems()); // pins / running-apps / All Apps item

        Guard("hotkeys", () =>
        {
            if (changed(x => x.LauncherEnabled) || changed(x => x.LauncherHotkey)) RegisterLauncherHotkey();
            if (changed(x => x.AllAppsHotkey))
            {
                if (_allAppsHotkeyId != 0) _hotkeys.Unregister(_allAppsHotkeyId);
                _allAppsHotkeyId = 0;
                AllAppsHotkeyOk = _hotkeys.Register(s.AllAppsHotkey, ToggleAllApps, out _allAppsHotkeyId);
                if (!AllAppsHotkeyOk) _allAppsHotkeyId = 0;
            }

        });
        Guard("window buttons", () =>
        {
            // Keep native Windows 11 Minimize/Maximize/Close buttons untouched on every window.
            _trafficLights?.Close();
            _trafficLights = null;
        });

        Guard("openpixel", () =>
        {
            if (changed(x => x.OpenPixelEasySnapEnabled))
            {
                if (s.OpenPixelEasySnapEnabled) OpenPixel.EasySnapService.Instance.Start();
                else OpenPixel.EasySnapService.Instance.Stop();
            }

            if (changed(x => x.OpenPixelRadialConverterEnabled))
            {
                if (_radialHotkeyId != 0) { _hotkeys.Unregister(_radialHotkeyId); _radialHotkeyId = 0; }
                if (s.OpenPixelRadialConverterEnabled &&
                    !_hotkeys.Register("Alt+Q", OpenPixel.RadialFileConverter.ShowForExplorerOrPicker, out _radialHotkeyId))
                {
                    _radialHotkeyId = 0;
                }
            }

            if (changed(x => x.OpenPixelHubEnabled))
            {
                if (_colorPickerHotkeyId != 0) { _hotkeys.Unregister(_colorPickerHotkeyId); _colorPickerHotkeyId = 0; }
                if (_wallpaperHotkeyId != 0) { _hotkeys.Unregister(_wallpaperHotkeyId); _wallpaperHotkeyId = 0; }
                if (s.OpenPixelHubEnabled)
                {
                    if (!_hotkeys.Register("Ctrl+Alt+C", OpenPixel.ColorPickerOverlay.Pick, out _colorPickerHotkeyId))
                        _colorPickerHotkeyId = 0;
                    if (!_hotkeys.Register("Ctrl+Alt+W", OpenPixel.WallpaperPickerWindow.ShowOrFocus, out _wallpaperHotkeyId))
                        _wallpaperHotkeyId = 0;
                }
            }

            // The real OpenPixel Dynamic Island (top-centre pill) and its wellness reminders.
            bool wantIsland = s.DynamicIslandEnabled && s.OpenPixelHubEnabled;
            if (wantIsland && _island == null)
            {
                _island = new OpenPixel.DynamicIslandWindow();
                _island.Closed += (_, _) => _island = null;
                _island.Show();
            }
            else if (!wantIsland && _island != null)
            {
                var i = _island; _island = null;
                i.Close();
            }
            if (s.DynamicIslandEnabled && s.WellnessRemindersEnabled) OpenPixel.WellnessReminderService.Instance.Start();
            else OpenPixel.WellnessReminderService.Instance.Stop();
        });
        _applied = Clone(s);
    }

    private static AppSettings Clone(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s));

    // A game entering full screen changes the display mode, which would rebuild the menu bar and the Dock: new windows over the game, and it
    // minimises itself. So rebuilds wait until no game is in front.
    private bool _rebuildPending;
    private DispatcherTimer _rebuildRetry;

    private bool DeferWhileGameInFront()
    {
        if (!GameDetector.IsGameInFront()) return false;
        _rebuildPending = true;
        _rebuildRetry ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _rebuildRetry.Tick -= RetryRebuild;
        _rebuildRetry.Tick += RetryRebuild;
        _rebuildRetry.Start();
        return true;
    }

    private void RetryRebuild(object sender, EventArgs e)
    {
        if (GameDetector.IsGameInFront()) return;
        _rebuildRetry.Stop();
        if (!_rebuildPending) return;
        _rebuildPending = false;
        RebuildMenuBars();
        RebuildDock();
    }

    private void RebuildMenuBars()
    {
        if (DeferWhileGameInFront()) return;
        foreach (var m in _menuBars) m.Close();
        _menuBars.Clear();
        if (!SettingsStore.Current.MenuBarEnabled) return;

        var screens = SettingsStore.Current.MenuBarAllDisplays ? Forms.Screen.AllScreens : new[] { Forms.Screen.PrimaryScreen };
        foreach (var screen in screens)
        {
            var bar = new MenuBarWindow(screen);
            bar.Show();
            _menuBars.Add(bar);
        }
    }

    private void RebuildDock()
    {
        if (DeferWhileGameInFront()) return;
        _dock?.Close();
        _dock = null;
        if (!SettingsStore.Current.DockEnabled) return;
        _dock = new DockWindow(Forms.Screen.PrimaryScreen);
        _dock.ShowDock();
    }

    private void RegisterLauncherHotkey()
    {
        if (_launcherHotkeyId != 0) _hotkeys.Unregister(_launcherHotkeyId);
        _launcherHotkeyId = 0;
        LauncherHotkeyOk = true;
        if (!SettingsStore.Current.LauncherEnabled) return;
        LauncherHotkeyOk = _hotkeys.Register(SettingsStore.Current.LauncherHotkey, ToggleLauncher, out _launcherHotkeyId);
        if (!LauncherHotkeyOk) _launcherHotkeyId = 0;
    }

    private void OnDisplaysChanged()
    {
        _displayDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _displayDebounce.Stop();
        _displayDebounce.Tick -= DisplayTick;
        _displayDebounce.Tick += DisplayTick;
        _displayDebounce.Start();
    }

    private void DisplayTick(object sender, EventArgs e)
    {
        _displayDebounce.Stop();
        RebuildMenuBars();
        RebuildDock();
        Widgets.WidgetHost.Instance.Relayout();
    }

    // ===================== public API for windows =====================
    public void ToggleLauncher()
    {
        if (SettingsStore.Current.LauncherEnabled) _launcher.Toggle();
    }

    private MenuBar.ClipboardPopup _clipboardPopup;

    /// <summary>Opens the clipboard history at the mouse pointer (or closes it if it is already open).</summary>
    public void ToggleClipboardHistory()
    {
        if (!SettingsStore.Current.ClipboardHistory) return;
        if (_clipboardPopup != null) { _clipboardPopup.CloseMenu(); return; }
        Core.ClipboardHistory.Instance.Start();
        var popup = new MenuBar.ClipboardPopup(WindowTracker.Instance.ForegroundWindow);
        popup.PopupClosed += () => { if (_clipboardPopup == popup) _clipboardPopup = null; };
        _clipboardPopup = popup;
        var p = Forms.Cursor.Position;
        popup.ShowAt(p.X, p.Y);
    }

    /// <summary>Shows or hides the Shelf (only while it is turned on in Settings, Desktop and Stage).</summary>
    public void ToggleShelf()
    {
        if (!SettingsStore.Current.ShelfEnabled) return;
        Shell.ShelfWindow.Toggle();
    }

    /// <summary>Screen position and visible width (pixels) of a window's Dock icon; false when it has none.</summary>
    public bool TryGetDockIconCenter(IntPtr hwnd, out System.Windows.Point center, out double iconWidthPx)
    {
        center = default;
        iconWidthPx = 0;
        return _dock != null && _dock.TryGetIconCenter(hwnd, out center, out iconWidthPx);
    }

    /// <summary>A Dock window to place other topmost windows just below, so they never cover the Dock. Zero when the Dock is hidden.</summary>
    public IntPtr DockZAnchor() => _dock?.ZAnchor() ?? IntPtr.Zero;

    public bool ControlCenterOpen => _controlCenter?.IsVisible == true;

    public void ToggleControlCenter(Forms.Screen screen) => _controlCenter.Toggle(screen);

    public void ToggleAllApps() => _allApps.Toggle();

    // ===================== updates =====================
    private DispatcherTimer _updateTimer;
    private string _promptedVersion;

    /// <summary>Starts the background checks: shortly after start-up, then a few times a day.</summary>
    private void StartUpdateChecks()
    {
        if (PackageIdentity.IsPackaged) return;   // the Microsoft Store updates this copy
        Updater.CleanUp();
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            await CheckForUpdates(manual: false);
        };
        _updateTimer.Start();
    }

    /// <summary>
    /// Looks for a newer release and, if there is one, offers to install it. Automatic checks stay quiet when
    /// there is nothing new, when you skipped that version, or while a full-screen app is in front.
    /// Returns a short sentence describing the result.
    /// </summary>
    public async Task<string> CheckForUpdates(bool manual)
    {
        if (PackageIdentity.IsPackaged)
            return manual ? Loc.F("PearUI ({0}) is updated by the Microsoft Store.", Updater.Current.ToString(3)) : "";
        var s = SettingsStore.Current;
        if (!manual && !s.AutoCheckUpdates) return "";
        try
        {
            var release = await Updater.CheckAsync();
            s.LastUpdateCheck = DateTime.UtcNow;
            SettingsStore.Save(raiseEvent: false);
            if (release == null) return Loc.F("PearUI is up to date ({0}).", Updater.Current.ToString(3));

            if (!manual)
            {
                if (s.SkippedUpdate == release.Tag || _promptedVersion == release.Tag) return "";
                if (FullScreenGuard.IsFullScreenAppActive()) { if (_updateTimer != null) _updateTimer.Interval = TimeSpan.FromMinutes(10); return ""; }
            }
            _promptedVersion = release.Tag;
            Settings.UpdateWindow.ShowFor(release);
            return Loc.F("PearUI {0} is available.", release.Version.ToString(3));
        }
        catch
        {
            return manual ? "Couldn't reach GitHub. Check your internet connection and try again." : "";
        }
    }

    private Onboarding.OnboardingWindow _onboarding;

    /// <summary>The welcome tour (shown automatically on the first start; also from the pear menu).</summary>
    public void ShowOnboarding()
    {
        if (_onboarding != null) { _onboarding.Activate(); return; }
        _onboarding = new Onboarding.OnboardingWindow();
        _onboarding.Closed += (_, _) => _onboarding = null;
        _onboarding.Open();
    }

    private Shell.PowerMenuWindow _powerMenu;

    /// <summary>Opens the full-screen power menu, optionally with Restart, Shut Down or Log Out already counting down.</summary>
    public void ShowPowerMenu(Shell.PowerAction? preselect = null)
    {
        if (_powerMenu != null) { _powerMenu.Activate(); return; }
        _powerMenu = new Shell.PowerMenuWindow();
        _powerMenu.Closed += (_, _) => _powerMenu = null;
        _powerMenu.Open(preselect);
    }

    public bool AllAppsHotkeyOk { get; private set; } = true;

    /// <summary>Opens Settings (or brings it to the front). <paramref name="page"/> is a page tag such as "Desktop"; null keeps the current page.</summary>
    public void ShowSettings(string page = null)
    {
        if (_settings == null)
        {
            _settings = new SettingsWindow();
            _settings.Closed += (_, _) => _settings = null;
            _settings.Show();
        }
        if (page != null) _settings.ShowPage(page);
        if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
        _settings.Activate();
    }

    public bool IsPinned(RunningApp app) =>
        app != null && SettingsStore.Current.PinnedApps.Any(p => WindowTracker.Matches(p, app));

    public void PinApp(RunningApp app)
    {
        if (app == null) return;
        var pins = SettingsStore.Current.PinnedApps;
        var existing = pins.FirstOrDefault(p => WindowTracker.Matches(p, app));
        if (existing != null) pins.Remove(existing); // toggle
        else
        {
            pins.Add(new PinnedApp
            {
                Name = app.Name,
                Target = app.Aumid != null ? @"shell:AppsFolder\" + app.Aumid : app.ExePath,
                ExePath = app.ExePath,
            });
        }
        SettingsStore.Save();
        _settings?.ReloadPins();
    }

    public void Unpin(PinnedApp pin)
    {
        SettingsStore.Current.PinnedApps.Remove(pin);
        SettingsStore.Save();
        _settings?.ReloadPins();
    }

    // ===================== tray =====================
    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("Search…"), null, (_, _) => ToggleLauncher());
        menu.Items.Add(Loc.T("PearUI Settings…"), null, (_, _) => ShowSettings());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Loc.T("Quit PearUI"), null, (_, _) => Dispatcher.BeginInvoke(Quit));

        _tray = new Forms.NotifyIcon
        {
            Text = "PearUI",
            Icon = CreateTrayIcon(),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowSettings(); };
    }

    /// <summary>
    /// Writes a multi-size .ico with PNG-compressed, fully transparent images.
    /// (System.Drawing.Icon.Save drops the alpha channel and gives a black box.)
    /// </summary>
    private static void WritePngIco(string path, int[] sizes)
    {
        var images = sizes.Select(s =>
        {
            using var bmp = Shell.PearLogo.CreateColorBitmap(s);
            using var ms = new MemoryStream();
            bmp.Save(ms, Drawing.Imaging.ImageFormat.Png);
            return (Size: s, Data: ms.ToArray());
        }).ToList();

        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write((short)0); w.Write((short)1); w.Write((short)images.Count); // ICONDIR
        int offset = 6 + 16 * images.Count;
        foreach (var (size, data) in images)                                   // ICONDIRENTRY
        {
            w.Write((byte)(size >= 256 ? 0 : size)); w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(data.Length); w.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in images) w.Write(data);
    }

    private static Drawing.Icon CreateTrayIcon() => Shell.PearLogo.CreateIcon(32);

    // ===================== shutdown =====================
    /// <summary>Quits and starts PearUI again a moment later.</summary>
    public void Restart()
    {
        try
        {
            string exe = Environment.ProcessPath;
            // Started through the .NET host (dotnet PearUI.dll): start it the same way.
            string args = System.IO.Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? "\"" + typeof(App).Assembly.Location + "\" " : "";
            // The new copy starts right away and waits for this one to let go of the single-instance lock (--restarted).
            var psi = new System.Diagnostics.ProcessStartInfo(exe, args + "--restarted")
            { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
            System.Diagnostics.Process.Start(psi);
        }
        catch { return; }   // could not set up the restart: stay running
        Quit();
    }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        Cleanup();
        Shutdown();
    }

    private void Cleanup()
    {
        try { Core.ClipboardHistory.Instance.SaveNow(); } catch { }
        try { Shell.ShelfWindow.Stop(); } catch { }        // saves shelf.json
        try { Widgets.WidgetHost.Instance.Stop(); } catch { }
        try { Shell.CursorFinder.Instance.Stop(); } catch { }
        try { Shell.QuickLook.Instance.Stop(); } catch { }
        try { Shell.AppSwitcher.Instance.Stop(); } catch { }   // Alt+Tab is Windows' own again
        try { MenuBar.NotificationBanners.Stop(); Core.NotificationService.RestoreBanners(); } catch { }   // Windows' banners come back
        try { Shell.MacContextMenu.Instance.Stop(); } catch { }
        try { TaskbarController.Show(); } catch { }
        try { _hotCorners?.Dispose(); } catch { }
        try { _windowFitter?.Dispose(); } catch { }
        try { _startBlocker?.Dispose(); } catch { } // Windows key opens Start again
        try { _hookInjector?.Dispose(); } catch { } // takes the in-app buttons out of every app
        try { _captionHider?.Dispose(); } catch { } // gives every app its Windows buttons back
        try { OpenPixel.EasySnapService.Instance.Dispose(); } catch { }
        try { OpenPixel.WellnessReminderService.Instance.Stop(); } catch { }
        try { _island?.Close(); _island = null; } catch { }
        try
        {
            if (_radialHotkeyId != 0) { _hotkeys?.Unregister(_radialHotkeyId); _radialHotkeyId = 0; }
            if (_colorPickerHotkeyId != 0) { _hotkeys?.Unregister(_colorPickerHotkeyId); _colorPickerHotkeyId = 0; }
            if (_wallpaperHotkeyId != 0) { _hotkeys?.Unregister(_wallpaperHotkeyId); _wallpaperHotkeyId = 0; }
        }
        catch { }
        try
        {
            // Hand back windows Stage Manager tucked away (keeps the saved preference).
            if (StageManager.StageManager.Instance.Enabled)
            {
                StageManager.StageManager.Instance.SetEnabled(false);
                SettingsStore.Current.StageManager = true;
                SettingsStore.Save(raiseEvent: false);
            }
        }
        catch { }
        try
        {
            foreach (var m in _menuBars) m.Close(); // unregisters the AppBars, releasing reserved screen space
            _menuBars.Clear();
            _dock?.Close();
            _trafficLights?.Close();
        }
        catch { }
        try { _hotkeys?.Dispose(); } catch { }
        try { WindowTracker.Instance.Dispose(); } catch { }
        try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; } } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }

    /// <summary>Runs one step; if it throws, the failure is logged with the step's name and the caller carries on.</summary>
    private static void Guard(string step, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log(new InvalidOperationException("Start-up step failed: " + step, ex)); }
    }

    private static void Log(Exception ex)
    {
        if (ex == null) return;
        try
        {
            Directory.CreateDirectory(SettingsStore.Folder);
            File.AppendAllText(Path.Combine(SettingsStore.Folder, "error.log"), $"[{DateTime.Now:O}] {ex}\n\n");
        }
        catch { }
    }
}
