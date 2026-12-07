using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Themes;

namespace Nimbus.MenuBar;

/// <summary>
/// The Widget Center: a Control Center for widgets. Every widget switched on in Settings is a tile with a compact summary; a tile
/// expands into the widget's detail view (the same content the widget's own popup has), and each one has a pin that puts it in the
/// menu bar itself. Nothing is pinned by default, so the bar stays clean.
/// </summary>
public sealed class WidgetCenterPopup : BarPopup
{
    private sealed record Def(string Id, string Name, string Glyph, Func<BarPopup> Detail);

    private static readonly Def[] Defs =
    {
        new("cpu", "CPU", "", () => new GlintCpuPopup()),
        new("ram", "RAM", "", () => new GlintRamPopup()),
        new("net", "Network", "", () => new GlintNetPopup()),
        new("weather", "Weather", "", () => new GlintWeatherPopup()),
        new("crypto", "Crypto", "", () => new GlintCryptoPopup()),
        new("currency", "Currency", "", () => new GlintCurrencyPopup()),
        new("day", "Day progress", "", () => new GlintDayProgressPopup()),
        new("ai", "Limites de IA", "", () => new GlintAiPopup()),
    };

    private sealed class Tile
    {
        public Def Def;
        public Border Root;
        public TextBlock Glyph, Value, Sub, Pin;
        public GlintAreaChart Chart;
        public Grid DayBar;
        public StackPanel AiRows;
        public string AiSig;
        public Action Update;
    }

    private readonly StackPanel _root = new() { Margin = new Thickness(14, 14, 14, 12) };
    private readonly List<Tile> _tiles = new();
    private readonly DispatcherTimer _timer;
    private BarPopup _detailHost;
    private Def _detailDef;
    private readonly bool _dark = ThemeManager.IsDark;

    public WidgetCenterPopup() : base(350)
    {
        FallbackCornerRadius = 18;
        Content = _root;
        BuildOverview();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _timer.Tick += (_, _) => Tick();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (_aiSubscribed) { _aiSubscribed = false; AiUsageService.Updated -= OnAiUpdated; }
            DisposeDetail();
        };
    }

    protected override Color GlassTint => _dark ? Color.FromArgb(0x18, 0x1C, 0x1C, 0x1F) : Color.FromArgb(0x28, 0xF5, 0xF5, 0xF7);

    protected override void ApplyGlass()
    {
        base.ApplyGlass();
        Backdrop.SetCorners(Handle, true, null);
    }

    protected override void OnShown()
    {
        SizeToContent = SizeToContent.Height;   // an expanded widget is taller than the grid of tiles
        Tick(force: true);
        _timer.Start();
        if (GlintMetricsService.IsAvailable("ai")) { AiUsageService.Updated += OnAiUpdated; _aiSubscribed = true; }
    }

    private bool _aiSubscribed;
    private void OnAiUpdated() { if (_detailHost == null) foreach (var t in _tiles) if (t.Def.Id == "ai") UpdateTile(t); }

    // ---------------------------------------------------------------- overview

    private static SolidColorBrush B(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private Brush TileBg => _dark ? B(0x17, 0xFF, 0xFF, 0xFF) : B(0x8C, 0xFF, 0xFF, 0xFF);
    private Brush TileEdge => _dark ? B(0x1A, 0xFF, 0xFF, 0xFF) : B(0x12, 0x00, 0x00, 0x00);
    private static Brush AccentBrush => B(0xFF, 0x0A, 0x84, 0xFF);

    private void BuildOverview()
    {
        DisposeDetail();
        _root.Children.Clear();
        _tiles.Clear();

        var title = new TextBlock { Text = Loc.T("Widgets"), FontSize = 15, FontWeight = FontWeights.SemiBold };
        var hint = PopupParts.Small(Loc.T("Click a widget to expand it. Pin the ones you want in the menu bar."));
        hint.FontSize = 11;
        hint.Margin = new Thickness(0, 2, 0, 10);
        _root.Children.Add(title);
        _root.Children.Add(hint);

        var available = Defs.Where(d => GlintMetricsService.IsAvailable(d.Id)).ToList();
        if (available.Count == 0)
        {
            var empty = PopupParts.Small(Loc.T("No widgets are switched on. Turn some on in Settings > GlintBar Widgets."));
            empty.Margin = new Thickness(0, 6, 0, 6);
            _root.Children.Add(empty);
            return;
        }

        var grid = new UniformGrid { Columns = 2 };
        Tile wide = null;
        foreach (var d in available)
        {
            var t = MakeTile(d);
            _tiles.Add(t);
            if (d.Id == "ai") wide = t;   // too much to read in half a row: full width, below the grid
            else grid.Children.Add(t.Root);
        }
        _root.Children.Add(grid);
        if (wide != null) _root.Children.Add(wide.Root);
    }

    private Tile MakeTile(Def d)
    {
        var t = new Tile { Def = d };

        t.Glyph = PopupParts.Glyph(d.Glyph, 12.5);
        t.Glyph.Margin = new Thickness(0, 0, 6, 0);
        var name = new TextBlock { Text = Loc.T(d.Name), FontSize = 11.5, FontWeight = FontWeights.Medium, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(t.Glyph);
        left.Children.Add(name);

        t.Pin = PopupParts.Glyph("", 12);
        var pinHit = new Border { Padding = new Thickness(5, 2, 2, 2), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = t.Pin };
        pinHit.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            GlintMetricsService.SetPinned(d.Id, !GlintMetricsService.IsPinned(d.Id));
            StylePin(t);
        };
        pinHit.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
        StylePin(t);

        var head = PopupParts.Line(left, pinHit);

        t.Value = GlintUi.TabularText("--", 21, FontWeights.SemiBold);
        t.Value.Margin = new Thickness(0, 6, 0, 0);
        t.Sub = new TextBlock { FontSize = 10.5, Opacity = 0.62, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };

        var body = new StackPanel();
        body.Children.Add(head);
        body.Children.Add(t.Value);
        body.Children.Add(t.Sub);

        switch (d.Id)
        {
            case "cpu":
            case "ram":
            case "net":
                t.Chart = new GlintAreaChart(32, GlintUi.HexGood) { Margin = new Thickness(0, 7, 0, 0) };
                body.Children.Add(t.Chart);
                break;
            case "ai":
                t.Value.Visibility = Visibility.Collapsed;
                t.Sub.Visibility = Visibility.Collapsed;
                t.AiRows = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
                body.Children.Add(t.AiRows);
                break;
            case "day":
                t.DayBar = new Grid { Height = 4, Margin = new Thickness(0, 10, 0, 4) };
                t.DayBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                t.DayBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var track = new Border { CornerRadius = new CornerRadius(2), Opacity = 0.9 };
                track.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
                Grid.SetColumnSpan(track, 2);
                var fill = new Border { CornerRadius = new CornerRadius(2), Background = GlintUi.Brush(GlintUi.HexGood) };
                t.DayBar.Children.Add(track);
                t.DayBar.Children.Add(fill);
                body.Children.Add(t.DayBar);
                break;
        }

        t.Root = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = TileBg,
            BorderBrush = TileEdge,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 9),
            Margin = new Thickness(0, 0, 0, 0),
            Cursor = Cursors.Hand,
            Child = body,
            ToolTip = Loc.T("Expand"),
        };
        t.Root.Margin = new Thickness(3);
        t.Root.MouseEnter += (_, _) => t.Root.Opacity = 0.88;
        t.Root.MouseLeave += (_, _) => t.Root.Opacity = 1;
        t.Root.MouseLeftButtonUp += (_, _) => ShowDetail(d);

        t.Update = () => UpdateTile(t);
        return t;
    }

    private void StylePin(Tile t)
    {
        bool pinned = GlintMetricsService.IsPinned(t.Def.Id);
        t.Pin.Foreground = pinned ? AccentBrush : (Brush)FindResource("Brush.Text");
        t.Pin.Opacity = pinned ? 1 : 0.4;
        t.Pin.RenderTransformOrigin = new Point(0.5, 0.5);
        t.Pin.RenderTransform = pinned ? new RotateTransform(0) : new RotateTransform(35);
        t.Pin.ToolTip = Loc.T(pinned ? "Pinned to the menu bar. Click to unpin" : "Pin to the menu bar");
    }

    // ---------------------------------------------------------------- live data

    private void Tick(bool force = false)
    {
        if (_detailHost != null) return;   // the expanded widget refreshes itself

        var svc = GlintMetricsService.Instance;
        svc.SampleFastIfDue(GlintMetricsService.IsAvailable("cpu"), GlintMetricsService.IsAvailable("ram"), GlintMetricsService.IsAvailable("net"), force);
        if (GlintMetricsService.IsAvailable("weather")) svc.EnsureWeatherIfDue();
        if (GlintMetricsService.IsAvailable("crypto")) svc.EnsureCryptoIfDue();
        if (GlintMetricsService.IsAvailable("currency")) svc.EnsureCurrencyIfDue();
        foreach (var t in _tiles) t.Update();
    }

    private static string Signed(double v) => (v >= 0 ? "+" : "") + v.ToString("0.0") + "%";

    private void UpdateTile(Tile t)
    {
        var svc = GlintMetricsService.Instance;
        switch (t.Def.Id)
        {
            case "cpu":
            {
                double cpu = svc.CpuPercent;
                string hex = GlintUi.CpuStatusHex(cpu);
                var hist = svc.GetCpuHistory(out double avg, out double peak);
                t.Value.Text = $"{Math.Round(cpu):0}%";
                t.Glyph.Foreground = GlintUi.Brush(hex);
                t.Sub.Text = $"avg {avg:0}% · peak {peak:0}% · {svc.LogicalCores} cores";
                t.Chart.SetColors(hex);
                t.Chart.Update(hist, 100.0);
                break;
            }
            case "ram":
            {
                double ram = svc.RamPercent;
                string hex = GlintUi.RamStatusHex(ram);
                var hist = svc.GetRamHistory(out _, out _);
                t.Value.Text = $"{Math.Round(ram):0}%";
                t.Glyph.Foreground = GlintUi.Brush(hex);
                t.Sub.Text = $"{svc.RamUsedGb:0.0} / {svc.RamTotalGb:0.0} GB";
                t.Chart.SetColors(hex);
                t.Chart.Update(hist, 100.0);
                break;
            }
            case "net":
            {
                svc.GetNetHistory(out var down, out var up, out double peak);
                t.Value.Text = "↓ " + GlintUi.FormatCompactRate(svc.DownBytesPerSec);
                t.Sub.Text = "↑ " + GlintUi.FormatCompactRate(svc.UpBytesPerSec);
                t.Glyph.Foreground = GlintUi.Brush(GlintUi.HexSky);
                t.Chart.SetColors(GlintUi.HexSky, GlintUi.HexPurple);
                t.Chart.Update(down, Math.Max(64 * 1024, peak * 1.15), up);
                break;
            }
            case "weather":
            {
                var w = svc.GetWeatherSnapshot();
                if (w == null || w.Error != null && w.City == null) { t.Value.Text = "--°"; t.Sub.Text = w?.Error ?? Loc.T("Loading…"); break; }
                var (glyph, colorHex, label) = GlintMetricsService.DescribeWeather(w.WeatherCode);
                bool f = SettingsStore.Current.GlintWeatherFahrenheit;
                t.Glyph.Text = glyph;
                t.Glyph.Foreground = GlintUi.Brush(colorHex);
                t.Value.Text = $"{Math.Round(GlintMetricsService.FormatTempValue(w.TempC, f)):0}°{(f ? "F" : "C")}";
                t.Sub.Text = $"{w.City} · {label}";
                break;
            }
            case "crypto":
            {
                var btc = svc.GetCryptoSnapshot()?.Assets?.FirstOrDefault(a => a.Code == "BTC");
                if (btc == null) { t.Value.Text = "₿ --"; t.Sub.Text = Loc.T("Loading…"); break; }
                t.Value.Text = "₿ " + (btc.PriceUsd >= 1000 ? $"{btc.PriceUsd / 1000.0:0.#}K" : $"{btc.PriceUsd:0}");
                t.Sub.Text = Signed(btc.Change24hPercent) + " · 24h";
                t.Sub.Foreground = GlintUi.Brush(btc.Change24hPercent >= 0 ? GlintUi.HexGood : GlintUi.HexBad);
                t.Sub.Opacity = 0.95;
                break;
            }
            case "currency":
            {
                var snap = svc.GetCurrencySnapshot();
                if (snap?.RatesFromUsd != null && snap.RatesFromUsd.TryGetValue("BRL", out double brl))
                {
                    t.Value.Text = $"R${brl:0.00}";
                    t.Sub.Text = snap.RatesFromUsd.TryGetValue("EUR", out double eur) && eur > 0 ? $"1 USD · €{eur:0.00}" : "1 USD";
                }
                else { t.Value.Text = "R$--"; t.Sub.Text = Loc.T("Loading…"); }
                break;
            }
            case "ai":
            {
                var sig = GlintAiUi.Signature();
                if (sig == t.AiSig) break;
                t.AiSig = sig;
                GlintAiUi.Fill(t.AiRows);
                var worst = AiUsageService.States.Select(x => x.Highest).Where(x => x != null).MaxBy(x => x.Percent);
                t.Glyph.Foreground = worst != null ? GlintUi.Brush(GlintAiUi.StatusHex(worst.Percent)) : (Brush)FindResource("Brush.Text");
                break;
            }
            case "day":
            {
                var dp = GlintMetricsService.GetDayProgress();
                string hex = dp.DayPercent >= 85 ? GlintUi.HexWarn : GlintUi.HexGood;
                t.Value.Text = $"{Math.Round(dp.DayPercent):0}%";
                t.Sub.Text = $"month {dp.MonthPercent:0}% · year {dp.YearPercent:0}%";
                t.Glyph.Foreground = GlintUi.Brush(hex);
                double p = Math.Clamp(dp.DayPercent, 0.5, 100);
                t.DayBar.ColumnDefinitions[0].Width = new GridLength(p, GridUnitType.Star);
                t.DayBar.ColumnDefinitions[1].Width = new GridLength(Math.Max(0.0001, 100 - p), GridUnitType.Star);
                if (t.DayBar.Children[1] is Border fill)
                {
                    fill.Background = GlintUi.Brush(hex);
                    Grid.SetColumn(fill, 0);
                }
                break;
            }
        }
    }

    // ---------------------------------------------------------------- expanded widget

    private void ShowDetail(Def d)
    {
        BarPopup host;
        try { host = d.Detail(); }
        catch { return; }

        DisposeDetail();
        _detailHost = host;
        _detailDef = d;
        // a button inside the widget that closes its popup (Task Manager...) closes the center too; the widget then closes itself
        host.PopupClosed += () => { if (ReferenceEquals(_detailHost, host)) _detailHost = null; CloseMenu(); };

        var content = host.Content as UIElement;
        host.Content = null;

        _root.Children.Clear();
        _tiles.Clear();

        // header: back, and the pin switch
        var back = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        back.Children.Add(PopupParts.Glyph("", 11));
        back.Children.Add(new TextBlock { Text = Loc.T("Widgets"), FontSize = 12.5, FontWeight = FontWeights.Medium, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var backHit = new Border { Padding = new Thickness(6, 4, 8, 4), CornerRadius = new CornerRadius(7), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = back };
        backHit.MouseEnter += (_, _) => backHit.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
        backHit.MouseLeave += (_, _) => backHit.Background = Brushes.Transparent;
        backHit.MouseLeftButtonUp += (_, _) => { BuildOverview(); Tick(force: true); };

        var switchHolder = new ContentControl { Content = PopupParts.Switch(GlintMetricsService.IsPinned(d.Id)), VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, Focusable = false };
        switchHolder.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            GlintMetricsService.SetPinned(d.Id, !GlintMetricsService.IsPinned(d.Id));
            switchHolder.Content = PopupParts.Switch(GlintMetricsService.IsPinned(d.Id));
        };
        var pinLabel = new TextBlock { Text = Loc.T("Pin to bar"), FontSize = 12, Opacity = 0.8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var pinRow = new StackPanel { Orientation = Orientation.Horizontal, ToolTip = Loc.T("Show this widget in the menu bar") };
        pinRow.Children.Add(pinLabel);
        pinRow.Children.Add(switchHolder);

        var header = PopupParts.Line(backHit, pinRow);
        header.Margin = new Thickness(0, -4, 0, 2);
        _root.Children.Add(header);

        if (content != null)
        {
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)(Left + Width / 2), (int)Top)).WorkingArea;
            double scale = Win32.GetScaleForWindow(Handle);
            if (scale <= 0) scale = 1;
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = Math.Max(240, screen.Height / scale - 140),
                Content = content,
            };
            _root.Children.Add(scroll);
            // the widget's own content carries a 14 DIP margin; the center's margin already frames it
            if (content is FrameworkElement fe) fe.Margin = new Thickness(0);
        }
    }

    private void DisposeDetail()
    {
        var host = _detailHost;
        _detailHost = null;
        _detailDef = null;
        if (host == null) return;
        try
        {
            // Its timers stop when its window closes. It was never shown, so closing it is only cleanup.
            host.Close();
        }
        catch { }
    }
}
