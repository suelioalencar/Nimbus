using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nimbus.ActivityMonitor;
using Nimbus.Core;

namespace Nimbus.Widgets;

internal static class Speed
{
    /// <summary>One compact line: an arrow, the number in large digits and a small "Mbps" after it. Fits the width of the widget.</summary>
    public static Grid MetricRow(string arrow, double size, out System.Windows.Documents.Run number)
    {
        number = new System.Windows.Documents.Run("--");
        var unit = new System.Windows.Documents.Run(" Mbps") { FontSize = 12, FontWeight = FontWeights.Normal };
        unit.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.SecondaryText");
        var text = new TextBlock { FontSize = size, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap, Focusable = false };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        text.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Display");
        text.Inlines.Add(number);
        text.Inlines.Add(unit);
        var arrowText = new TextBlock { Text = arrow, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        arrowText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(arrowText);
        var fit = new Viewbox { Child = text, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
        Grid.SetColumn(fit, 1);
        grid.Children.Add(fit);
        return grid;
    }

    /// <summary>Bytes per second as a short "12.3 Mbps" style text (megabits, like speed tests show).</summary>
    public static string Mbps(double bytesPerSecond)
    {
        double mbps = bytesPerSecond * 8 / 1_000_000;
        var c = CultureInfo.CurrentCulture;
        return mbps >= 100 ? mbps.ToString("0", c) : mbps >= 10 ? mbps.ToString("0.0", c) : mbps.ToString("0.00", c);
    }
}

/// <summary>Live download and upload speed of the network adapters, read every 2 seconds from the adapters' own counters (nothing is sent anywhere).</summary>
internal sealed class NetworkWidget : WidgetContent
{
    private readonly TextBlock _title, _name;
    private readonly System.Windows.Documents.Run _down, _up;
    private NetTotals _last = SystemProcesses.Network();
    private DateTime _lastAt = DateTime.UtcNow;

    public override string Kind => "Network";
    public override TimeSpan? Interval => TimeSpan.FromSeconds(2);

    public NetworkWidget(string size) : base(size)
    {
        _title = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        _title.Text = Loc.T("Network");
        _title.VerticalAlignment = VerticalAlignment.Top;
        _name = Label(12, FontWeights.Normal, "Brush.SecondaryText");
        _name.VerticalAlignment = VerticalAlignment.Top;
        _name.HorizontalAlignment = HorizontalAlignment.Right;
        _name.Visibility = IsMedium ? Visibility.Visible : Visibility.Collapsed;

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        stack.Children.Add(Speed.MetricRow("↓", IsMedium ? 34 : 26, out _down));
        var upRow = Speed.MetricRow("↑", IsMedium ? 34 : 26, out _up);
        upRow.Margin = new Thickness(0, 8, 0, 0);
        stack.Children.Add(upRow);

        var root = new Grid { Margin = new Thickness(Pad) };
        root.Children.Add(_title);
        root.Children.Add(_name);
        root.Children.Add(stack);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        var t = SystemProcesses.Network();
        var at = DateTime.UtcNow;
        double dt = Math.Max(0.5, (at - _lastAt).TotalSeconds);
        double down = Math.Max(0, t.BytesIn - _last.BytesIn) / dt, up = Math.Max(0, t.BytesOut - _last.BytesOut) / dt;
        _last = t;
        _lastAt = at;

        string d = Speed.Mbps(down), u = Speed.Mbps(up);
        _down.Text = d;
        _up.Text = u;
        if (IsMedium)
        {
            var net = SystemStatus.GetNetwork();
            _name.Text = net.Connected ? net.Name ?? Loc.T("Connected") : Loc.T("Not connected");
        }
        AccessibleName = Loc.F("Network widget, download {0} megabits per second, upload {1}", d, u);
    }
}

/// <summary>
/// An internet speed test you start by clicking the widget: delay, download and upload speed against Cloudflare's public speed
/// test server (speed.cloudflare.com). It only talks to the internet when you click it, never on its own, and the last result stays
/// until Nimbus closes. See PRIVACY.md.
/// </summary>
internal sealed class SpeedTestWidget : WidgetContent
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static (double Down, double Up, double PingMs, DateTime At)? _result; // shared by every Speed Test widget
    private static bool _running;
    private static string _status = "";

    private readonly TextBlock _title, _ping, _hint;
    private readonly System.Windows.Documents.Run _down, _up;
    private CancellationTokenSource _cts;
    private bool _gone;

    public override string Kind => "SpeedTest";

    public SpeedTestWidget(string size) : base(size)
    {
        _title = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        _title.Text = Loc.T("Speed Test");
        _title.VerticalAlignment = VerticalAlignment.Top;
        _ping = Label(12, FontWeights.SemiBold, "Brush.SecondaryText");
        _ping.VerticalAlignment = VerticalAlignment.Top;
        _ping.HorizontalAlignment = HorizontalAlignment.Right;

        _hint = Label(11, FontWeights.Normal, "Brush.SecondaryText");
        _hint.Margin = new Thickness(0, 8, 0, 0);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        stack.Children.Add(Speed.MetricRow("↓", IsMedium ? 34 : 26, out _down));
        var upRow = Speed.MetricRow("↑", IsMedium ? 34 : 26, out _up);
        upRow.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(upRow);
        stack.Children.Add(_hint);

        var root = new Grid { Margin = new Thickness(Pad) };
        root.Children.Add(_title);
        root.Children.Add(_ping);
        root.Children.Add(stack);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        if (_running) return; // the test shows its own progress
        if (_result is { } r)
        {
            _down.Text = Speed.Mbps(r.Down);
            _up.Text = Speed.Mbps(r.Up);
            _ping.Text = Loc.F("{0} ms", (int)Math.Round(r.PingMs));
            _hint.Text = string.IsNullOrEmpty(_status) ? IsMedium ? Loc.F("Tested {0}. Click to test again", r.At.ToString("t", CultureInfo.CurrentCulture)) : Loc.T("Click to test again") : _status;
            AccessibleName = Loc.F("Speed test widget, download {0} megabits per second, upload {1}, delay {2} milliseconds",
                Speed.Mbps(r.Down), Speed.Mbps(r.Up), (int)Math.Round(r.PingMs));
        }
        else
        {
            _down.Text = "--";
            _up.Text = "--";
            _ping.Text = "";
            _hint.Text = string.IsNullOrEmpty(_status) ? Loc.T("Click to start a speed test") : _status;
            AccessibleName = Loc.T("Speed test widget, click to start");
        }
    }

    public override void OnClick()
    {
        if (_running) return;
        _running = true;
        _status = "";
        _cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        _ = RunAsync(_cts.Token);
    }

    public override void Dispose() { _gone = true; try { _cts?.Cancel(); } catch { } }

    private void Show(string hint) { if (!_gone) _hint.Text = hint; }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            Show(Loc.T("Measuring delay…"));
            var pings = new List<double>();
            for (int i = 0; i < 4; i++)
            {
                var sw = Stopwatch.StartNew();
                using (var resp = await Http.GetAsync("https://speed.cloudflare.com/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, ct)) resp.EnsureSuccessStatusCode();
                if (i > 0) pings.Add(sw.Elapsed.TotalMilliseconds); // the first request also sets up the connection
            }
            double ping = pings.Min();

            Show(Loc.T("Testing download…"));
            double down = await DownloadAsync(ct);

            Show(Loc.T("Testing upload…"));
            double up = await UploadAsync(ct);

            _result = (down, up, ping, DateTime.Now);
            _status = "";
        }
        catch (Exception) when (!_gone)
        {
            _status = Loc.T("Test failed. Click to retry");
        }
        catch { }
        finally { _running = false; if (!_gone) Update(DateTime.Now); }
    }

    /// <summary>Downloads up to 25 MB (or stops after 8 s) and returns bytes per second.</summary>
    private static async Task<double> DownloadAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long total = 0;
        using var resp = await Http.GetAsync("https://speed.cloudflare.com/__down?bytes=25000000", HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var buf = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(buf, ct)) > 0)
        {
            total += n;
            if (sw.Elapsed.TotalSeconds >= 8) break;
        }
        return total / Math.Max(0.05, sw.Elapsed.TotalSeconds);
    }

    /// <summary>Uploads 8 MB of zeros and returns bytes per second.</summary>
    private static async Task<double> UploadAsync(CancellationToken ct)
    {
        var data = new byte[8_000_000];
        var sw = Stopwatch.StartNew();
        using var resp = await Http.PostAsync("https://speed.cloudflare.com/__up", new ByteArrayContent(data), ct);
        resp.EnsureSuccessStatusCode();
        return data.Length / Math.Max(0.05, sw.Elapsed.TotalSeconds);
    }
}

/// <summary>How long Windows has been running (days, hours, minutes). Medium adds the time of the last start.</summary>
internal sealed class UptimeWidget : WidgetContent
{
    private readonly TextBlock _title, _value, _since;
    private string _shown;

    public override string Kind => "Uptime";

    public UptimeWidget(string size) : base(size)
    {
        _title = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        _title.Text = Loc.T("Uptime");
        _title.VerticalAlignment = VerticalAlignment.Top;
        _value = Label(IsMedium ? 48 : 34, FontWeights.SemiBold, display: true);
        _value.TextTrimming = TextTrimming.None;
        _since = Label(12, FontWeights.Normal, "Brush.SecondaryText");
        _since.Margin = new Thickness(0, 2, 0, 0);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        stack.Children.Add(Fit(_value));
        if (IsMedium) stack.Children.Add(_since);

        var root = new Grid { Margin = new Thickness(Pad) };
        root.Children.Add(_title);
        root.Children.Add(stack);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        string key = ((int)up.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        if (key == _shown) return;
        _shown = key;

        string text = up.TotalDays >= 1 ? Loc.F("{0}d {1}h", (int)up.TotalDays, up.Hours) : Loc.F("{0}h {1}m", (int)up.TotalHours, up.Minutes);
        _value.Text = text;
        _since.Text = Loc.F("Since {0}", (now - up).ToString("g", CultureInfo.CurrentCulture));
        AccessibleName = Loc.F("Uptime widget, {0}", text);
    }
}
