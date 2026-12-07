using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PearUI.Core;
using PearUI.Native;
using PearUI.Shell;
using PearUI.Themes;
using Forms = System.Windows.Forms;
using K = PearUI.Shell.Keys;

namespace PearUI.MenuBar;

/// <summary>The top menu bar (one per display).</summary>
public partial class MenuBarWindow : OverlayWindow
{
    public const double BarHeight = 28;

    private readonly Forms.Screen _screen;
    private AppBar _appBar;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _statusTimer;
    private GlassMenu _openMenu;
    private Button _openButton;
    private IntPtr _menuTarget;
    private readonly List<Button> _titleButtons = new();

    public Forms.Screen Screen => _screen;

    public MenuBarWindow(Forms.Screen screen) : base(SurfaceKind.Bar, noActivate: true)
    {
        _screen = screen;
        InitializeComponent();
        Height = BarHeight;
        LogoPath.Data = PearLogo.CreateGeometry();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statusTimer.Tick += (_, _) => UpdateStatus();
        // Checked several times a second, whether or not auto-hide is on: a bar left over a game for a moment makes it give up full screen.
        _fullScreenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _fullScreenTimer.Tick += (_, _) => QuickFullScreenCheck();
        _fullScreenTimer.Start();
        GameDetector.AboutToActivate += OnGameAboutToActivate;

        BuildMenuTitles();
        InitStatusItems();
        InitTitleBarDrag();
        LogoButton.MouseEnter += Title_MouseEnter;
        AppNameButton.MouseEnter += Title_MouseEnter;
        SizeChanged += (_, _) => { FitIsland(); FitMedia(); PlaceClock(SettingsStore.Current); };
        IslandHost.SizeChanged += (_, _) => PlaceClock(SettingsStore.Current);
        RightPanel.SizeChanged += (_, _) => { PlaceIsland(); PlaceClock(SettingsStore.Current); };
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private Win32.RECT MonitorRect => new(_screen.Bounds.Left, _screen.Bounds.Top, _screen.Bounds.Right, _screen.Bounds.Bottom);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _appBar = new AppBar(this, Win32.ABE_TOP, () => MonitorRect,
            () => (int)Math.Ceiling(BarHeight * Win32.GetScaleForScreen(_screen)));
        _appBar.FullScreenChanged += _ => CheckFullScreen();
        if (SettingsStore.Current.MenuBarAutoHide)
        {
            // Auto-hide: don't reserve screen space, and place the window through the slide position below.
            _appBar.ReserveSpace = false;
            _appBar.PositionWindow = rc => Win32.SetWindowPos(Handle, Win32.HWND_TOPMOST, rc.Left,
                rc.Top - (int)Math.Round(rc.Height * (1 - _slide)), rc.Width, rc.Height, Win32.SWP_NOACTIVATE);
            _slide = 1;
            _edgeTimer.Tick += (_, _) => EdgeTick();
            _edgeTimer.Start();
        }
        _appBar.Attach();
        ClipboardHistory.Instance.Start();

        WindowTracker.Instance.ForegroundChanged += OnForegroundChanged;
        WindowTracker.Instance.ForegroundChanged += ReassertOnTop;
        OnForegroundChanged();
        UpdateClock();
        UpdateStatus();
        _clockTimer.Start();
        _statusTimer.Interval = Efficiency.Interval(Poll.MenuBarStatus);
        _statusTimer.Start();
        Efficiency.Changed += OnEfficiencyChanged;
        SystemStatus.MediaChanged += OnMediaChanged;
        _ = SystemStatus.InitMediaAsync();
        BackgroundAppService.Instance.Changed += OnBackgroundChanged;
        BackgroundAppService.PinsChanged += RebuildPinnedApps;
        BackgroundAppService.Instance.Start();
    }

    private void OnEfficiencyChanged() => _statusTimer.Interval = Efficiency.Interval(Poll.MenuBarStatus);

    private void OnClosed(object sender, EventArgs e)
    {
        Efficiency.Changed -= OnEfficiencyChanged;
        WindowTracker.Instance.ForegroundChanged -= OnForegroundChanged;
        WindowTracker.Instance.ForegroundChanged -= ReassertOnTop;
        _clockTimer.Stop();
        _statusTimer.Stop();
        _fullScreenTimer.Stop();
        _inputTimer.Stop();
        _mediaVizTimer?.Stop();
        try { _barLyricsCts?.Cancel(); _barLyricsCts?.Dispose(); } catch { }
        _barLyricsCts = null;
        GameDetector.AboutToActivate -= OnGameAboutToActivate;
        _edgeTimer.Stop();
        CompositionTarget.Rendering -= OnSlideFrame;
        SystemStatus.MediaChanged -= OnMediaChanged;
        BackgroundAppService.Instance.Changed -= OnBackgroundChanged;
        BackgroundAppService.PinsChanged -= RebuildPinnedApps;
        DisposeSnowAirItems();
        DisposeGlintWidgets();
        DisposeIsland();
        ItemsChanged -= ApplyItemLayout;
        _appBar?.Dispose();
    }

    /// <summary>
    /// "Show desktop" (Win+D) and similar make Windows treat the desktop as a full-screen window and push app bars to the
    /// bottom of the stacking order, which hides the bar behind the wallpaper. Put it back on top (a few times, because
    /// Windows does this a moment after the notification).
    /// </summary>
    private void ReassertOnTop()
    {
        foreach (int delay in new[] { 0, 80, 300, 800 })
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, delay)) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                if (!IsVisible || _autoHidden) return;
                Win32.SetWindowPos(Handle, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
                PearUI.OpenPixel.IslandExpandedWindow.Raise();   // the expanded island sits over the bar
            };
            t.Start();
        }
    }

    private void CheckFullScreen()
    {
        ReassertOnTop();
        QuickFullScreenCheck();
    }

    // ===================== auto-hide =====================
    private readonly DispatcherTimer _edgeTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private double _slide = 1;            // 1 = fully shown, 0 = fully tucked above the screen
    private bool _autoHidden;             // true while hidden by auto-hide
    private DateTime _lastNeeded = DateTime.Now, _edgeSince = DateTime.MaxValue;
    private double _slideFrom, _slideTo;
    private DateTime _slideStart;
    private bool _sliding;

    private readonly DispatcherTimer _fullScreenTimer;

    private void OnGameAboutToActivate()
    {
        _lastFullScreen = DateTime.Now;   // stays released until the game is up (or never came)
        _appBar?.Suspend();
    }

    /// <summary>Hides the bar while a game or full-screen app is in front, and brings it back after a calm moment.</summary>
    private DateTime _lastFullScreen = DateTime.MinValue;

    private void QuickFullScreenCheck()
    {
        bool full = WindowTracker.Instance.IsFullScreenOn(MonitorRect);
        if (full)
        {
            _lastFullScreen = DateTime.Now;
            _appBar?.Suspend();   // the game gets the whole display
            if (IsVisible) Hide();
            return;
        }

        // Return only after the game has been gone a moment: focus flickers around game launches and switches.
        if ((DateTime.Now - _lastFullScreen).TotalMilliseconds <= 700) return;
        _appBar?.Resume();
        if (!IsVisible && !_autoHidden) { Show(); _appBar?.UpdatePosition(); }
    }

    private void EdgeTick()
    {
        var mon = _screen.Bounds;
        Win32.GetCursorPos(out var p);
        bool onScreen = p.X >= mon.Left && p.X < mon.Right && p.Y >= mon.Top && p.Y < mon.Bottom;
        int barPx = (int)Math.Ceiling(BarHeight * Win32.GetScaleForScreen(_screen));
        bool atEdge = onScreen && p.Y <= mon.Top + 1;
        bool overBar = onScreen && p.Y < mon.Top + barPx + 4;
        bool busy = _openMenu != null || _popup != null || App.Instance.ControlCenterOpen || Mouse.LeftButton == MouseButtonState.Pressed;

        if (_autoHidden)
        {
            // Staying at the top edge brings it back. The delay and the ignored corners are set in Settings → Menu Bar.
            var s = SettingsStore.Current;
            int cornerPx = (int)Math.Ceiling(s.MenuBarCornerIgnoreWidth * Win32.GetScaleForScreen(_screen));
            bool inIgnoredCorner = p.X < mon.Left + cornerPx || p.X >= mon.Right - cornerPx;
            if (atEdge && !inIgnoredCorner) { if (_edgeSince == DateTime.MaxValue) _edgeSince = DateTime.Now; }
            else _edgeSince = DateTime.MaxValue;
            if (_edgeSince != DateTime.MaxValue && (DateTime.Now - _edgeSince).TotalMilliseconds >= s.MenuBarRevealDelayMs && !GameFullScreen())
                SetAutoHidden(false);
        }
        else
        {
            if (overBar || busy) _lastNeeded = DateTime.Now;
            else if ((DateTime.Now - _lastNeeded).TotalMilliseconds > 700) SetAutoHidden(true);
        }
    }

    /// <summary>
    /// With the menu bar not reserving space, a maximized app covers the whole monitor, which the usual full-screen
    /// check would mistake for a game. Only a frameless window the size of the monitor counts here.
    /// </summary>
    private bool GameFullScreen()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == Win32.GetShellWindow()) return false;
        Win32.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;   // PearUI's own screens (All Apps covers the whole monitor) are not a game
        long style = Win32.GetWindowLongPtr(fg, Win32.GWL_STYLE).ToInt64();
        if (((style & 0x00C00000L) != 0 || (style & 0x00040000L) != 0) && !GameDetector.IsGameProcess(fg)) return false; // title bar or resize frame = a normal window, unless it is a game
        Win32.GetWindowRect(fg, out var r);
        var m = MonitorRect;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    private void SetAutoHidden(bool hide)
    {
        if (_autoHidden == hide) return;
        _autoHidden = hide;
        _edgeSince = DateTime.MaxValue;
        _lastNeeded = DateTime.Now;
        if (!hide && !IsVisible) Show();
        _slideFrom = _slide;
        _slideTo = hide ? 0 : 1;
        _slideStart = DateTime.Now;
        if (!_sliding) { _sliding = true; CompositionTarget.Rendering += OnSlideFrame; }
    }

    private void OnSlideFrame(object sender, EventArgs e)
    {
        double ms = _slideTo == 0 ? 260 : 200;
        double t = Math.Clamp((DateTime.Now - _slideStart).TotalMilliseconds / ms, 0, 1);
        double eased = _slideTo == 0 ? t * t * t : 1 - Math.Pow(1 - t, 3); // ease in to hide, ease out to show
        _slide = _slideFrom + (_slideTo - _slideFrom) * eased;
        _appBar?.UpdatePosition();
        if (t >= 1)
        {
            _sliding = false;
            CompositionTarget.Rendering -= OnSlideFrame;
            if (_autoHidden) Hide(); // fully tucked away: nothing left to catch clicks at the top edge
        }
    }

    // ===================== foreground app =====================
    private void OnForegroundChanged()
    {
        var app = WindowTracker.Instance.ForegroundApp;
        AppNameText.Text = app?.Name ?? Loc.T("Desktop");
        if (InputButton.Visibility == Visibility.Visible) { InputSource.SnapshotTsf(forceRefresh: true); RefreshInputSource(); }
        MenuTitles.Visibility = app != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateMenuProfile(app);   // a browser, File Explorer or VS Code get menus that suit them
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitMedia));
    }

    // ===================== clock & status =====================
    private string _clockTemplate;
    private string _widestDigit;

    private void UpdateClock()
    {
        var s = SettingsStore.Current;
        var now = DateTime.Now;
        ClockText.Text = FormatClock(s, now, reserveWidth: false);
        ReserveClockWidth(s, now);
        PlaceClock(s);
    }

    private static string FormatClock(AppSettings settings, DateTime now, bool reserveWidth)
    {
        var culture = CultureInfo.CurrentCulture;
        string custom = settings.ClockFormat?.Trim();
        if (!string.IsNullOrEmpty(custom))
        {
            try { return now.ToString(custom.Length == 1 ? "%" + custom : custom, culture); }
            catch (FormatException) { }   // an invalid format falls back to the options below
        }
        string hourFormat = settings.Clock24Hour ? "HH" : reserveWidth ? "hh" : "h";
        string minuteFormat = settings.ClockShowSeconds ? ":mm:ss" : ":mm";
        string designatorFormat = settings.Clock24Hour ? "" : " tt";
        string time = now.ToString(hourFormat + minuteFormat + designatorFormat, culture);

        // Give the time a left-to-right context so a Hebrew date cannot separate the digits from AM/PM.
        if (culture.TextInfo.IsRightToLeft) time = "\u200E" + time;
        if (!settings.ClockShowDate) return time;

        string date = now.ToString(reserveWidth ? "ddd dd MMM" : "ddd d MMM", culture);
        return date + "   " + time;
    }

    /// <summary>The clock's width in the middle of the bar (its text plus 6 DIPs of padding each side), used in both
    /// places so the fit check gives the same answer before and after the clock moves.</summary>
    private double CenteredClockWidth => ClockText.ActualWidth + 12;

    /// <summary>
    /// With ClockCentered on, the clock sits in the middle of the bar (as in elementary OS) while the status items leave
    /// it room, and the app menus are clipped a gap before it. Otherwise, or while the items don't leave room, it stays
    /// at the right end. Runs with every tick and on resize, and moves the clock only when its place changes.
    /// </summary>
    private void PlaceClock(AppSettings s)
    {
        bool inCenter = CenterHost.Child == ClockButton;
        double clock = CenteredClockWidth;
        double right = RightPanel.ActualWidth + RightPanel.Margin.Left + RightPanel.Margin.Right;
        if (!inCenter) right -= ClockButton.ActualWidth + ClockButton.Margin.Left + ClockButton.Margin.Right;
        bool center = ClockWantsCenter && ClockText.ActualWidth > 0 && ClockPlacement.FitsCentered(ActualWidth, right, clock);

        if (center != inCenter)
        {
            if (center) { RightPanel.Children.Remove(ClockButton); CenterHost.Child = ClockButton; }
            else { CenterHost.Child = null; RightPanel.Children.Add(ClockButton); }
            ClockButton.Padding = center ? new Thickness(6, 0, 6, 0) : new Thickness(0, 0, 6, 0);
            ClockButton.Margin = center ? new Thickness(0, 3, 0, 3) : new Thickness(0, 3, 1, 3);
            ClockText.TextAlignment = center ? TextAlignment.Center : TextAlignment.Right;
        }

        double limit = center ? ClockPlacement.LeftLimit(ActualWidth, clock, LeftPanel.Margin.Left) : double.PositiveInfinity;
        limit = Math.Min(limit, IslandLeftLimit());   // the app menus stop short of the island
        if (LeftPanel.MaxWidth != limit)
        {
            LeftPanel.MaxWidth = limit;
            // a capped panel left on Stretch would sit centred in its column
            LeftPanel.HorizontalAlignment = double.IsPositiveInfinity(limit) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        }
    }

    /// <summary>
    /// Digits differ in width, so a ticking clock would nudge every item to its left on each change. Reserve the
    /// width of the widest possible reading (two-digit day and hour, widest digit everywhere) and right-align the text.
    /// </summary>
    private void ReserveClockWidth(AppSettings s, DateTime now)
    {
        string text = FormatClock(s, now, reserveWidth: true);

        _widestDigit ??= WidestDigit();
        string template = System.Text.RegularExpressions.Regex.Replace(text, "[0-9]", _widestDigit);
        if (template == _clockTemplate) return;
        _clockTemplate = template;

        var ft = new FormattedText(template, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(ClockText.FontFamily, ClockText.FontStyle, ClockText.FontWeight, ClockText.FontStretch),
            ClockText.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        ClockText.MinWidth = Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + 1;
    }

    private string WidestDigit()
    {
        string best = "0";
        double bestWidth = 0;
        for (char c = '0'; c <= '9'; c++)
        {
            var ft = new FormattedText(new string(c, 8), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(ClockText.FontFamily, ClockText.FontStyle, ClockText.FontWeight, ClockText.FontStretch),
                ClockText.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            if (ft.WidthIncludingTrailingWhitespace > bestWidth) { bestWidth = ft.WidthIncludingTrailingWhitespace; best = c.ToString(); }
        }
        return best;
    }

    private async void UpdateStatus()
    {
        var s = SettingsStore.Current;
        ClipboardButton.Visibility = s.ClipboardHistory ? Visibility.Visible : Visibility.Collapsed;
        RefreshIsland();
        UpdateExternalItems();
        UpdateSnowAirItems();
        UpdateGlintWidgets();

        // More items: notifications, disks, brightness, and the microphone and camera while they are in use.
        NotificationsButton.Visibility = s.MenuBarShowNotifications ? Visibility.Visible : Visibility.Collapsed;
        NotificationsGlyph.Text = SystemStatus.GetDoNotDisturb() ? "\uE7ED" : "\uEA8F";   // a bell, crossed out while Do Not Disturb is on
        DisksButton.Visibility = s.MenuBarShowDisks ? Visibility.Visible : Visibility.Collapsed;
        InputButton.Visibility = s.MenuBarShowInputSource ? Visibility.Visible : Visibility.Collapsed;
        if (s.MenuBarShowInputSource) { if (!_inputTimer.IsEnabled) { _inputTimer.Start(); RefreshInputSource(); } }
        else _inputTimer.Stop();
        if (_brightnessSupported == null) _brightnessSupported = await Task.Run(() => SystemStatus.GetBrightness() != null);
        BrightnessButton.Visibility = s.MenuBarShowBrightness && _brightnessSupported == true ? Visibility.Visible : Visibility.Collapsed;
        UpdatePrivacy(s);

        // Battery
        var bat = SystemStatus.GetBattery();
        BatteryButton.Visibility = bat.HasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (bat.HasBattery)
        {
            int idx = Math.Clamp(bat.Percent / 10, 0, 10);
            BatteryGlyph.Text = ((char)((bat.Charging || bat.PluggedIn ? 0xEBAB : 0xEBA0) + idx)).ToString();
            BatteryPercent.Text = s.ShowBatteryPercent ? bat.Percent + "%" : "";
            BatteryPercent.Visibility = s.ShowBatteryPercent ? Visibility.Visible : Visibility.Collapsed;
            BatteryButton.ToolTip = $"Battery {bat.Percent}%" + (bat.Charging ? " (charging)" : bat.PluggedIn ? " (plugged in)" : "");
        }

        // Network
        var net = SystemStatus.GetNetworkCached();
        WifiGlyph.Text = net.Connected && !net.IsWifi ? "" : "";
        WifiGlyph.Opacity = net.Connected ? 1 : 0.35;
        WifiButton.ToolTip = net.Connected ? (net.Name ?? "Connected") : "Not connected";

        // Bluetooth (only shown while the radio is on)
        BluetoothButton.Visibility = await SystemStatus.GetRadioStateAsync(Windows.Devices.Radios.RadioKind.Bluetooth) == true
            ? Visibility.Visible : Visibility.Collapsed;

        // Volume
        var (v, mute) = AudioVolume.GetVolumeAndMute();
        if (v < 0) { await Task.Delay(150); (v, mute) = AudioVolume.GetVolumeAndMute(); }   // Windows briefly has no answer while it reshuffles audio devices: ask again
        // Once the sound item has shown, it stays: while Windows has no answer (headphones connecting, devices switching) it keeps its last look.
        // It is only hidden on a PC that has never had a sound device.
        if (v >= 0) { _volumeSeen = true; VolumeButton.Visibility = Visibility.Visible; }
        else if (!_volumeSeen) VolumeButton.Visibility = Visibility.Collapsed;
        if (v >= 0) VolumeGlyph.Text = mute ? "" : v <= 0.001 ? "" : v < 0.34 ? "" : v < 0.67 ? "" : "";
        if (v >= 0) VolumeButton.ToolTip = mute ? "Muted" : $"Volume {(int)Math.Round(v * 100)}%";

        await UpdateMediaAsync();
        UpdateOverflowButton();
    }

    /// <summary>
    /// The song's name is only shown while there is room for it. When the app menus on the left and the items on the right
    /// would run into each other, only the play or pause icon is left.
    /// </summary>
    private void FitMedia()
    {
        try
        {
            if (MediaButton.Visibility != Visibility.Visible || ActualWidth <= 0) return;
            bool hasText = !string.IsNullOrEmpty(MediaText.Text);
            if (!hasText)
            {
                MediaText.Visibility = Visibility.Collapsed;
                MediaGlyph.Margin = new Thickness(0);
                MediaArtBox.Margin = MediaViz.Visibility == Visibility.Visible ? new Thickness(0, 0, 6, 0) : new Thickness(0);
                return;
            }

            MediaText.Visibility = Visibility.Visible;   // measure with the name in place
            var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
            LeftPanel.Measure(inf);
            RightPanel.Measure(inf);
            bool crowded;
            if (ClockWantsCenter)
            {
                // the song's name gives way first, so the clock can stay in the middle
                double right = RightPanel.DesiredSize.Width;
                if (RightPanel.Children.Contains(ClockButton)) right -= ClockButton.DesiredSize.Width;
                crowded = !ClockPlacement.FitsCentered(ActualWidth, right, CenteredClockWidth);
            }
            else crowded = LeftPanel.DesiredSize.Width + RightPanel.DesiredSize.Width + 40 > ActualWidth;
            MediaText.Visibility = crowded ? Visibility.Collapsed : Visibility.Visible;
            MediaGlyph.Margin = crowded ? new Thickness(0) : new Thickness(0, 0, 5, 0);
            MediaArtBox.Margin = crowded && MediaViz.Visibility != Visibility.Visible ? new Thickness(0) : new Thickness(0, 0, 6, 0);
        }
        catch { }
    }

    private bool? _brightnessSupported;
    private bool _volumeSeen;

    private DispatcherTimer _mediaVizTimer;
    private double _vizPhase;
    private double _vizSmoothedPeak;
    private OpenPixel.RichMediaState _lastMediaState;
    private IReadOnlyList<OpenPixel.LyricLine> _barLyrics = Array.Empty<OpenPixel.LyricLine>();
    private string _barLyricsTrackKey = "";
    private CancellationTokenSource _barLyricsCts;

    /// <summary>The microphone shows orange while an app records (and stays while it is muted), the camera green while one uses it.</summary>
    private void UpdatePrivacy(AppSettings s)
    {
        if (!s.MenuBarShowPrivacy) { MicButton.Visibility = CameraButton.Visibility = Visibility.Collapsed; return; }
        var orange = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
        var green = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));

        var mic = PrivacyUsage.InUse("microphone");
        bool muted = AudioVolume.GetMicMute() || PrivacyUsage.AccessOff("microphone");
        MicButton.Visibility = Visibility.Visible;   // always there, so the mute switch can be reached
        if (mic.Count > 0) MicGlyph.Foreground = orange; else MicGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        MicGlyph.Text = muted ? "\uF781" : "\uE720";   // a slashed microphone while muted
        MicGlyph.Opacity = 1;
        MicButton.ToolTip = (muted ? "Microphone muted" : "Microphone") + (mic.Count > 0 ? " · in use by " + string.Join(", ", mic) : "");

        var cam = PrivacyUsage.InUse("webcam");
        bool camOff = PrivacyUsage.AccessOff("webcam");
        CameraButton.Visibility = Visibility.Visible;
        if (cam.Count > 0) CameraGlyph.Foreground = green; else CameraGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        CameraSlash.Visibility = camOff ? Visibility.Visible : Visibility.Collapsed;
        CameraGlyph.Opacity = 1;
        CameraButton.ToolTip = (camOff ? "Camera off for all apps" : "Camera") + (cam.Count > 0 ? " · in use by " + string.Join(", ", cam) : "");
    }

    /// <summary>OpenPixel Hub dynamic pill: now-playing metadata, mini art, synced lyrics, and 4-bar audio visualizer.</summary>
    private async Task UpdateMediaAsync()
    {
        if (!SettingsStore.Current.OpenPixelHubEnabled || _island != null)
        {
            // The Dynamic Island (the notch in this bar) replaces this button while this bar hosts it.
            MediaButton.Visibility = Visibility.Collapsed;
            _mediaVizTimer?.Stop();
            FitMedia();
            return;
        }

        MediaButton.Visibility = Visibility.Visible;
        var state = await OpenPixel.OpenPixelMediaService.Instance.GetStateAsync();
        _lastMediaState = state;

        if (state != null && state.HasSession)
        {
            MediaArt.Source = state.AlbumArt;
            MediaArtBox.Visibility = state.AlbumArt != null ? Visibility.Visible : Visibility.Collapsed;
            MediaGlyph.Text = state.IsPlaying ? "\uE769" : "\uE768";
            MediaGlyph.Visibility = state.AlbumArt == null ? Visibility.Visible : Visibility.Collapsed;

            if (SettingsStore.Current.OpenPixelLyricsEnabled && state.IsPlaying)
            {
                if (!string.Equals(_barLyricsTrackKey, state.TrackKey, StringComparison.Ordinal))
                {
                    _barLyricsTrackKey = state.TrackKey ?? "";
                    _barLyrics = Array.Empty<OpenPixel.LyricLine>();
                    _ = FetchBarLyricsAsync(state);
                }
            }

            UpdateBarMediaText(state);

            if (state.IsPlaying)
                _ = OpenPixel.OpenPixelMediaService.Instance.CheckAutoLoopAsync(state);

            if (state.IsPlaying && SettingsStore.Current.OpenPixelVisualizerEnabled)
            {
                var barBrush = new SolidColorBrush(BoostColorForBar(state.DominantColor));
                barBrush.Freeze();
                MediaViz0.Background = barBrush;
                MediaViz1.Background = barBrush;
                MediaViz2.Background = barBrush;
                MediaViz3.Background = barBrush;
                MediaViz.Visibility = Visibility.Visible;
                StartMediaVizTimer();
            }
            else
            {
                MediaViz.Visibility = Visibility.Collapsed;
                _mediaVizTimer?.Stop();
            }

            string trackLabel = string.IsNullOrWhiteSpace(state.Artist)
                ? state.Title
                : $"{state.Title} — {state.Artist}";
            MediaButton.ToolTip = string.IsNullOrWhiteSpace(trackLabel)
                ? "OpenPixel Hub — Media, Lyrics, Mixer, Terminal, AI & Tools"
                : $"{trackLabel}\nOpenPixel Hub";
        }
        else
        {
            _barLyricsTrackKey = "";
            _barLyrics = Array.Empty<OpenPixel.LyricLine>();
            try { _barLyricsCts?.Cancel(); } catch { }
            MediaArt.Source = null;
            MediaArtBox.Visibility = Visibility.Collapsed;
            MediaViz.Visibility = Visibility.Collapsed;
            _mediaVizTimer?.Stop();
            MediaGlyph.Text = "\uE8D6";
            MediaGlyph.Visibility = Visibility.Visible;
            MediaText.Text = "";
            MediaButton.ToolTip = "OpenPixel Hub";
        }

        FitMedia();
    }

    private async Task FetchBarLyricsAsync(OpenPixel.RichMediaState state)
    {
        try { _barLyricsCts?.Cancel(); _barLyricsCts?.Dispose(); } catch { }
        _barLyricsCts = new CancellationTokenSource();
        var ct = _barLyricsCts.Token;
        string key = state.TrackKey ?? "";

        try
        {
            var lines = await OpenPixel.OpenPixelMediaService.Instance.GetLyricsAsync(state, ct);
            if (ct.IsCancellationRequested || !string.Equals(_barLyricsTrackKey, key, StringComparison.Ordinal))
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (!string.Equals(_barLyricsTrackKey, key, StringComparison.Ordinal)) return;
                _barLyrics = lines ?? Array.Empty<OpenPixel.LyricLine>();
                if (_lastMediaState != null && _lastMediaState.HasSession)
                {
                    UpdateBarMediaText(_lastMediaState);
                    FitMedia();
                }
            });
        }
        catch { }
    }

    private void UpdateBarMediaText(OpenPixel.RichMediaState state)
    {
        if (state == null || !state.HasSession)
        {
            MediaText.Text = "";
            return;
        }

        if (SettingsStore.Current.OpenPixelLyricsEnabled && state.IsPlaying && _barLyrics.Count > 0)
        {
            double livePosSec = state.Position.TotalSeconds;
            if (state.TimelineUpdatedAt > DateTimeOffset.MinValue)
            {
                double elapsed = (DateTimeOffset.UtcNow - state.TimelineUpdatedAt).TotalSeconds;
                if (elapsed > 0 && elapsed < 21600) livePosSec += elapsed;
            }
            int idx = OpenPixel.OpenPixelMediaService.GetActiveLyricIndex(_barLyrics, livePosSec);
            if (idx >= 0 && idx < _barLyrics.Count && !string.IsNullOrWhiteSpace(_barLyrics[idx].Text))
            {
                string lyricText = $"♪ {_barLyrics[idx].Text}";
                if (!string.Equals(MediaText.Text, lyricText, StringComparison.Ordinal))
                    MediaText.Text = lyricText;
                return;
            }
        }

        string fallback = string.IsNullOrWhiteSpace(state.Artist)
            ? (string.IsNullOrWhiteSpace(state.Title) ? "Now Playing" : state.Title)
            : $"{state.Title} — {state.Artist}";
        if (!string.Equals(MediaText.Text, fallback, StringComparison.Ordinal))
            MediaText.Text = fallback;
    }

    private void StartMediaVizTimer()
    {
        if (_mediaVizTimer == null)
        {
            _mediaVizTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _mediaVizTimer.Tick += (_, _) => TickMediaVisualizer();
        }
        if (!_mediaVizTimer.IsEnabled)
            _mediaVizTimer.Start();
    }

    private void TickMediaVisualizer()
    {
        if (!IsVisible || MediaViz.Visibility != Visibility.Visible)
        {
            _mediaVizTimer?.Stop();
            return;
        }

        float peak = OpenPixel.OpenPixelMediaService.Instance.GetRenderPeakLevel();
        _vizSmoothedPeak = _vizSmoothedPeak * 0.55 + Math.Clamp(peak, 0f, 1f) * 0.45;
        _vizPhase += 0.42;

        double energy = 0.28 + Math.Min(1.0, _vizSmoothedPeak * 1.45) * 0.72;
        Border[] bars = { MediaViz0, MediaViz1, MediaViz2, MediaViz3 };
        for (int i = 0; i < bars.Length; i++)
        {
            double wave = 0.5 + 0.5 * Math.Sin(_vizPhase * (1.0 + i * 0.17) + i * 1.35);
            bars[i].Height = Math.Clamp(3.0 + wave * 10.0 * energy, 2.5, 13.0);
        }

        if (_lastMediaState is { HasSession: true, IsPlaying: true } &&
            SettingsStore.Current.OpenPixelLyricsEnabled && _barLyrics.Count > 0)
        {
            UpdateBarMediaText(_lastMediaState);
        }
    }

    private static Color BoostColorForBar(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double lum = 0.299 * r + 0.587 * g + 0.114 * b;

        // Ensure enough vibrancy and contrast against both light and dark bars
        if (max - min < 0.12)
            return ThemeManager.Accent;

        if (ThemeManager.IsDark && lum < 0.48)
        {
            double boost = Math.Min(2.2, 0.58 / Math.Max(0.15, lum));
            r = Math.Min(1.0, r * boost + 0.08);
            g = Math.Min(1.0, g * boost + 0.08);
            b = Math.Min(1.0, b * boost + 0.08);
        }
        else if (!ThemeManager.IsDark && lum > 0.62)
        {
            double scale = 0.46 / lum;
            r *= scale;
            g *= scale;
            b *= scale;
        }

        return Color.FromRgb(
            (byte)Math.Clamp(r * 255.0, 0, 255),
            (byte)Math.Clamp(g * 255.0, 0, 255),
            (byte)Math.Clamp(b * 255.0, 0, 255));
    }

    private void OnMediaChanged() => Dispatcher.BeginInvoke(async () => { try { await UpdateMediaAsync(); } catch { } });

    // ===================== status item clicks =====================
    private void Clock_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(ClockButton, () => new CalendarPopup());
    private void Battery_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(BatteryButton, () => new BatteryPopup());
    private async void Wifi_Click(object sender, RoutedEventArgs e) => await ShowWifiAsync();

    private async Task ShowWifiAsync()
    {
        _popup?.CloseMenu();
        var p = AnchorPoint(WifiButton);
        await NetworkMenus.ShowWifiMenuAsync((int)p.X - 2, (int)p.Y + 2);
    }

    private async void Bluetooth_Click(object sender, RoutedEventArgs e)
    {
        _popup?.CloseMenu();
        var p = AnchorPoint(BluetoothButton);
        await NetworkMenus.ShowBluetoothMenuAsync((int)p.X - 2, (int)p.Y + 2);
    }

    private void Volume_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(VolumeButton, () => new VolumePopup());
    private void Mic_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(MicButton, () => new PrivacyPopup("microphone"));
    private void Camera_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(CameraButton, () => new PrivacyPopup("webcam"));
    // ---------- input method chip (中 / 英 / EN…) ----------
    private readonly DispatcherTimer _inputTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private IntPtr _inputTarget;      // the window in front that is not PearUI's own (a click on the menu bar must not make the chip read PearUI)
    private bool _inputCanSwitch;
    private bool _inputBusy;
    private bool _inputTimerHooked;
    private InputSourceState _lastInputState;
    private bool _hasInputState;

    private void RefreshInputSource()
    {
        if (!_inputTimerHooked) { _inputTimerHooked = true; _inputTimer.Tick += (_, _) => RefreshInputSource(); }
        if (InputButton.Visibility != Visibility.Visible || !IsVisible || _autoHidden || _openMenu != null || _inputBusy) return;
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Win32.GetWindowThreadProcessId(fg, out uint pid);
            if (pid != (uint)Environment.ProcessId) _inputTarget = fg;
        }
        if (_inputTarget != IntPtr.Zero && !Win32.IsWindow(_inputTarget)) _inputTarget = IntPtr.Zero;
        IntPtr target = _inputTarget;
        var tsf = InputSource.SnapshotTsf();
        _inputBusy = true;
        // Asking another program's IME can wait a moment when that program is busy: not on the UI thread.
        _ = Task.Run(() => InputSource.Read(target, tsf)).ContinueWith(t =>
        {
            _inputBusy = false;
            if (t.Status != TaskStatus.RanToCompletion) return;
            var state = t.Result;
            if (!_hasInputState || state != _lastInputState)
            {
                _hasInputState = true;
                _lastInputState = state;
                InputText.Text = state.Text;
                InputBadge.Opacity = state.CapsLock ? 1.0 : (state.CanSwitchMode && !state.IsNativeMode ? 0.78 : 0.95);
                string hint = state.CanSwitchMode
                    ? "Left-click: switch Chinese/English · Right-click: choose input method"
                    : "Click: choose input method";
                InputButton.ToolTip = (string.IsNullOrEmpty(state.Name) ? "Input method" : state.Name) + Environment.NewLine + hint;
            }
            _inputCanSwitch = state.CanSwitchMode;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Input_Click(object sender, RoutedEventArgs e)
    {
        if (_inputCanSwitch && _inputTarget != IntPtr.Zero)
        {
            IntPtr target = _inputTarget;
            _ = Task.Run(() => InputSource.ToggleMode(target)).ContinueWith(_ => RefreshInputSource(), TaskScheduler.FromCurrentSynchronizationContext());
        }
        else
        {
            OpenMenu(InputButton, BuildInputMenuEntries());
        }
    }

    private List<GlassMenu.Entry> BuildInputMenuEntries()
    {
        var entries = new List<GlassMenu.Entry>();
        var tsf = InputSource.SnapshotTsf(forceRefresh: true);
        IntPtr target = _inputTarget;
        foreach (var profile in tsf.Profiles)
        {
            var p = profile;
            entries.Add(Item(
                p.DisplayName,
                () =>
                {
                    InputSource.ActivateProfile(p, target);
                    var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                    delay.Tick += (_, _) => { delay.Stop(); RefreshInputSource(); };
                    delay.Start();
                },
                gesture: p.ShortTag,
                isChecked: p.IsActive));
        }
        if (entries.Count > 0) entries.Add(null);
        entries.Add(Item("Keyboard Settings…", () => Launch.Settings("regionlanguage")));
        return entries;
    }

    private void Disks_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(DisksButton, () => new DisksPopup());
    private void Brightness_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(BrightnessButton, () => new BrightnessPopup());
    private void Notifications_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(NotificationsButton, () => new NotificationsPopup());

    private void Search_Click(object sender, RoutedEventArgs e) => App.Instance.ToggleLauncher();
    private void ControlCenter_Click(object sender, RoutedEventArgs e) => App.Instance.ToggleControlCenter(_screen);

    private BarPopup _popup;
    private Button _popupOwner;

    private void ToggleBarPopup(Button owner, Func<BarPopup> create)
    {
        if (_popup != null)
        {
            bool same = _popupOwner == owner;
            _popup.CloseMenu();
            if (same) return;
        }
        if (_openMenu != null) _openMenu.CloseMenu();

        var popup = create();
        popup.PopupClosed += () =>
        {
            owner.Tag = null;
            TurnArrow(owner, false);
            if (_popup == popup) { _popup = null; _popupOwner = null; }
            UpdateStatus();
        };
        owner.Tag = "Open";
        TurnArrow(owner, true);
        _popup = popup;
        _popupOwner = owner;
        var pt = AnchorPoint(owner);
        // A clock in the middle of the bar opens its calendar centred under it; anywhere else a popup starts at its button's left edge.
        if (owner == ClockButton && CenterHost.Child == ClockButton && PresentationSource.FromVisual(owner) != null)
        {
            var middle = owner.PointToScreen(new Point(owner.ActualWidth / 2, 0));
            popup.ShowAt((int)middle.X, (int)pt.Y + 4, centered: true);
        }
        else popup.ShowAt((int)pt.X - 2, (int)pt.Y + 4);
    }

    /// <summary>The background-apps arrow turns to point down while its popup is open, and back up when it closes.</summary>
    private void TurnArrow(Button owner, bool open)
    {
        if (owner != BackgroundButton) return;
        var anim = new System.Windows.Media.Animation.DoubleAnimation(open ? 180 : 0, TimeSpan.FromMilliseconds(220))
        { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } };
        BackgroundArrowRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    // ---------- background apps: the arrow button opens the flyout; its tooltip shows how many there are ----------
    private void OnBackgroundChanged() => Dispatcher.BeginInvoke(() =>
    {
        int n = BackgroundAppService.Instance.Apps.Count;
        BackgroundButton.ToolTip = n == 0 ? Loc.T("Background apps") : Loc.F("Background apps ({0})", n);
        RebuildPinnedApps();
    });

    // ---------- background apps pinned to the bar: an icon each, shown while the app is running ----------
    private string _pinnedSignature;

    private void RebuildPinnedApps()
    {
        var pins = SettingsStore.Current.PinnedBackgroundApps ?? new();
        var shown = pins.Select(k => BackgroundAppService.Instance.Apps.FirstOrDefault(a => string.Equals(BackgroundAppService.KeyOf(a), k, StringComparison.OrdinalIgnoreCase)))
            .Where(a => a != null).ToList();
        string sig = string.Join("|", shown.Select(BackgroundAppService.KeyOf));
        if (sig == _pinnedSignature) return;     // nothing changed: leave the icons alone
        _pinnedSignature = sig;

        PinnedAppsPanel.Children.Clear();
        foreach (var app in shown)
        {
            var icon = new Image { Width = 16, Height = 16 };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            ShellIcons.LoadInto(icon, app.Target != null ? AppCatalog.Instance.IconFor(app.Target) ?? app.IconSource : app.IconSource, 48);
            var button = new Button { Style = (Style)FindResource("BarButton"), Content = icon, ToolTip = app.Name };
            var entry = app;
            button.Click += (_, _) => BackgroundAppManager.Open(entry);
            button.PreviewMouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                OpenMenu(button, Menu(
                    Item("Open", () => BackgroundAppManager.Open(entry)),
                    Item("Quit", () => { _ = Task.Run(() => BackgroundAppManager.Quit(entry)).ContinueWith(_ => BackgroundAppService.Instance.RefreshNow()); }),
                    null,
                    Item("Move Left", () => BackgroundAppService.MovePinned(entry, -1)),
                    Item("Move Right", () => BackgroundAppService.MovePinned(entry, 1)),
                    null,
                    Item("Unpin from Menu Bar", () => BackgroundAppService.SetPinned(entry, false))));
            };
            PinnedAppsPanel.Children.Add(button);
        }
    }

    private void Background_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(BackgroundButton, () => new BackgroundAppsPopup());

    private void WidgetCenter_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(WidgetCenterButton, () => new WidgetCenterPopup());

    private void Media_Click(object sender, RoutedEventArgs e) => ToggleBarPopup(MediaButton, () => new MediaPopup());

    private void Clipboard_Click(object sender, RoutedEventArgs e)
    {
        var target = WindowTracker.Instance.ForegroundWindow; // where "paste" should go
        ToggleBarPopup(ClipboardButton, () => new ClipboardPopup(target));
    }

    private void Volume_Wheel(object sender, MouseWheelEventArgs e)
    {
        float v = AudioVolume.GetVolume();
        if (v < 0) return;
        AudioVolume.SetVolume(v + (e.Delta > 0 ? 0.05f : -0.05f));
        UpdateStatus();
    }

    // ===================== menus =====================
    private void BuildMenuTitles()
    {
        MenuTitles.Items.Clear();
        _titleButtons.Clear();
        foreach (var title in TitlesFor(_profile))
        {
            var b = new Button
            {
                Style = (Style)FindResource("BarButton"),
                Content = new TextBlock { Text = Loc.T(title), FontSize = 13 },
                Tag = null,
            };
            b.Click += (_, _) => OpenMenu(b, BuildMenu(title));
            b.MouseEnter += Title_MouseEnter;
            b.DataContext = title;
            _titleButtons.Add(b);
            MenuTitles.Items.Add(b);
        }
    }

    private void Logo_Click(object sender, RoutedEventArgs e) => OpenMenu(LogoButton, BuildLogoMenu());
    private void AppMenu_Click(object sender, RoutedEventArgs e) => OpenMenu(AppNameButton, BuildAppMenu());

    private void OpenMenu(Button owner, List<GlassMenu.Entry> entries)
    {
        if (_openMenu != null)
        {
            bool same = _openButton == owner;
            _openMenu.CloseMenu();
            if (same) return;
        }

        _menuTarget = WindowTracker.Instance.ForegroundWindow;
        var menu = new GlassMenu(entries);
        menu.MenuClosed += () =>
        {
            owner.Tag = null;
            if (_openMenu == menu) { _openMenu = null; _openButton = null; }
        };
        owner.Tag = "Open";
        _openMenu = menu;
        _openButton = owner;
        var pt = owner.PointToScreen(new Point(0, ActualHeight)); // device pixels, just below the bar
        menu.ShowAt((int)pt.X - 2, (int)pt.Y + 2);
    }

    /// <summary>macOS behaviour: while a menu is open, sliding over another title opens that menu.</summary>
    private void Title_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_openMenu == null || sender is not Button b || b == _openButton) return;
        var target = _menuTarget;
        if (b == LogoButton) OpenMenu(b, BuildLogoMenu());
        else if (b == AppNameButton) OpenMenu(b, BuildAppMenu());
        else OpenMenu(b, BuildMenu((string)b.DataContext));
        _menuTarget = target;
    }

    private static GlassMenu.Entry Item(string header, Action action, string gesture = null, bool enabled = true, bool isChecked = false) =>
        new(header, gesture, action, enabled, isChecked);

    /// <summary>null entries become separators.</summary>
    private static List<GlassMenu.Entry> Menu(params GlassMenu.Entry[] items) => items.ToList();

    private List<GlassMenu.Entry> BuildLogoMenu() => Menu(
        Item("About This PC", () => PearUI.Settings.AboutThisPcWindow.ShowWindow()),
        null,
        Item("System Settings…", () => Launch.Settings()),
        Item("All Apps", () => App.Instance.ToggleAllApps(), SettingsStore.Current.AllAppsHotkey),
        Item("Microsoft Store…", () => Launch.Open("ms-windows-store:")),
        Item("Terminal", () => Launch.Terminal(), "Win+T"),
        null,
        Item("Recent Files", () => Launch.Open(@"shell:recent")),
        null,
        Item("Force Quit…", () => PearUI.ActivityMonitor.ActivityMonitorWindow.ShowWindow(), "Ctrl+Shift+Esc"),
        null,
        Item("Sleep", () => App.Instance.ShowPowerMenu(PearUI.Shell.PowerAction.Sleep)),
        Item("Restart…", () => App.Instance.ShowPowerMenu(PearUI.Shell.PowerAction.Restart)),
        Item("Shut Down…", () => App.Instance.ShowPowerMenu(PearUI.Shell.PowerAction.ShutDown)),
        null,
        Item("Lock Screen", () => App.Instance.ShowPowerMenu(PearUI.Shell.PowerAction.Lock), "Win+L"),
        Item(Loc.F("Log Out {0}…", Environment.UserName), () => App.Instance.ShowPowerMenu(PearUI.Shell.PowerAction.LogOut)),
        null,
        Item("Welcome to PearUI…", () => App.Instance.ShowOnboarding()),
        Item("PearUI Settings…", () => App.Instance.ShowSettings()),
        Item("Check for Updates…", async () => Shell.ShortcutToast.Show("", await App.Instance.CheckForUpdates(manual: true))),
        Item("Restart PearUI", () => App.Instance.Restart()),
        Item("Quit PearUI", () => App.Instance.Quit()));

    private List<GlassMenu.Entry> BuildAppMenu()
    {
        var app = WindowTracker.Instance.ForegroundApp;
        if (app == null)
        {
            return Menu(
                Item("New File Explorer Window", () => Launch.Open("explorer.exe")),
                Item("Change Wallpaper…", () => Launch.Settings("personalization-background")),
                null,
                Item("Show Desktop", () => Win32.PressKeys(Win32.VK_LWIN, (byte)'D'), "Win+D"),
                null,
                Item("PearUI Settings…", () => App.Instance.ShowSettings()));
        }

        // Grab the full window list for this app (ForegroundApp only describes the app).
        var running = WindowTracker.Instance.Apps.FirstOrDefault(a => a.Key == app.Key) ?? app;
        return Menu(
            Item(Loc.F("About {0}", app.Name), () => { if (app.ExePath != null) Launch.RevealInExplorer(app.ExePath); }, enabled: app.ExePath != null),
            null,
            Item("Keep in Dock", () => App.Instance.PinApp(running), isChecked: App.Instance.IsPinned(running)),
            null,
            Item(Loc.F("Hide {0}", app.Name), () => { foreach (var w in running.Windows) WindowTracker.Minimize(w.Hwnd); }, "Win+↓"),
            Item("Hide Others", () => HideOthers(app.Key)),
            Item("Show All", ShowAll),
            null,
            Item(Loc.F("Quit {0}", app.Name), () => WindowTracker.QuitApp(running), "Alt+F4"));
    }

    private List<GlassMenu.Entry> BuildMenu(string title)
    {
        IntPtr t() => _menuTarget;
        const byte C = K.Ctrl, S = K.Shift;
        var custom = ProfileMenu(title);
        if (custom != null) return custom;
        return title switch
        {
            "File" => Menu(
                Item("New Window", () => K.SendTo(t(), C, (byte)'N'), "Ctrl+N"),
                Item("New Tab", () => K.SendTo(t(), C, (byte)'T'), "Ctrl+T"),
                Item("Open…", () => K.SendTo(t(), C, (byte)'O'), "Ctrl+O"),
                null,
                Item("Save", () => K.SendTo(t(), C, (byte)'S'), "Ctrl+S"),
                Item("Save As…", () => K.SendTo(t(), C, S, (byte)'S'), "Ctrl+Shift+S"),
                null,
                Item("Print…", () => K.SendTo(t(), C, (byte)'P'), "Ctrl+P"),
                null,
                Item("Close Window", () => WindowTracker.Close(t()), "Ctrl+W")),
            "Edit" => Menu(
                Item("Undo", () => K.SendTo(t(), C, (byte)'Z'), "Ctrl+Z"),
                Item("Redo", () => K.SendTo(t(), C, (byte)'Y'), "Ctrl+Y"),
                null,
                Item("Cut", () => K.SendTo(t(), C, (byte)'X'), "Ctrl+X"),
                Item("Copy", () => K.SendTo(t(), C, (byte)'C'), "Ctrl+C"),
                Item("Paste", () => K.SendTo(t(), C, (byte)'V'), "Ctrl+V"),
                Item("Select All", () => K.SendTo(t(), C, (byte)'A'), "Ctrl+A"),
                null,
                Item("Find…", () => K.SendTo(t(), C, (byte)'F'), "Ctrl+F"),
                null,
                Item("Emoji & Symbols", () => K.SendTo(t(), K.Win, 0xBE /*VK_OEM_PERIOD*/), "Win+.")),
            "View" => Menu(
                Item("Enter Full Screen", () => K.SendTo(t(), 0x7A /*F11*/), "F11"),
                null,
                Item("Zoom In", () => K.SendTo(t(), C, 0xBB /*VK_OEM_PLUS*/), "Ctrl++"),
                Item("Zoom Out", () => K.SendTo(t(), C, 0xBD /*VK_OEM_MINUS*/), "Ctrl+-"),
                Item("Actual Size", () => K.SendTo(t(), C, (byte)'0'), "Ctrl+0"),
                null,
                Item("Refresh", () => K.SendTo(t(), 0x74 /*F5*/), "F5")),
            "Window" => Menu(
                Item("Minimize", () => WindowTracker.Minimize(t()), "Win+↓"),
                Item("Zoom", () => WindowTracker.ToggleZoom(t()), "Win+↑"),
                null,
                Item("Tile Window to Left of Screen", () => K.SendTo(t(), K.Win, 0x25 /*Left*/), "Win+←"),
                Item("Tile Window to Right of Screen", () => K.SendTo(t(), K.Win, 0x27 /*Right*/), "Win+→"),
                Item("Snap Layouts…", () => K.SendTo(t(), K.Win, (byte)'Z'), "Win+Z"),
                null,
                Item("Mission Control", PearUI.Shell.Features.MissionControl, "Win+Tab"),
                Item("Stage Manager", () => StageManager.StageManager.Instance.Toggle(), isChecked: StageManager.StageManager.Instance.Enabled),
                Item("All Apps", () => App.Instance.ToggleAllApps(), SettingsStore.Current.AllAppsHotkey),
                null,
                Item("Bring All to Front", () =>
                {
                    var app = WindowTracker.Instance.ForegroundApp;
                    var running = app == null ? null : WindowTracker.Instance.Apps.FirstOrDefault(a => a.Key == app.Key);
                    if (running != null) foreach (var w in running.Windows.AsEnumerable().Reverse()) Win32.ActivateWindow(w.Hwnd);
                })),
            _ => Menu(
                Item("Search…", () => App.Instance.ToggleLauncher(), SettingsStore.Current.LauncherHotkey),
                null,
                Item(Loc.F("{0} Help", WindowTracker.Instance.ForegroundApp?.Name ?? Loc.T("App")), () => K.SendTo(t(), 0x70 /*F1*/), "F1"),
                Item("Windows Tips", () => Launch.Open("ms-get-started:")),
                Item("PearUI Settings…", () => App.Instance.ShowSettings())),
        };
    }

    private static void HideOthers(string keepKey)
    {
        foreach (var a in WindowTracker.Instance.Apps.Where(a => a.Key != keepKey))
            foreach (var w in a.Windows) WindowTracker.Minimize(w.Hwnd);
    }

    private static void ShowAll()
    {
        foreach (var a in WindowTracker.Instance.Apps)
            foreach (var w in a.Windows.Where(w => w.Minimized)) Win32.ShowWindowAsync(w.Hwnd, Win32.SW_SHOWNOACTIVATE);
    }
}
