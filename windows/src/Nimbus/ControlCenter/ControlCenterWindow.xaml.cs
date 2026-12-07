using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Nimbus.Core;
using Nimbus.MenuBar;
using Nimbus.Native;
using Nimbus.Themes;
using Windows.Devices.Radios;
using Forms = System.Windows.Forms;

namespace Nimbus.ControlCenter;

/// <summary>Drop-down panel with Wi‑Fi, Bluetooth, AirDrop, Focus, brightness, volume and media controls.</summary>
public partial class ControlCenterWindow : Shell.OverlayWindow
{
    private DateTime _shownAt;
    private DateTime _hiddenAt;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    // Sliders follow the keyboard volume/brightness keys, so poll them quickly while the panel is open.
    private readonly DispatcherTimer _sync = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _syncing;

    public ControlCenterWindow() : base(Shell.SurfaceKind.Popup, noActivate: false)
    {
        FallbackCornerRadius = 18;
        InitializeComponent();
        ApplyQuickShareIcon();
        ApplyTileBrushes();
        BuildQuick();
        WireRightClickMenu(WifiToggle, (x, y) => Shell.NetworkMenus.ShowWifiMenuAsync(x, y));
        WireRightClickMenu(BluetoothToggle, (x, y) => Shell.NetworkMenus.ShowBluetoothMenuAsync(x, y));
        ThemeManager.ThemeChanged += () => Dispatcher.BeginInvoke(ApplyTileBrushes); // follow dark/light switches live
        Deactivated += (_, _) => { if ((DateTime.Now - _shownAt).TotalMilliseconds > 150) HidePanel(); };
        _refresh.Tick += async (_, _) => await RefreshAsync(lightweight: true);
        _sync.Tick += async (_, _) => await SyncSlidersAsync();
        SystemStatus.MediaChanged += () => Dispatcher.BeginInvoke(async () => { if (IsVisible) await RefreshAsync(lightweight: true); });
    }

    protected override Color GlassTint => ThemeManager.IsDark
        ? Color.FromArgb(0x18, 0x1C, 0x1C, 0x1F)
        : Color.FromArgb(0x28, 0xF5, 0xF5, 0xF7);

    protected override void ApplyGlass()
    {
        base.ApplyGlass();
        Backdrop.SetCorners(Handle, true, null);
    }

    private void Stage_Click(object sender, RoutedEventArgs e)
    {
        StageManager.StageManager.Instance.Toggle();
        StageToggle.IsChecked = StageManager.StageManager.Instance.Enabled;
    }

    public void Toggle(Forms.Screen screen)
    {
        if (IsVisible) { HidePanel(); return; }
        // Clicking the menu bar icon deactivates us first; don't immediately reopen.
        if ((DateTime.Now - _hiddenAt).TotalMilliseconds < 250) return;
        ShowPanel(screen);
    }

    private void ApplyTileBrushes()
    {
        bool dark = ThemeManager.IsDark;
        static SolidColorBrush B(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        // Sober macOS Sequoia Control Center palette over unified DWM Acrylic blur.
        Resources["Brush.CCOuterBg"] = dark ? B(0xB8, 0x1C, 0x1C, 0x1F) : B(0xCC, 0xF5, 0xF5, 0xF7);
        Resources["Brush.CCOuterBorder"] = dark ? B(0x24, 0xFF, 0xFF, 0xFF) : B(0x22, 0x00, 0x00, 0x00);
        Resources["Brush.Tile"] = dark ? B(0x17, 0xFF, 0xFF, 0xFF) : B(0x8C, 0xFF, 0xFF, 0xFF);
        Resources["Brush.CardEdge"] = dark ? B(0x1A, 0xFF, 0xFF, 0xFF) : B(0x12, 0x00, 0x00, 0x00);
        Resources["Brush.TileIcon"] = dark ? B(0x29, 0xFF, 0xFF, 0xFF) : B(0x1A, 0x00, 0x00, 0x00);
        Resources["Brush.CCAccent"] = B(0xFF, 0x0A, 0x84, 0xFF);
        Resources["Brush.CCFocusAccent"] = B(0xFF, 0x5E, 0x5C, 0xE6);
        Resources["Brush.CCSquareActive"] = B(0xD9, 0x0A, 0x78, 0xFF);
        Resources["Brush.CCMediaFallback"] = dark ? B(0x22, 0xFF, 0xFF, 0xFF) : B(0x14, 0x00, 0x00, 0x00);
        Resources["Brush.SliderTrack"] = dark ? B(0x38, 0xFF, 0xFF, 0xFF) : B(0x1F, 0x00, 0x00, 0x00);
    }

    private void ShowPanel(Forms.Screen screen)
    {
        QuickCard.Visibility = Visibility.Collapsed;
        if (_editing) { _editing = false; BuildQuick(); }
        ApplyTileBrushes();
        double s = Win32.GetScaleForScreen(screen);
        _shownAt = DateTime.Now;
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        int w = (int)Math.Ceiling(Width * s);
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST,
            screen.Bounds.Right - w - (int)Math.Round(8 * s),
            screen.Bounds.Top + (int)Math.Round((MenuBarWindow.BarHeight + 6) * s),
            0, 0, Win32.SWP_NOSIZE);
        Activate();
        Win32.SetForegroundWindow(hwnd);
        _ = RefreshAsync(lightweight: false);
        _refresh.Start();
        _sync.Start();
    }

    public void HidePanel()
    {
        _refresh.Stop();
        _sync.Stop();
        _hiddenAt = DateTime.Now;
        Hide();
    }

    private async Task RefreshAsync(bool lightweight)
    {
        var net = SystemStatus.GetNetwork();
        if (!lightweight)
        {
            var wifi = await SystemStatus.GetRadioStateAsync(RadioKind.WiFi);
            WifiToggle.IsEnabled = wifi != null;
            WifiToggle.IsChecked = wifi == true;

            var bt = await SystemStatus.GetRadioStateAsync(RadioKind.Bluetooth);
            BluetoothToggle.IsEnabled = bt != null;
            BluetoothToggle.IsChecked = bt == true;
            await SyncBrightnessAsync();
            if (QuickCard.Visibility == Visibility.Visible) await RefreshQuickAsync();
        }

        WifiName.Text = net.Connected
            ? (net.IsWifi ? net.Name ?? Loc.T("Connected") : "Ethernet: " + (net.Name ?? Loc.T("Connected")))
            : WifiToggle.IsChecked == true ? Loc.T("Not Connected") : Loc.T("Off");

        StageToggle.IsChecked = StageManager.StageManager.Instance.Enabled;

        bool dnd = SystemStatus.GetDoNotDisturb();
        FocusToggle.IsChecked = dnd;
        FocusSub.Visibility = dnd ? Visibility.Visible : Visibility.Collapsed;
        FocusSub.Text = Loc.T("Do Not Disturb");

        BluetoothSub.Text = !BluetoothToggle.IsEnabled ? Loc.T("Unavailable")
            : BluetoothToggle.IsChecked == true ? Loc.T("On") : Loc.T("Off");

        bool nearby = IsNearbySharingOn();
        AirDropToggle.IsChecked = nearby;
        AirDropSub.Text = nearby ? "Ativo" : Loc.T("Off");

        SyncVolume();

        var media = await SystemStatus.GetMediaDetailAsync();
        bool hasMedia = media != null && !string.IsNullOrWhiteSpace(media.Title);
        MediaTitle.Text = hasMedia ? media.Title : Loc.T("Not Playing");
        string artist = hasMedia ? (media.Artist ?? "") : "";
        MediaArtist.Text = artist;
        MediaArtist.Visibility = string.IsNullOrWhiteSpace(artist) ? Visibility.Collapsed : Visibility.Visible;
        MediaArt.ImageSource = hasMedia ? media.Art : null;
        PlayGlyph.Text = hasMedia && media.Playing ? "\uE769" : "\uE768";
    }

    private static bool IsNearbySharingOn()
    {
        // Google's Quick Share runs in the tray while it is on; Windows' own Nearby Sharing is the fallback.
        try
        {
            var ps = System.Diagnostics.Process.GetProcessesByName("nearby_share");
            bool running = ps.Length > 0;
            foreach (var p in ps) p.Dispose();
            if (running) return true;
        }
        catch { }
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CDP");
            if (k?.GetValue("CdpSessionUserAuthzPolicy") is int sess && sess == 0) return false;
            return k?.GetValue("NearShareChannelUserAuthzPolicy") is int v && v >= 1;
        }
        catch { return false; }
    }

    // ---------- live slider sync ----------
    private async Task SyncSlidersAsync()
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            SyncVolume();
            await SyncBrightnessAsync();
        }
        finally { _syncing = false; }
    }

    private void SyncVolume()
    {
        if (VolumeSlider.IsMouseCaptured) return;
        float v = AudioVolume.GetVolume();
        bool mute = AudioVolume.GetMute();
        VolumeSlider.IsEnabled = v >= 0;
        if (v >= 0) VolumeSlider.Value = Math.Round(v * 100);
        MuteGlyph.Text = mute ? "\uE74F" : "\uE7F5";
        VolumeSlider.Glyph = VolumeIcon(Math.Max(v, 0) * 100, mute);
    }

    private async Task SyncBrightnessAsync()
    {
        if (BrightnessSlider.IsMouseCaptured) return;
        int? b = await Task.Run(SystemStatus.GetBrightness); // WMI is slow: keep it off the UI thread
        if (BrightnessSlider.IsMouseCaptured) return;
        BrightnessSlider.IsEnabled = b != null;
        if (b != null) { BrightnessSlider.Value = b.Value; _lastBrightness = b.Value; }

        // External monitors over DDC/CI: one slider each, labelled with the monitor's name. Reading DDC right after a drag returns stale
        // values, and rebuilding the sliders while one is held makes them jump, so the rows are built once and only their values follow.
        if (DateTime.UtcNow - MonitorBrightness.LastWriteUtc < TimeSpan.FromSeconds(3) || IsExternalDragging()) return;
        if (_listingExternals) return;   // the open refresh and the timer can overlap; two DDC reads at once make one of them fail
        _listingExternals = true;
        List<MonitorBrightness.Display> externals;
        try { externals = await Task.Run(MonitorBrightness.List); }
        finally { _listingExternals = false; }
        if (IsExternalDragging() || DateTime.UtcNow - MonitorBrightness.LastWriteUtc < TimeSpan.FromSeconds(3)) return;

        // DDC/CI reads fail now and then. A monitor that didn't answer keeps its slider (and value) instead of vanishing for one tick;
        // only a monitor missing on several reads in a row is dropped.
        var seen = new HashSet<string>();
        bool added = false;
        foreach (var d in externals)
        {
            string key = MonitorBrightness.Key(d);
            seen.Add(key);
            if (_externalSliders.TryGetValue(key, out var row))
            {
                row.Misses = 0;
                row.Display.Current = d.Current;
                row.Display.Min = d.Min; row.Display.Max = d.Max;
                if (!row.Slider.IsMouseCaptureWithin) { row.Slider.Value = d.Percent; row.Last = d.Percent; }
            }
            else { _externalSliders[key] = new ExternalRow { Display = d, Last = d.Percent }; added = true; }
        }
        bool removed = false;
        foreach (var key in _externalSliders.Keys.ToList())
            if (!seen.Contains(key) && ++_externalSliders[key].Misses >= 4) { _externalSliders.Remove(key); removed = true; }

        bool many = _externalSliders.Count + (b != null ? 1 : 0) > 1;
        BrightnessSlider.Visibility = b != null || _externalSliders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!added && !removed && many == _externalMany && ExternalDisplays.Children.Count > 0 == _externalSliders.Count > 0) return;
        _externalMany = many;

        ExternalDisplays.Children.Clear();
        foreach (var row in _externalSliders.Values)
        {
            if (many)
                ExternalDisplays.Children.Add(new TextBlock { Text = row.Display.Name, Style = (Style)FindResource("TileSub"), Margin = new Thickness(0, 8, 0, 4) });
            if (row.Slider == null)
            {
                var slider = new Nimbus.Shell.PillSlider { Glyph = "", Value = row.Last };
                var r = row;
                slider.UserChanged += (_, value) =>
                {
                    int v = (int)Math.Round(value);
                    if (v == r.Last) return;
                    r.Last = v;
                    MonitorBrightness.SetLatest(r.Display, v);
                };
                row.Slider = slider;
            }
            row.Slider.Margin = new Thickness(0, many ? 0 : 6, 0, 0);
            ExternalDisplays.Children.Add(row.Slider);
        }
    }

    private sealed class ExternalRow { public MonitorBrightness.Display Display; public Nimbus.Shell.PillSlider Slider; public int Last; public int Misses; }
    private readonly Dictionary<string, ExternalRow> _externalSliders = new();
    private bool _externalMany, _listingExternals;
    private bool IsExternalDragging() => _externalSliders.Values.Any(r => r.Slider != null && (r.Slider.IsMouseCaptureWithin || r.Slider.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed));

    private const string QuickShareApp = @"shell:AppsFolder\NearbyShare_21hpf16v5xp10!NearbyShare";

    private void ApplyQuickShareIcon()
    {
        AirDropToggle.ApplyTemplate();
        if (AirDropToggle.Template.FindName("Glyph", AirDropToggle) is not TextBlock glyph || glyph.Parent is not Grid host) return;
        var img = new Image { Width = 30, Height = 30 };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        host.Children.Add(img);
        _ = LoadAsync();
        async Task LoadAsync()
        {
            var src = await ShellIcons.GetAsync(QuickShareApp, 64);
            if (src == null) return;
            img.Source = src;
            glyph.Visibility = Visibility.Collapsed;
            if (host.Children[0] is System.Windows.Shapes.Ellipse circle) circle.Visibility = Visibility.Collapsed;
        }
    }

    private void Focus_Click(object sender, RoutedEventArgs e)
    {
        bool dnd = FocusToggle.IsChecked == true;
        SystemStatus.SetDoNotDisturb(dnd);
        FocusSub.Visibility = dnd ? Visibility.Visible : Visibility.Collapsed;
        FocusSub.Text = Loc.T("Do Not Disturb");
    }

    private long _lastTileRightClickTick;

    private void WireRightClickMenu(FrameworkElement tile, Func<int, int, Task> showMenuAsync)
    {
        tile.PreviewMouseRightButtonDown += (_, e) => e.Handled = true;
        tile.ContextMenuOpening += (_, e) => e.Handled = true;
        tile.PreviewMouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            long now = Environment.TickCount64;
            if (now - _lastTileRightClickTick < 200) return;
            _lastTileRightClickTick = now;

            var pt = tile.PointToScreen(new Point(0, tile.ActualHeight));
            int x = (int)pt.X, y = (int)pt.Y + 4;
            HidePanel();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, async () =>
            {
                try { await showMenuAsync(x, y); }
                catch { }
            });
        };
    }

    // ---------- toggles ----------
    private async void Wifi_Click(object sender, RoutedEventArgs e)
    {
        await SystemStatus.SetRadioStateAsync(RadioKind.WiFi, WifiToggle.IsChecked == true);
        await Task.Delay(400);
        await RefreshAsync(false);
    }

    private async void Bluetooth_Click(object sender, RoutedEventArgs e)
    {
        await SystemStatus.SetRadioStateAsync(RadioKind.Bluetooth, BluetoothToggle.IsChecked == true);
        await Task.Delay(400);
        await RefreshAsync(false);
    }

    private void AirDrop_Click(object sender, RoutedEventArgs e)
    {
        AirDropToggle.IsChecked = IsNearbySharingOn();
        HidePanel();
        // Quick Share lives in the tray: starting it again does nothing visible, so bring its window up.
        var qs = Nimbus.Native.Win32.FindWindow("Google.Windows.NearbyShare", null);
        if (qs != IntPtr.Zero)
        {
            Nimbus.Native.Win32.ShowWindow(qs, 9 /* SW_RESTORE */);
            Nimbus.Native.Win32.ShowWindow(qs, 5 /* SW_SHOW */);
            Nimbus.Native.Win32.ActivateWindow(qs);
            return;
        }
        try { Launch.Open(QuickShareApp); }
        catch { Launch.Settings("crossdevice"); }
    }

    private async void AirDrop_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        await DarkModeTile.SetAsync(!ThemeManager.IsDark);
        if (QuickCard.Visibility == Visibility.Visible) await RefreshQuickAsync();
    }

    // ---------- sliders ----------
    private int _lastBrightness = -1;

    private void Brightness_Changed(object sender, double value)
    {
        int v = (int)Math.Round(value);
        if (v == _lastBrightness) return;
        _lastBrightness = v;
        Task.Run(() => SystemStatus.SetBrightness(v)); // WMI is slow: keep dragging smooth
    }

    private static string VolumeIcon(double v, bool mute) =>
        mute || v < 1 ? "\uE74F" : v < 34 ? "\uE993" : v < 67 ? "\uE994" : "\uE995";

    private void Volume_Changed(object sender, double value)
    {
        AudioVolume.SetVolume((float)(value / 100.0));
        MuteGlyph.Text = "\uE7F5";
        VolumeSlider.Glyph = VolumeIcon(value, false);
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        bool mute = !AudioVolume.GetMute();
        AudioVolume.SetMute(mute);
        MuteGlyph.Text = mute ? "\uE74F" : "\uE7F5";
        VolumeSlider.Glyph = VolumeIcon(VolumeSlider.Value, mute);
    }

    private void Mute_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        HidePanel();
        Launch.Settings("sound");
    }

    // ---------- media ----------
    private async void PlayPause_Click(object sender, RoutedEventArgs e) { await SystemStatus.MediaPlayPauseAsync(); await Task.Delay(250); await RefreshAsync(true); }
    private async void Next_Click(object sender, RoutedEventArgs e) { await SystemStatus.MediaNextAsync(); await Task.Delay(400); await RefreshAsync(true); }

    // ---------- quick tiles ----------
    private readonly Dictionary<QuickTile, ToggleButton> _quick = new();
    private bool _editing;

    private ToggleButton MakeTileButton(QuickTile tile) => new()
    {
        Style = (Style)FindResource("SquareTile"),
        Tag = Loc.T(tile.Label),
        Margin = new Thickness(3),
        Height = 62,
        ToolTip = Loc.T(tile.FullName ?? tile.Label),
        Content = new TextBlock { Style = (Style)FindResource("Icon"), Text = tile.Glyph, FontSize = 16 },
    };

    /// <summary>A small round button on a tile in edit mode (remove, move, add).</summary>
    private FrameworkElement Chip(string text, string tip, HorizontalAlignment side, Action act)
    {
        var chip = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Cursor = Cursors.Hand, ToolTip = Loc.T(tip),
            Margin = new Thickness(3), HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Top,
            Background = (Brush)FindResource("Brush.TileIcon"),
            Child = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        chip.MouseLeftButtonUp += (_, e) => { e.Handled = true; act(); };
        return chip;
    }

    private void BuildQuick()
    {
        QuickGrid.Children.Clear();
        QuickAddGrid.Children.Clear();
        _quick.Clear();
        var chosen = QuickTiles.Chosen();
        for (int i = 0; i < chosen.Count; i++)
        {
            var tile = chosen[i];
            int at = i;
            var button = MakeTileButton(tile);
            _quick[tile] = button;
            var cell = new Grid();
            cell.Children.Add(button);
            if (_editing)
            {
                button.IsHitTestVisible = false;
                cell.Children.Add(Chip("\u2212", "Remove", HorizontalAlignment.Right, () => { chosen.RemoveAt(at); QuickTiles.Save(chosen); BuildQuick(); }));
                if (at > 0)
                    cell.Children.Add(Chip("\u2039", "Move left", HorizontalAlignment.Left, () => { (chosen[at - 1], chosen[at]) = (chosen[at], chosen[at - 1]); QuickTiles.Save(chosen); BuildQuick(); }));
            }
            else button.Click += (_, _) => QuickClicked(tile, button);
            QuickGrid.Children.Add(cell);
        }

        QuickEditModeBtn.Content = Loc.T(_editing ? "Done" : "Edit Controls");
        PearSettingsBtn.Content = Loc.T("Nimbus Settings…");
        QuickEditPanel.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        if (!_editing) { if (IsVisible && QuickCard.Visibility == Visibility.Visible) _ = RefreshQuickAsync(); return; }

        var unused = QuickTiles.All.Where(t => !chosen.Contains(t)).ToList();
        QuickAddTitle.Visibility = unused.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tile in unused)
        {
            var button = MakeTileButton(tile);
            button.IsHitTestVisible = false;
            button.Opacity = 0.75;
            var cell = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand };
            cell.Children.Add(button);
            Action add = () => { chosen.Add(tile); QuickTiles.Save(chosen); BuildQuick(); };
            cell.Children.Add(Chip("+", "Add", HorizontalAlignment.Right, add));
            cell.MouseLeftButtonUp += (_, _) => add();
            QuickAddGrid.Children.Add(cell);
        }
    }

    private void QuickEdit_Click(object sender, RoutedEventArgs e)
    {
        bool show = QuickCard.Visibility != Visibility.Visible;
        QuickCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            if (_editing) { _editing = false; BuildQuick(); }
            _ = RefreshQuickAsync();
        }
    }

    private void QuickEditMode_Click(object sender, RoutedEventArgs e)
    {
        _editing = !_editing;
        BuildQuick();
    }

    private void PearSettings_Click(object sender, RoutedEventArgs e)
    {
        HidePanel();
        App.Instance.ShowSettings();
    }

    /// <summary>Reads each toggle's real state (airplane mode, hotspot, dark mode, location) and greys out unavailable ones.</summary>
    private async Task RefreshQuickAsync()
    {
        foreach (var (tile, button) in _quick.ToList())
        {
            if (tile.ReadAsync == null) { button.IsChecked = false; continue; }
            var state = await tile.ReadAsync();
            button.IsEnabled = state.Available;
            button.IsChecked = state.On;
            button.ToolTip = $"{Loc.T(tile.FullName ?? tile.Label)}: {state.Sub}";
        }
    }

    private async void QuickClicked(QuickTile tile, ToggleButton button)
    {
        if (tile.SetAsync == null)
        {   // a shortcut: open it and get out of the way
            button.IsChecked = false;
            HidePanel();
            try { tile.Run?.Invoke(); } catch { }
            return;
        }
        bool want = button.IsChecked == true;
        button.IsEnabled = false;
        try { await tile.SetAsync(want); await Task.Delay(500); }
        finally { await RefreshQuickAsync(); button.IsEnabled = true; }
    }

    // ---------- shortcuts ----------
    private void Cast_Click(object sender, RoutedEventArgs e) { CastToggle.IsChecked = false; HidePanel(); Win32.PressKeys(Win32.VK_LWIN, (byte)'K'); }
}
