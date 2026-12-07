using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Nimbus.Core;

namespace Nimbus.Widgets;

/// <summary>One day of the forecast.</summary>
internal sealed record WeatherDay(DateTime Date, int Code, double High, double Low);

/// <summary>What the weather widget shows for one place.</summary>
internal sealed record WeatherReport(string Place, double Temp, int Code, bool IsDay, List<WeatherDay> Days, DateTime At);

/// <summary>
/// Weather from Open-Meteo (open-meteo.com): free, no account and no key. Only the city name you typed goes to its geocoding
/// service, then the coordinates it returned go to the forecast service. Results are cached for 20 minutes and shared by every
/// Weather widget. See PRIVACY.md.
/// </summary>
internal static class WeatherService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly Dictionary<string, (string Place, double Lat, double Lon)> Places = new(StringComparer.OrdinalIgnoreCase);
    private static (string City, bool F, WeatherReport Report)? _cached;
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(20);

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Nimbus");
        return c;
    }

    /// <summary>Fahrenheit where the region does not use metric (the United States, Liberia, Myanmar).</summary>
    public static bool UseFahrenheit()
    {
        switch (SettingsStore.Current.WeatherUnits)
        {
            case "Metric": return false;
            case "Imperial": return true;
        }
        try { return !new RegionInfo(CultureInfo.CurrentCulture.Name).IsMetric; } catch { return false; }
    }

    public static WeatherReport Cached(string city, bool fahrenheit) =>
        _cached is { } c && c.City.Equals(city, StringComparison.OrdinalIgnoreCase) && c.F == fahrenheit ? c.Report : null;

    public static async Task<WeatherReport> FetchAsync(string city, bool fahrenheit, CancellationToken ct)
    {
        if (!Places.TryGetValue(city, out var place))
        {
            string url = "https://geocoding-api.open-meteo.com/v1/search?count=1&format=json&language=" +
                         Uri.EscapeDataString(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName) + "&name=" + Uri.EscapeDataString(city);
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                throw new KeyNotFoundException("city not found");
            var r = results[0];
            place = (r.GetProperty("name").GetString() ?? city, r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble());
            Places[city] = place;
        }

        string f = "https://api.open-meteo.com/v1/forecast?timezone=auto&forecast_days=4" +
                   "&current=temperature_2m,weather_code,is_day&daily=weather_code,temperature_2m_max,temperature_2m_min" +
                   "&temperature_unit=" + (fahrenheit ? "fahrenheit" : "celsius") +
                   "&latitude=" + place.Lat.ToString("0.####", CultureInfo.InvariantCulture) +
                   "&longitude=" + place.Lon.ToString("0.####", CultureInfo.InvariantCulture);
        using var fdoc = JsonDocument.Parse(await Http.GetStringAsync(f, ct));
        var root = fdoc.RootElement;
        var cur = root.GetProperty("current");
        var daily = root.GetProperty("daily");
        var days = new List<WeatherDay>();
        int n = daily.GetProperty("time").GetArrayLength();
        for (int i = 0; i < n; i++)
            days.Add(new WeatherDay(
                DateTime.ParseExact(daily.GetProperty("time")[i].GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                daily.GetProperty("weather_code")[i].GetInt32(),
                daily.GetProperty("temperature_2m_max")[i].GetDouble(),
                daily.GetProperty("temperature_2m_min")[i].GetDouble()));

        var report = new WeatherReport(place.Place, cur.GetProperty("temperature_2m").GetDouble(), cur.GetProperty("weather_code").GetInt32(),
            cur.GetProperty("is_day").GetInt32() == 1, days, DateTime.Now);
        _cached = (city, fahrenheit, report);
        return report;
    }

    /// <summary>A WMO weather code as a symbol.</summary>
    public static string Symbol(int code, bool day = true) => code switch
    {
        0 => day ? "☀" : "☾",
        1 or 2 => "⛅",
        3 => "☁",
        45 or 48 => "🌫",
        >= 51 and <= 57 => "🌦",
        >= 61 and <= 67 or >= 80 and <= 82 => "🌧",
        >= 71 and <= 77 or 85 or 86 => "❄",
        >= 95 => "⛈",
        _ => "☁",
    };

    public static string Describe(int code) => code switch
    {
        0 => Loc.T("Clear"),
        1 => Loc.T("Mostly clear"),
        2 => Loc.T("Partly cloudy"),
        3 => Loc.T("Overcast"),
        45 or 48 => Loc.T("Fog"),
        >= 51 and <= 57 => Loc.T("Drizzle"),
        >= 61 and <= 67 => Loc.T("Rain"),
        >= 71 and <= 77 => Loc.T("Snow"),
        >= 80 and <= 82 => Loc.T("Showers"),
        85 or 86 => Loc.T("Snow showers"),
        >= 95 => Loc.T("Thunderstorm"),
        _ => Loc.T("Cloudy"),
    };
}

/// <summary>
/// The weather for the city set in Settings → Desktop → Widgets: temperature, conditions, today's high and low.
/// Medium adds the next three days. Click to refresh. It asks the internet at most every 20 minutes, and only while a Weather widget is on the desktop.
/// </summary>
internal sealed class WeatherWidget : WidgetContent
{
    private readonly TextBlock _city, _symbol, _temp, _cond, _range;
    private readonly StackPanel _days = new() { Orientation = Orientation.Horizontal };
    private CancellationTokenSource _cts;
    private DateTime _lastTry = DateTime.MinValue;
    private bool _fetching, _failed, _gone;
    private string _shown;

    public override string Kind => "Weather";
    public override TimeSpan? Interval => TimeSpan.FromMinutes(1);

    public WeatherWidget(string size) : base(size)
    {
        _city = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        _city.VerticalAlignment = VerticalAlignment.Top;
        _symbol = Label(IsMedium ? 34 : 28, FontWeights.Normal);
        _symbol.FontFamily = new System.Windows.Media.FontFamily("Segoe UI Emoji, Segoe UI Symbol");
        _symbol.TextTrimming = TextTrimming.None;
        _symbol.HorizontalAlignment = HorizontalAlignment.Right;
        _symbol.VerticalAlignment = VerticalAlignment.Top;

        _temp = Label(IsMedium ? 52 : 44, FontWeights.SemiBold, display: true);
        _temp.TextTrimming = TextTrimming.None;
        _cond = Label(13, FontWeights.SemiBold);
        _range = Label(12, FontWeights.Normal, "Brush.SecondaryText");

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        info.Children.Add(Fit(_temp));
        info.Children.Add(_cond);
        info.Children.Add(_range);

        var root = new Grid { Margin = new Thickness(Pad) };
        if (IsMedium)
        {
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _days.VerticalAlignment = VerticalAlignment.Bottom;
            _days.Margin = new Thickness(16, 0, 0, 2);
            Grid.SetColumn(_days, 1);
            root.Children.Add(_days);
        }
        root.Children.Add(_city);
        root.Children.Add(_symbol);
        root.Children.Add(info);
        Root = root;
    }

    public override void Update(DateTime now)
    {
        string city = (SettingsStore.Current.WeatherCity ?? "").Trim();
        bool f = WeatherService.UseFahrenheit();
        if (city.Length == 0) { ShowMessage(Loc.T("Weather"), Loc.T("Set a city in Settings → Widgets")); return; }

        var report = WeatherService.Cached(city, f);
        bool stale = report == null || now - report.At > WeatherService.MaxAge;
        // After a failure wait 2 minutes before asking again, so a missing connection does not turn into a request storm.
        if (stale && !_fetching && now - _lastTry > TimeSpan.FromMinutes(_failed ? 2 : 0.1)) Start(city, f);

        if (report == null) { ShowMessage(city, _failed ? Loc.T("Weather unavailable. Click to retry") : Loc.T("Loading…")); return; }
        Show(report, f);
    }

    public override void OnClick()
    {
        if (_fetching) return;
        string city = (SettingsStore.Current.WeatherCity ?? "").Trim();
        if (city.Length > 0) Start(city, WeatherService.UseFahrenheit());
    }

    public override void Dispose() { _gone = true; try { _cts?.Cancel(); } catch { } }

    private async void Start(string city, bool f)
    {
        _fetching = true;
        _lastTry = DateTime.Now;
        _cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await WeatherService.FetchAsync(city, f, _cts.Token); _failed = false; }
        catch { _failed = true; }
        finally { _fetching = false; _shown = null; if (!_gone) Update(DateTime.Now); }
    }

    private void ShowMessage(string title, string text)
    {
        string key = title + "|" + text;
        if (key == _shown) return;
        _shown = key;
        _city.Text = title;
        _symbol.Text = "";
        _temp.Text = "--";
        _cond.Text = text;
        _cond.TextWrapping = TextWrapping.Wrap;
        _range.Text = "";
        _days.Children.Clear();
        AccessibleName = Loc.T("Weather widget") + ", " + text;
    }

    private void Show(WeatherReport r, bool f)
    {
        string key = r.At.Ticks + "|" + f + "|" + Loc.Current;
        if (key == _shown) return;
        _shown = key;
        var c = CultureInfo.CurrentCulture;
        string deg = "°";
        string T(double v) => Math.Round(v).ToString("0", c) + deg;

        _city.Text = r.Place;
        _symbol.Text = WeatherService.Symbol(r.Code, r.IsDay);
        _temp.Text = T(r.Temp);
        _cond.Text = WeatherService.Describe(r.Code);
        _cond.TextWrapping = TextWrapping.NoWrap;
        var today = r.Days.FirstOrDefault();
        _range.Text = today == null ? "" : Loc.F("H: {0}  L: {1}", T(today.High), T(today.Low));

        _days.Children.Clear();
        if (IsMedium)
        {
            foreach (var d in r.Days.Skip(1).Take(3))
            {
                var col = new StackPanel { Margin = new Thickness(10, 0, 0, 0), MinWidth = 40 };
                var name = Label(11, FontWeights.SemiBold, "Brush.SecondaryText");
                name.Text = d.Date.ToString("ddd", c);
                name.HorizontalAlignment = HorizontalAlignment.Center;
                var sym = Label(20, FontWeights.Normal);
                sym.FontFamily = _symbol.FontFamily;
                sym.TextTrimming = TextTrimming.None;
                sym.Text = WeatherService.Symbol(d.Code);
                sym.HorizontalAlignment = HorizontalAlignment.Center;
                var hl = Label(11, FontWeights.Normal, "Brush.SecondaryText");
                hl.Text = T(d.High) + " " + T(d.Low);
                hl.HorizontalAlignment = HorizontalAlignment.Center;
                col.Children.Add(name); col.Children.Add(sym); col.Children.Add(hl);
                _days.Children.Add(col);
            }
        }

        AccessibleName = Loc.F("Weather widget, {0}, {1}, {2}", r.Place, T(r.Temp), WeatherService.Describe(r.Code));
    }
}
