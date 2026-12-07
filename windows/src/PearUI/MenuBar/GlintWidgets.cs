using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PearUI.Core;
using PearUI.OpenPixel;

namespace PearUI.MenuBar;

// ============================================================================
// 1. GlintMetricsService — shared live telemetry + demand-driven zero-key APIs
// ============================================================================

public sealed class GlintMetricsService
{
    public static GlintMetricsService Instance { get; } = new();

    public static event Action GlintSettingsChanged;
    public static void NotifyGlintSettingsChanged() => GlintSettingsChanged?.Invoke();

    /// <summary>Widget ids, in the order the Widget Center lists them.</summary>
    public static readonly string[] WidgetIds = { "cpu", "ram", "net", "weather", "crypto", "currency", "day", "ai" };

    /// <summary>The widget is switched on in Settings (so it shows up in the Widget Center) and the widget feature is on.</summary>
    public static bool IsAvailable(string id)
    {
        var s = SettingsStore.Current;
        if (!s.GlintWidgetsEnabled) return false;
        return id switch
        {
            "cpu" => s.GlintShowCpu,
            "ram" => s.GlintShowRam,
            "net" => s.GlintShowNetwork,
            "weather" => s.GlintShowWeather,
            "crypto" => s.GlintShowCrypto,
            "currency" => s.GlintShowCurrency,
            "day" => s.GlintShowDayProgress,
            "ai" => s.GlintShowAi,
            _ => false,
        };
    }

    public static bool IsPinned(string id) => SettingsStore.Current.GlintPinned?.Contains(id) == true;

    /// <summary>Shown in the menu bar itself: available and pinned.</summary>
    public static bool IsOnBar(string id) => IsAvailable(id) && IsPinned(id);

    /// <summary>Pins or unpins a widget, saves, and refreshes every bar at once.</summary>
    public static void SetPinned(string id, bool pinned)
    {
        var s = SettingsStore.Current;
        var list = new List<string>(s.GlintPinned ?? new());
        if (pinned) { if (!list.Contains(id)) list.Add(id); }
        else list.RemoveAll(x => x == id);
        s.GlintPinned = list;
        SettingsStore.Save(raiseEvent: false);
        NotifyGlintSettingsChanged();
    }

    public event Action TelemetryUpdated;
    public event Action WeatherUpdated;
    public event Action CryptoUpdated;
    public event Action CurrencyUpdated;

    public const int HistoryCapacity = 60;

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PearUI-GlintBar/1.0");
        return client;
    }

    private readonly object _gate = new();

    // --- Ring buffers ---
    private readonly double[] _cpuRing = new double[HistoryCapacity];
    private int _cpuHead;
    private int _cpuCount;

    private readonly double[] _ramRing = new double[HistoryCapacity];
    private int _ramHead;
    private int _ramCount;

    private readonly double[] _netDownRing = new double[HistoryCapacity];
    private readonly double[] _netUpRing = new double[HistoryCapacity];
    private int _netHead;
    private int _netCount;

    // --- Fast telemetry snapshots ---
    private DateTimeOffset _lastFastSample = DateTimeOffset.MinValue;
    private bool _hasNetBaseline;
    private DateTimeOffset _lastNetTimestamp;
    private readonly Dictionary<string, (long Rx, long Tx)> _prevAdapterBytes = new(StringComparer.Ordinal);

    public double CpuPercent { get; private set; }
    public double RamPercent { get; private set; }
    public double RamUsedGb { get; private set; }
    public double RamTotalGb { get; private set; }
    public double RamAvailableGb => Math.Max(0, RamTotalGb - RamUsedGb);
    public int LogicalCores => Environment.ProcessorCount;
    public TimeSpan Uptime => TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64));

    public double DownBytesPerSec { get; private set; }
    public double UpBytesPerSec { get; private set; }
    public long SessionDownBytes { get; private set; }
    public long SessionUpBytes { get; private set; }
    public List<NetAdapterSnapshot> ActiveAdapters { get; private set; } = new();

    // --- Weather ---
    private static readonly TimeSpan WeatherCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan GeoCacheTtl = TimeSpan.FromMinutes(30);
    private string _cachedCityQuery = "";
    private (string City, string Region, double Lat, double Lon, DateTimeOffset At)? _geoCache;
    private WeatherSnapshot _weather;
    private int _weatherInFlight;

    // --- Crypto ---
    private static readonly TimeSpan CryptoPollInterval = TimeSpan.FromSeconds(60);
    private CryptoSnapshot _crypto;
    private int _cryptoInFlight;

    // --- Currency ---
    private static readonly TimeSpan CurrencyCacheTtl = TimeSpan.FromHours(6);
    private CurrencySnapshot _currency;
    private int _currencyInFlight;

    private GlintMetricsService() { }

    public sealed record ProcessRamInfo(string Name, long WorkingSetBytes, double Gb, double SharePercent);

    public sealed record NetAdapterSnapshot(
        string Id,
        string Name,
        string Description,
        NetworkInterfaceType Type,
        long LinkSpeedBps,
        double DownBytesPerSec,
        double UpBytesPerSec);

    public sealed record HourlyWeatherPoint(DateTime Time, double TempC, int Code);

    public sealed record DailyWeatherPoint(DateTime Date, int Code, double MaxC, double MinC);

    public sealed record WeatherSnapshot(
        string City,
        string Region,
        double TempC,
        double FeelsLikeC,
        int Humidity,
        double WindKmh,
        int WeatherCode,
        List<HourlyWeatherPoint> Hourly,
        List<DailyWeatherPoint> Daily,
        DateTimeOffset FetchedAt,
        string Error = null);

    public sealed record CryptoAsset(
        string Symbol,
        string Code,
        string Name,
        double PriceUsd,
        double Change24hPercent,
        double High24hUsd,
        double Low24hUsd);

    public sealed record CryptoSnapshot(
        List<CryptoAsset> Assets,
        DateTimeOffset FetchedAt,
        string Error = null);

    public sealed record CurrencySnapshot(
        Dictionary<string, double> RatesFromUsd,
        DateTimeOffset FetchedAt,
        string Source,
        string Error = null);

    // -------------------- Fast telemetry --------------------

    public void SampleFastIfDue(bool needCpu, bool needRam, bool needNet, bool force = false)
    {
        if (!needCpu && !needRam && !needNet) return;

        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!force && (now - _lastFastSample).TotalMilliseconds < 1500)
                return;
            _lastFastSample = now;

            if (needCpu)
            {
                double cpu = SystemMetricsService.GetCpuPercent();
                CpuPercent = cpu;
                PushRing(_cpuRing, ref _cpuHead, ref _cpuCount, cpu);
            }

            if (needRam)
            {
                var mem = SystemMetricsService.GetMemoryInfo();
                RamUsedGb = mem.UsedGb;
                RamTotalGb = mem.TotalGb;
                RamPercent = mem.TotalGb > 0 ? Math.Clamp(mem.UsedGb / mem.TotalGb * 100.0, 0, 100) : mem.Percent;
                PushRing(_ramRing, ref _ramHead, ref _ramCount, RamPercent);
            }

            if (needNet)
            {
                SampleNetworkLocked(now);
            }
        }

        TelemetryUpdated?.Invoke();
    }

    public double[] GetCpuHistory(out double avg, out double peak)
    {
        lock (_gate) return ReadRing(_cpuRing, _cpuHead, _cpuCount, out avg, out peak);
    }

    public double[] GetRamHistory(out double avg, out double peak)
    {
        lock (_gate) return ReadRing(_ramRing, _ramHead, _ramCount, out avg, out peak);
    }

    public void GetNetHistory(out double[] down, out double[] up, out double peak)
    {
        lock (_gate)
        {
            down = ReadRing(_netDownRing, _netHead, _netCount, out _, out double pDown);
            up = ReadRing(_netUpRing, _netHead, _netCount, out _, out double pUp);
            peak = Math.Max(pDown, pUp);
        }
    }

    public static List<ProcessRamInfo> GetTopRamProcesses(int count = 5)
    {
        var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        double totalPhysBytes = 0;
        try
        {
            var mem = SystemMetricsService.GetMemoryInfo();
            totalPhysBytes = mem.TotalGb * 1024.0 * 1024.0 * 1024.0;
        }
        catch { }

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    using (proc)
                    {
                        string name = proc.ProcessName;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        long ws = proc.WorkingSet64;
                        if (ws <= 0) continue;
                        totals.TryGetValue(name, out long prev);
                        totals[name] = prev + ws;
                    }
                }
                catch { }
            }
        }
        catch { }

        return totals
            .OrderByDescending(kv => kv.Value)
            .Take(Math.Max(1, count))
            .Select(kv =>
            {
                double gb = kv.Value / (1024.0 * 1024.0 * 1024.0);
                double share = totalPhysBytes > 0 ? Math.Clamp(kv.Value / totalPhysBytes * 100.0, 0, 100) : 0;
                return new ProcessRamInfo(kv.Key, kv.Value, gb, share);
            })
            .ToList();
    }

    private void SampleNetworkLocked(DateTimeOffset now)
    {
        var adapters = new List<NetAdapterSnapshot>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        double totalDownRate = 0;
        double totalUpRate = 0;
        long totalDeltaRx = 0;
        long totalDeltaTx = 0;

        double dt = _hasNetBaseline ? Math.Max(0.25, (now - _lastNetTimestamp).TotalSeconds) : 1.0;

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                    var stats = nic.GetIPStatistics();
                    long rx = Math.Max(0, stats.BytesReceived);
                    long tx = Math.Max(0, stats.BytesSent);
                    seenIds.Add(nic.Id);

                    double downRate = 0;
                    double upRate = 0;

                    if (_hasNetBaseline && _prevAdapterBytes.TryGetValue(nic.Id, out var prev))
                    {
                        long dRx = rx >= prev.Rx ? rx - prev.Rx : 0;
                        long dTx = tx >= prev.Tx ? tx - prev.Tx : 0;
                        downRate = dRx / dt;
                        upRate = dTx / dt;
                        totalDeltaRx += dRx;
                        totalDeltaTx += dTx;
                    }

                    _prevAdapterBytes[nic.Id] = (rx, tx);
                    totalDownRate += downRate;
                    totalUpRate += upRate;

                    adapters.Add(new NetAdapterSnapshot(
                        nic.Id,
                        nic.Name,
                        nic.Description,
                        nic.NetworkInterfaceType,
                        nic.Speed,
                        downRate,
                        upRate));
                }
                catch { }
            }
        }
        catch { }

        foreach (var stale in _prevAdapterBytes.Keys.Where(id => !seenIds.Contains(id)).ToList())
            _prevAdapterBytes.Remove(stale);

        if (_hasNetBaseline)
        {
            SessionDownBytes += totalDeltaRx;
            SessionUpBytes += totalDeltaTx;
            DownBytesPerSec = totalDownRate;
            UpBytesPerSec = totalUpRate;
        }
        else
        {
            _hasNetBaseline = true;
            DownBytesPerSec = 0;
            UpBytesPerSec = 0;
        }

        _lastNetTimestamp = now;
        ActiveAdapters = adapters
            .OrderByDescending(a => a.DownBytesPerSec + a.UpBytesPerSec)
            .ThenByDescending(a => a.LinkSpeedBps)
            .ToList();

        PushRing(_netDownRing, ref _netHead, ref _netCount, DownBytesPerSec);
        PushRing(_netUpRing, ref _netHead, ref _netCount, UpBytesPerSec);
    }

    private static void PushRing(double[] ring, ref int head, ref int count, double value)
    {
        ring[head] = value;
        head = (head + 1) % HistoryCapacity;
        if (count < HistoryCapacity) count++;
    }

    private static double[] ReadRing(double[] ring, int head, int count, out double avg, out double peak)
    {
        var arr = new double[HistoryCapacity];
        if (count == 0)
        {
            avg = 0;
            peak = 0;
            return arr;
        }

        double sum = 0;
        double max = 0;
        int start = (head - count + HistoryCapacity) % HistoryCapacity;
        int offset = HistoryCapacity - count;
        for (int i = 0; i < count; i++)
        {
            double v = ring[(start + i) % HistoryCapacity];
            arr[offset + i] = v;
            sum += v;
            if (v > max) max = v;
        }
        avg = sum / count;
        peak = max;
        return arr;
    }

    // -------------------- Weather (Open-Meteo) --------------------

    public WeatherSnapshot GetWeatherSnapshot()
    {
        lock (_gate) return _weather;
    }

    public void EnsureWeatherIfDue(bool force = false)
    {
        string desiredCity = (SettingsStore.Current.GlintWeatherCity ?? "").Trim();
        lock (_gate)
        {
            bool cityChanged = !string.Equals(_cachedCityQuery, desiredCity, StringComparison.OrdinalIgnoreCase);
            if (!force && !cityChanged && _weather != null &&
                string.IsNullOrEmpty(_weather.Error) &&
                DateTimeOffset.UtcNow - _weather.FetchedAt < WeatherCacheTtl)
            {
                return;
            }
            if (cityChanged)
            {
                _geoCache = null;
                _cachedCityQuery = desiredCity;
            }
        }

        if (Interlocked.CompareExchange(ref _weatherInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var snap = await FetchWeatherCoreAsync(desiredCity).ConfigureAwait(false);
                lock (_gate) _weather = snap;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _weather = _weather != null
                        ? _weather with { Error = ex.Message }
                        : new WeatherSnapshot(
                            string.IsNullOrWhiteSpace(desiredCity) ? "Weather" : desiredCity,
                            "", 0, 0, 0, 0, 3, new(), new(), DateTimeOffset.UtcNow, ex.Message);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _weatherInFlight, 0);
                WeatherUpdated?.Invoke();
            }
        });
    }

    private async Task<(string City, string Region, double Lat, double Lon)> ResolveLocationAsync(string desiredCity)
    {
        lock (_gate)
        {
            if (_geoCache is { } g &&
                string.Equals(_cachedCityQuery, desiredCity, StringComparison.OrdinalIgnoreCase) &&
                DateTimeOffset.UtcNow - g.At < GeoCacheTtl)
            {
                return (g.City, g.Region, g.Lat, g.Lon);
            }
        }

        (string City, string Region, double Lat, double Lon) resolved;

        if (!string.IsNullOrWhiteSpace(desiredCity))
        {
            string url = "https://geocoding-api.open-meteo.com/v1/search?name=" +
                         Uri.EscapeDataString(desiredCity) + "&count=1&format=json";
            string json = await Http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out var results) && results.GetArrayLength() > 0)
            {
                var r = results[0];
                string name = r.TryGetProperty("name", out var n) ? n.GetString() : desiredCity;
                string country = r.TryGetProperty("country", out var c) ? c.GetString() : "";
                double lat = r.GetProperty("latitude").GetDouble();
                double lon = r.GetProperty("longitude").GetDouble();
                resolved = (name ?? desiredCity, country ?? "", lat, lon);
            }
            else
            {
                throw new InvalidOperationException($"City '{desiredCity}' not found.");
            }
        }
        else
        {
            resolved = await AutoDetectLocationAsync().ConfigureAwait(false);
        }

        lock (_gate)
        {
            _cachedCityQuery = desiredCity;
            _geoCache = (resolved.City, resolved.Region, resolved.Lat, resolved.Lon, DateTimeOffset.UtcNow);
        }

        return resolved;
    }

    private static async Task<(string City, string Region, double Lat, double Lon)> AutoDetectLocationAsync()
    {
        try
        {
            string json = await Http.GetStringAsync("https://ipwho.is/").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool ok = !root.TryGetProperty("success", out var succ) || succ.ValueKind != JsonValueKind.False;
            if (ok && root.TryGetProperty("latitude", out var latEl) && root.TryGetProperty("longitude", out var lonEl))
            {
                string city = root.TryGetProperty("city", out var c) ? c.GetString() : "";
                string country = root.TryGetProperty("country", out var co) ? co.GetString() : "";
                if (TryGetDouble(latEl, out double lat) && TryGetDouble(lonEl, out double lon))
                    return (string.IsNullOrWhiteSpace(city) ? "Local" : city, country ?? "", lat, lon);
            }
        }
        catch { }

        try
        {
            string json = await Http.GetStringAsync("https://get.geojs.io/v1/ip/geo.json").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("latitude", out var latEl) && root.TryGetProperty("longitude", out var lonEl) &&
                TryGetDouble(latEl, out double lat) && TryGetDouble(lonEl, out double lon))
            {
                string city = root.TryGetProperty("city", out var c) ? c.GetString() : "";
                string country = root.TryGetProperty("country", out var co) ? co.GetString() : "";
                return (string.IsNullOrWhiteSpace(city) ? "Local" : city, country ?? "", lat, lon);
            }
        }
        catch { }

        return ("São Paulo", "Brazil", -23.55, -46.63);
    }

    private async Task<WeatherSnapshot> FetchWeatherCoreAsync(string desiredCity)
    {
        var loc = await ResolveLocationAsync(desiredCity).ConfigureAwait(false);
        string url = string.Format(
            CultureInfo.InvariantCulture,
            "https://api.open-meteo.com/v1/forecast?latitude={0:0.####}&longitude={1:0.####}&current=temperature_2m,apparent_temperature,relative_humidity_2m,wind_speed_10m,weather_code&hourly=temperature_2m,weather_code&daily=weather_code,temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=5",
            loc.Lat, loc.Lon);

        string json = await Http.GetStringAsync(url).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var cur = root.GetProperty("current");

        double tempC = cur.GetProperty("temperature_2m").GetDouble();
        double feelsC = cur.TryGetProperty("apparent_temperature", out var fl) ? fl.GetDouble() : tempC;
        int humidity = cur.TryGetProperty("relative_humidity_2m", out var hm) ? (int)Math.Round(hm.GetDouble()) : 0;
        double windKmh = cur.TryGetProperty("wind_speed_10m", out var wn) ? wn.GetDouble() : 0;
        int code = cur.TryGetProperty("weather_code", out var wc) ? wc.GetInt32() : 0;

        DateTime currentLocalTime = DateTime.Now;
        if (cur.TryGetProperty("time", out var curTimeEl) &&
            DateTime.TryParse(curTimeEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedCur))
        {
            currentLocalTime = parsedCur;
        }

        var hourlyList = new List<HourlyWeatherPoint>();
        if (root.TryGetProperty("hourly", out var hourly))
        {
            var times = hourly.GetProperty("time");
            var temps = hourly.GetProperty("temperature_2m");
            var codes = hourly.GetProperty("weather_code");
            int len = Math.Min(times.GetArrayLength(), Math.Min(temps.GetArrayLength(), codes.GetArrayLength()));
            for (int i = 0; i < len; i++)
            {
                if (!DateTime.TryParse(times[i].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                    continue;
                if (dt < currentLocalTime) continue;
                hourlyList.Add(new HourlyWeatherPoint(dt, temps[i].GetDouble(), codes[i].GetInt32()));
                if (hourlyList.Count >= 6) break;
            }
        }

        var dailyList = new List<DailyWeatherPoint>();
        if (root.TryGetProperty("daily", out var daily))
        {
            var times = daily.GetProperty("time");
            var codes = daily.GetProperty("weather_code");
            var maxs = daily.GetProperty("temperature_2m_max");
            var mins = daily.GetProperty("temperature_2m_min");
            int len = Math.Min(times.GetArrayLength(), Math.Min(codes.GetArrayLength(), Math.Min(maxs.GetArrayLength(), mins.GetArrayLength())));
            for (int i = 0; i < len; i++)
            {
                if (!DateTime.TryParseExact(times[i].GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                    continue;
                dailyList.Add(new DailyWeatherPoint(dt, codes[i].GetInt32(), maxs[i].GetDouble(), mins[i].GetDouble()));
            }
        }

        return new WeatherSnapshot(loc.City, loc.Region, tempC, feelsC, humidity, windKmh, code, hourlyList, dailyList, DateTimeOffset.UtcNow);
    }

    public static (string Glyph, string ColorHex, string Label) DescribeWeather(int code) => code switch
    {
        0 => ("\uE706", "#F5A524", "Clear"),
        1 => ("\uE706", "#F5A524", "Mostly Clear"),
        2 => ("\uE753", "#94A3B8", "Partly Cloudy"),
        3 => ("\uE753", "#94A3B8", "Overcast"),
        45 or 48 => ("\uE753", "#94A3B8", "Fog"),
        >= 51 and <= 57 => ("\uEB42", "#38BDF8", "Drizzle"),
        >= 61 and <= 67 or >= 80 and <= 82 => ("\uEB42", "#38BDF8", "Rain"),
        >= 71 and <= 77 or 85 or 86 => ("\uE9CA", "#38BDF8", "Snow"),
        >= 95 => ("\uE945", "#A78BFA", "Storm"),
        _ => ("\uE753", "#94A3B8", "Cloudy"),
    };

    public static double FormatTempValue(double tempC, bool fahrenheit) =>
        fahrenheit ? tempC * 9.0 / 5.0 + 32.0 : tempC;

    // -------------------- Crypto (Binance public API) --------------------

    public CryptoSnapshot GetCryptoSnapshot()
    {
        lock (_gate) return _crypto;
    }

    public void EnsureCryptoIfDue(bool force = false)
    {
        lock (_gate)
        {
            if (!force && _crypto != null &&
                string.IsNullOrEmpty(_crypto.Error) &&
                DateTimeOffset.UtcNow - _crypto.FetchedAt < CryptoPollInterval)
            {
                return;
            }
        }

        if (Interlocked.CompareExchange(ref _cryptoInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var snap = await FetchCryptoCoreAsync().ConfigureAwait(false);
                lock (_gate) _crypto = snap;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _crypto = _crypto != null
                        ? _crypto with { Error = ex.Message }
                        : new CryptoSnapshot(new(), DateTimeOffset.UtcNow, ex.Message);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _cryptoInFlight, 0);
                CryptoUpdated?.Invoke();
            }
        });
    }

    private static async Task<CryptoSnapshot> FetchCryptoCoreAsync()
    {
        string symbolsParam = Uri.EscapeDataString("[\"BTCUSDT\",\"ETHUSDT\",\"SOLUSDT\"]");
        string[] endpoints =
        {
            $"https://api.binance.com/api/v3/ticker/24hr?symbols={symbolsParam}",
            $"https://data-api.binance.vision/api/v3/ticker/24hr?symbols={symbolsParam}",
        };

        string json = null;
        Exception lastEx = null;
        foreach (string url in endpoints)
        {
            try
            {
                json = await Http.GetStringAsync(url).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                lastEx = ex;
            }
        }

        if (json == null)
            throw lastEx ?? new HttpRequestException("Binance API unavailable.");

        using var doc = JsonDocument.Parse(json);
        var assets = new List<CryptoAsset>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            string sym = item.GetProperty("symbol").GetString() ?? "";
            double price = TryGetDouble(item.GetProperty("lastPrice"), out double p) ? p : 0;
            double pct = TryGetDouble(item.GetProperty("priceChangePercent"), out double ch) ? ch : 0;
            double high = item.TryGetProperty("highPrice", out var hEl) && TryGetDouble(hEl, out double h) ? h : price;
            double low = item.TryGetProperty("lowPrice", out var lEl) && TryGetDouble(lEl, out double l) ? l : price;

            var (code, name) = sym switch
            {
                "BTCUSDT" => ("BTC", "Bitcoin"),
                "ETHUSDT" => ("ETH", "Ethereum"),
                "SOLUSDT" => ("SOL", "Solana"),
                _ => (sym, sym),
            };

            assets.Add(new CryptoAsset(sym, code, name, price, pct, high, low));
        }

        var order = new[] { "BTC", "ETH", "SOL" };
        assets.Sort((a, b) => Array.IndexOf(order, a.Code).CompareTo(Array.IndexOf(order, b.Code)));
        return new CryptoSnapshot(assets, DateTimeOffset.UtcNow);
    }

    // -------------------- Currency (open.er-api.com + frankfurter fallback) --------------------

    public CurrencySnapshot GetCurrencySnapshot()
    {
        lock (_gate) return _currency;
    }

    public void EnsureCurrencyIfDue(bool force = false)
    {
        lock (_gate)
        {
            if (!force && _currency != null &&
                string.IsNullOrEmpty(_currency.Error) &&
                DateTimeOffset.UtcNow - _currency.FetchedAt < CurrencyCacheTtl)
            {
                return;
            }
        }

        if (Interlocked.CompareExchange(ref _currencyInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var snap = await FetchCurrencyCoreAsync().ConfigureAwait(false);
                lock (_gate) _currency = snap;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _currency = _currency != null
                        ? _currency with { Error = ex.Message }
                        : new CurrencySnapshot(new(), DateTimeOffset.UtcNow, "", ex.Message);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _currencyInFlight, 0);
                CurrencyUpdated?.Invoke();
            }
        });
    }

    private static async Task<CurrencySnapshot> FetchCurrencyCoreAsync()
    {
        string[] wanted = { "BRL", "EUR", "GBP", "JPY", "ARS" };
        var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["USD"] = 1.0 };

        try
        {
            string json = await Http.GetStringAsync("https://open.er-api.com/v6/latest/USD").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("rates", out var rObj))
            {
                foreach (string code in wanted)
                {
                    if (rObj.TryGetProperty(code, out var el) && TryGetDouble(el, out double v) && v > 0)
                        rates[code] = v;
                }
                if (rates.Count > 1)
                    return new CurrencySnapshot(rates, DateTimeOffset.UtcNow, "open.er-api.com");
            }
        }
        catch { }

        string frankJson = await Http.GetStringAsync("https://api.frankfurter.app/latest?from=USD").ConfigureAwait(false);
        using var fdoc = JsonDocument.Parse(frankJson);
        if (fdoc.RootElement.TryGetProperty("rates", out var frObj))
        {
            foreach (string code in wanted)
            {
                if (frObj.TryGetProperty(code, out var el) && TryGetDouble(el, out double v) && v > 0)
                    rates[code] = v;
            }
        }
        return new CurrencySnapshot(rates, DateTimeOffset.UtcNow, "frankfurter.app");
    }

    // -------------------- Day Progress (local math) --------------------

    public sealed record DayProgressSnapshot(
        double DayPercent,
        double MonthPercent,
        double YearPercent,
        TimeSpan TimeLeftToday,
        DateTime Now);

    public static DayProgressSnapshot GetDayProgress()
    {
        var now = DateTime.Now;
        double dayPct = Math.Clamp(now.TimeOfDay.TotalSeconds / 86400.0 * 100.0, 0, 100);
        var left = TimeSpan.FromDays(1) - now.TimeOfDay;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;

        int daysInMonth = DateTime.DaysInMonth(now.Year, now.Month);
        double monthPct = Math.Clamp(((now.Day - 1) + now.TimeOfDay.TotalDays) / daysInMonth * 100.0, 0, 100);

        double daysInYear = DateTime.IsLeapYear(now.Year) ? 366.0 : 365.0;
        double yearPct = Math.Clamp(((now.DayOfYear - 1) + now.TimeOfDay.TotalDays) / daysInYear * 100.0, 0, 100);

        return new DayProgressSnapshot(dayPct, monthPct, yearPct, left, now);
    }

    private static bool TryGetDouble(JsonElement el, out double val)
    {
        if (el.ValueKind == JsonValueKind.Number)
            return el.TryGetDouble(out val);
        if (el.ValueKind == JsonValueKind.String)
            return double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out val);
        val = 0;
        return false;
    }
}

// ============================================================================
// 2. Shared GlintBar Formatting & Chart Helpers
// ============================================================================

internal static class GlintUi
{
    public const string HexGood = "#34C77B";
    public const string HexWarn = "#F5A524";
    public const string HexBad = "#F0524F";
    public const string HexSky = "#38BDF8";
    public const string HexPurple = "#A78BFA";

    public static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    public static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush(ParseColor(hex));
        b.Freeze();
        return b;
    }

    public static string CpuStatusHex(double pct) => pct >= 85 ? HexBad : pct >= 60 ? HexWarn : HexGood;
    public static string RamStatusHex(double pct) => pct >= 88 ? HexBad : pct >= 70 ? HexWarn : HexGood;

    public static TextBlock TabularText(string text = "", double size = 11.5, FontWeight? weight = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight ?? FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

    public static Border StatusDot(double size = 6) => new()
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(size / 2.0),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 5, 0),
        Background = Brush(HexGood),
    };

    public static Border PillBadge(UIElement child, string bgHex = null)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 3, 7, 3),
            Child = child,
        };
        if (bgHex != null)
        {
            var c = ParseColor(bgHex);
            var br = new SolidColorBrush(Color.FromArgb(36, c.R, c.G, c.B));
            br.Freeze();
            b.Background = br;
        }
        else
        {
            b.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
        }
        return b;
    }

    public static Border CardSurface(UIElement child, Thickness? padding = null)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = padding ?? new Thickness(10, 8, 10, 8),
            BorderThickness = new Thickness(1),
            Child = child,
        };
        b.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
        b.SetResourceReference(Border.BorderBrushProperty, "Brush.Separator");
        return b;
    }

    public static Button ActionPillButton(string text, Action click)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Focusable = false,
        };
        btn.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        btn.SetResourceReference(Control.BackgroundProperty, "Brush.Hover");
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        bd.SetValue(Border.PaddingProperty, new Thickness(10, 4, 10, 4));
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        btn.Template = tpl;
        btn.MouseEnter += (_, _) => btn.SetResourceReference(Control.BackgroundProperty, "Brush.Pressed");
        btn.MouseLeave += (_, _) => btn.SetResourceReference(Control.BackgroundProperty, "Brush.Hover");
        btn.Click += (_, _) => click();
        return btn;
    }

    public static string FormatCompactRate(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{Math.Round(bytesPerSec):0}B";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024) return kb < 10 ? $"{kb:0.#}K" : $"{kb:0}K";
        double mb = kb / 1024.0;
        if (mb < 1024) return mb < 10 ? $"{mb:0.#}M" : $"{mb:0}M";
        double gb = mb / 1024.0;
        return $"{gb:0.#}G";
    }

    public static string FormatRateFull(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{Math.Round(bytesPerSec):0} B/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB/s";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.##} MB/s";
        double gb = mb / 1024.0;
        return $"{gb:0.##} GB/s";
    }

    public static string FormatBytesTotal(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.##} GB";
    }

    public static string FormatUptime(TimeSpan up)
    {
        if (up.TotalDays >= 1) return $"{(int)up.TotalDays}d {up.Hours}h {up.Minutes}m";
        if (up.TotalHours >= 1) return $"{up.Hours}h {up.Minutes}m";
        return $"{Math.Max(1, up.Minutes)}m";
    }

    public static void FitPopupHeight(BarPopup popup)
    {
        if (popup?.Content is not UIElement root) return;
        root.Measure(new Size(popup.Width, double.PositiveInfinity));
        double desired = Math.Ceiling(root.DesiredSize.Height);
        var screen = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point((int)(popup.Left + popup.Width / 2), (int)popup.Top)).WorkingArea;
        double maxH = Math.Max(200, screen.Height - 40);
        popup.Height = Math.Min(desired, maxH);
    }
}

/// <summary>Crisp WPF Polyline + Gradient Polygon area chart (supports single or dual series).</summary>
internal sealed class GlintAreaChart : Border
{
    private readonly Canvas _canvas = new() { ClipToBounds = true };
    private readonly Polyline _lineA = new() { StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private readonly Polygon _areaA = new() { IsHitTestVisible = false };
    private readonly Polyline _lineB = new() { StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Visibility = Visibility.Collapsed };
    private readonly Polygon _areaB = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Line _midLine = new() { StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 }, Opacity = 0.35 };

    private double[] _seriesA = Array.Empty<double>();
    private double[] _seriesB;
    private double _maxScale = 100.0;

    public GlintAreaChart(double height = 84, string colorHexA = GlintUi.HexGood, string colorHexB = null)
    {
        Height = height;
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(0, 6, 0, 2);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "Brush.Field");
        SetResourceReference(BorderBrushProperty, "Brush.Separator");

        _midLine.SetResourceReference(Shape.StrokeProperty, "Brush.Separator");
        _canvas.Children.Add(_midLine);
        _canvas.Children.Add(_areaB);
        _canvas.Children.Add(_areaA);
        _canvas.Children.Add(_lineB);
        _canvas.Children.Add(_lineA);

        SetColors(colorHexA, colorHexB);
        Child = _canvas;
        _canvas.SizeChanged += (_, _) => Redraw();
    }

    public void SetColors(string hexA, string hexB = null)
    {
        ApplySeriesBrush(_lineA, _areaA, GlintUi.ParseColor(hexA));
        if (!string.IsNullOrEmpty(hexB))
        {
            _lineB.Visibility = Visibility.Visible;
            _areaB.Visibility = Visibility.Visible;
            ApplySeriesBrush(_lineB, _areaB, GlintUi.ParseColor(hexB));
        }
        else
        {
            _lineB.Visibility = Visibility.Collapsed;
            _areaB.Visibility = Visibility.Collapsed;
        }
    }

    private static void ApplySeriesBrush(Polyline line, Polygon area, Color c)
    {
        var stroke = new SolidColorBrush(c);
        stroke.Freeze();
        line.Stroke = stroke;

        var fill = new LinearGradientBrush(
            Color.FromArgb(95, c.R, c.G, c.B),
            Color.FromArgb(4, c.R, c.G, c.B),
            90);
        fill.Freeze();
        area.Fill = fill;
    }

    public void Update(double[] seriesA, double maxScale = 100.0, double[] seriesB = null)
    {
        _seriesA = seriesA ?? Array.Empty<double>();
        _seriesB = seriesB;
        _maxScale = Math.Max(1e-6, maxScale);
        Redraw();
    }

    private void Redraw()
    {
        double w = _canvas.ActualWidth;
        double h = _canvas.ActualHeight;
        if (w <= 2 || h <= 2) return;

        _midLine.X1 = 0;
        _midLine.X2 = w;
        _midLine.Y1 = h * 0.5;
        _midLine.Y2 = h * 0.5;

        PlotSeries(_seriesA, _lineA, _areaA, w, h, _maxScale);
        if (_seriesB != null)
            PlotSeries(_seriesB, _lineB, _areaB, w, h, _maxScale);
    }

    private static void PlotSeries(double[] data, Polyline line, Polygon area, double w, double h, double maxScale)
    {
        if (data == null || data.Length < 2)
        {
            line.Points.Clear();
            area.Points.Clear();
            return;
        }

        var linePts = new PointCollection(data.Length);
        var areaPts = new PointCollection(data.Length + 2);
        double stepX = w / (data.Length - 1);

        areaPts.Add(new Point(0, h));
        for (int i = 0; i < data.Length; i++)
        {
            double norm = Math.Clamp(data[i] / maxScale, 0.0, 1.0);
            double x = i * stepX;
            double y = h - norm * (h - 4) - 1;
            var pt = new Point(x, y);
            linePts.Add(pt);
            areaPts.Add(pt);
        }
        areaPts.Add(new Point(w, h));

        line.Points = linePts;
        area.Points = areaPts;
    }
}

// ============================================================================
// 3. MenuBarWindow Integration — Topbar Tiles & 2s Fast Polling
// ============================================================================

public partial class MenuBarWindow
{
    private const string GlintCpuKey = "glint:cpu";
    private const string GlintRamKey = "glint:ram";
    private const string GlintNetKey = "glint:net";
    private const string GlintWeatherKey = "glint:weather";
    private const string GlintCryptoKey = "glint:crypto";
    private const string GlintCurrencyKey = "glint:currency";
    private const string GlintDayKey = "glint:day";
    private const string GlintAiKey = "glint:ai";

    private StatusItem _glintCpuItem, _glintRamItem, _glintNetItem, _glintWeatherItem, _glintCryptoItem, _glintCurrencyItem, _glintDayItem, _glintAiItem;
    private Border _glintCpuDot, _glintRamDot, _glintDayFill;
    private TextBlock _glintCpuText, _glintRamText, _glintNetText, _glintWeatherIcon, _glintWeatherText, _glintCryptoText, _glintCryptoPct, _glintCurrencyText, _glintDayText, _glintAiText;

    private DispatcherTimer _glintFastTimer;
    private DispatcherTimer _glintApiTimer;
    private bool _glintInitialized;

    private void InitGlintWidgets()
    {
        if (_glintInitialized || _statusItems == null) return;
        _glintInitialized = true;

        // 1. CPU tile
        _glintCpuDot = GlintUi.StatusDot(6);
        _glintCpuText = GlintUi.TabularText("CPU --%", 11.5);
        _glintCpuItem = RegisterGlintItem(GlintCpuKey, "GlintBar: CPU", "\uE9D9",
            HorizontalStack(_glintCpuDot, _glintCpuText),
            btn => ToggleBarPopup(btn, () => new GlintCpuPopup()));

        // 2. RAM tile
        _glintRamDot = GlintUi.StatusDot(6);
        _glintRamText = GlintUi.TabularText("RAM --%", 11.5);
        _glintRamItem = RegisterGlintItem(GlintRamKey, "GlintBar: RAM", "\uE950",
            HorizontalStack(_glintRamDot, _glintRamText),
            btn => ToggleBarPopup(btn, () => new GlintRamPopup()));

        // 3. Network tile
        _glintNetText = GlintUi.TabularText("↓0K ↑0K", 11.5);
        _glintNetItem = RegisterGlintItem(GlintNetKey, "GlintBar: Network", "\uE839",
            _glintNetText,
            btn => ToggleBarPopup(btn, () => new GlintNetPopup()));

        // 4. Weather tile
        _glintWeatherIcon = PopupParts.Glyph("\uE706", 12.5);
        _glintWeatherIcon.Margin = new Thickness(0, 0, 4, 0);
        _glintWeatherIcon.Foreground = GlintUi.Brush(GlintUi.HexWarn);
        _glintWeatherText = GlintUi.TabularText("--°", 11.5);
        _glintWeatherItem = RegisterGlintItem(GlintWeatherKey, "GlintBar: Weather", "\uE706",
            HorizontalStack(_glintWeatherIcon, _glintWeatherText),
            btn => ToggleBarPopup(btn, () => new GlintWeatherPopup()));

        // 5. Crypto tile
        _glintCryptoText = GlintUi.TabularText("₿ --", 11.5);
        _glintCryptoPct = GlintUi.TabularText("", 10.5, FontWeights.SemiBold);
        _glintCryptoPct.Margin = new Thickness(4, 0, 0, 0);
        _glintCryptoItem = RegisterGlintItem(GlintCryptoKey, "GlintBar: Crypto", "\uE7C1",
            HorizontalStack(_glintCryptoText, _glintCryptoPct),
            btn => ToggleBarPopup(btn, () => new GlintCryptoPopup()));

        // 6. Currency tile
        _glintCurrencyText = GlintUi.TabularText("$1 R$--", 11.5);
        _glintCurrencyItem = RegisterGlintItem(GlintCurrencyKey, "GlintBar: Currency", "\uE8C7",
            _glintCurrencyText,
            btn => ToggleBarPopup(btn, () => new GlintCurrencyPopup()));

        // 7. Day Progress tile
        _glintDayText = GlintUi.TabularText("Dia --%", 11.5);
        _glintDayFill = new Border
        {
            Width = 12,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = GlintUi.Brush(GlintUi.HexGood),
        };
        var dayTrack = new Border
        {
            Width = 24,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0),
            Child = _glintDayFill,
        };
        dayTrack.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        _glintDayItem = RegisterGlintItem(GlintDayKey, "GlintBar: Day Progress", "\uE823",
            HorizontalStack(_glintDayText, dayTrack),
            btn => ToggleBarPopup(btn, () => new GlintDayProgressPopup()));

        // 8. AI usage limits tile
        _glintAiText = GlintUi.TabularText("IA --", 11.5);
        _glintAiItem = RegisterGlintItem(GlintAiKey, "GlintBar: Limites de IA", "",
            _glintAiText,
            btn => ToggleBarPopup(btn, () => new GlintAiPopup()));

        _glintFastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _glintFastTimer.Tick += (_, _) => TickGlintFast();

        _glintApiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _glintApiTimer.Tick += (_, _) => TickGlintApis();

        GlintMetricsService.GlintSettingsChanged += OnGlintSettingsChanged;
        GlintMetricsService.Instance.TelemetryUpdated += OnGlintTelemetryUpdated;
        GlintMetricsService.Instance.WeatherUpdated += OnGlintWeatherUpdated;
        GlintMetricsService.Instance.CryptoUpdated += OnGlintCryptoUpdated;
        GlintMetricsService.Instance.CurrencyUpdated += OnGlintCurrencyUpdated;

        UpdateGlintWidgets();
    }

    private StatusItem RegisterGlintItem(string key, string name, string glyph, UIElement content, Action<Button> onClick)
    {
        var btn = new Button
        {
            Style = (Style)FindResource("BarButton"),
            Padding = new Thickness(6, 0, 6, 0),
            Content = content,
            ToolTip = name,
            Visibility = Visibility.Collapsed,
        };
        btn.Click += (_, _) => onClick(btn);

        var item = new StatusItem(key, btn, name, glyph, () => onClick(btn));
        WireStatusItem(item);
        _statusItems.Add(item);
        return item;
    }

    private static StackPanel HorizontalStack(params UIElement[] children)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var ch in children) sp.Children.Add(ch);
        return sp;
    }

    private void UpdateGlintWidgets()
    {
        if (!_glintInitialized) return;

        // Only widgets pinned from the Widget Center live in the bar; the rest stay in the Widget Center.
        bool cpu = GlintMetricsService.IsOnBar("cpu");
        bool ram = GlintMetricsService.IsOnBar("ram");
        bool net = GlintMetricsService.IsOnBar("net");
        bool weather = GlintMetricsService.IsOnBar("weather");
        bool crypto = GlintMetricsService.IsOnBar("crypto");
        bool currency = GlintMetricsService.IsOnBar("currency");
        bool day = GlintMetricsService.IsOnBar("day");
        WidgetCenterButton.Visibility = S.GlintWidgetsEnabled ? Visibility.Visible : Visibility.Collapsed;

        _glintCpuItem.Button.Visibility = cpu ? Visibility.Visible : Visibility.Collapsed;
        _glintRamItem.Button.Visibility = ram ? Visibility.Visible : Visibility.Collapsed;
        _glintNetItem.Button.Visibility = net ? Visibility.Visible : Visibility.Collapsed;
        _glintWeatherItem.Button.Visibility = weather ? Visibility.Visible : Visibility.Collapsed;
        _glintCryptoItem.Button.Visibility = crypto ? Visibility.Visible : Visibility.Collapsed;
        _glintCurrencyItem.Button.Visibility = currency ? Visibility.Visible : Visibility.Collapsed;
        _glintDayItem.Button.Visibility = day ? Visibility.Visible : Visibility.Collapsed;
        bool ai = GlintMetricsService.IsOnBar("ai");
        _glintAiItem.Button.Visibility = ai ? Visibility.Visible : Visibility.Collapsed;
        SyncGlintAiSubscription(ai);
        if (ai) RenderGlintAiTile();

        bool needFast = cpu || ram || net;
        if (needFast)
        {
            GlintMetricsService.Instance.SampleFastIfDue(cpu, ram, net);
            if (!_glintFastTimer.IsEnabled) _glintFastTimer.Start();
            RenderGlintFastTiles();
        }
        else
        {
            _glintFastTimer?.Stop();
        }

        bool needApis = weather || crypto || currency;
        if (needApis)
        {
            if (!_glintApiTimer.IsEnabled) _glintApiTimer.Start();
            if (weather) GlintMetricsService.Instance.EnsureWeatherIfDue();
            if (crypto) GlintMetricsService.Instance.EnsureCryptoIfDue();
            if (currency) GlintMetricsService.Instance.EnsureCurrencyIfDue();
        }
        else
        {
            _glintApiTimer?.Stop();
        }

        if (weather) RenderGlintWeatherTile();
        if (crypto) RenderGlintCryptoTile();
        if (currency) RenderGlintCurrencyTile();
        if (day) RenderGlintDayTile();
    }

    private void TickGlintFast()
    {
        bool cpu = GlintMetricsService.IsOnBar("cpu");
        bool ram = GlintMetricsService.IsOnBar("ram");
        bool net = GlintMetricsService.IsOnBar("net");
        if (!cpu && !ram && !net)
        {
            _glintFastTimer?.Stop();
            return;
        }
        GlintMetricsService.Instance.SampleFastIfDue(cpu, ram, net);
    }

    private void TickGlintApis()
    {
        bool weather = GlintMetricsService.IsOnBar("weather");
        bool crypto = GlintMetricsService.IsOnBar("crypto");
        bool currency = GlintMetricsService.IsOnBar("currency");
        bool day = GlintMetricsService.IsOnBar("day");
        if (!weather && !crypto && !currency && !day)
        {
            _glintApiTimer?.Stop();
            return;
        }
        if (weather) GlintMetricsService.Instance.EnsureWeatherIfDue();
        if (crypto) GlintMetricsService.Instance.EnsureCryptoIfDue();
        if (currency) GlintMetricsService.Instance.EnsureCurrencyIfDue();
        if (day) RenderGlintDayTile();
    }

    private bool _glintAiSubscribed;

    /// <summary>The AI usage poll only runs while the tile is on the bar.</summary>
    private void SyncGlintAiSubscription(bool wanted)
    {
        if (wanted == _glintAiSubscribed) return;
        _glintAiSubscribed = wanted;
        if (wanted) AiUsageService.Updated += OnGlintAiUpdated;
        else AiUsageService.Updated -= OnGlintAiUpdated;
    }

    private void OnGlintAiUpdated() => RenderGlintAiTile();

    private void RenderGlintAiTile()
    {
        if (!_glintInitialized || !GlintMetricsService.IsOnBar("ai")) return;
        var parts = new List<string>();
        var tip = new List<string>();
        foreach (var (letter, st) in new[] { ("C", AiUsageService.ClaudeState), ("X", AiUsageService.CodexState) })
        {
            var hi = st.Highest;
            if (hi != null) parts.Add($"{letter} {Math.Round(hi.Percent):0}%");
            tip.Add(hi != null
                ? $"{st.Provider}: {Math.Round(hi.Percent):0}% ({hi.Label}) · renova em {AiUsageService.FormatRemaining(hi.ResetsAt)}"
                : $"{st.Provider}: {(string.IsNullOrEmpty(st.Message) ? "--" : st.Message)}");
        }
        _glintAiText.Text = parts.Count > 0 ? string.Join(" · ", parts) : "IA --";
        _glintAiItem.Button.ToolTip = "Limites de IA\n" + string.Join("\n", tip);
    }

    private void OnGlintSettingsChanged() =>
        Dispatcher.BeginInvoke(() => { UpdateGlintWidgets(); UpdateOverflowButton(); });

    private void OnGlintTelemetryUpdated() =>
        Dispatcher.BeginInvoke(RenderGlintFastTiles);

    private void OnGlintWeatherUpdated() =>
        Dispatcher.BeginInvoke(RenderGlintWeatherTile);

    private void OnGlintCryptoUpdated() =>
        Dispatcher.BeginInvoke(RenderGlintCryptoTile);

    private void OnGlintCurrencyUpdated() =>
        Dispatcher.BeginInvoke(RenderGlintCurrencyTile);

    private void RenderGlintFastTiles()
    {
        if (!_glintInitialized) return;
        var svc = GlintMetricsService.Instance;

        if (GlintMetricsService.IsOnBar("cpu"))
        {
            double cpu = svc.CpuPercent;
            _glintCpuDot.Background = GlintUi.Brush(GlintUi.CpuStatusHex(cpu));
            _glintCpuText.Text = $"CPU {Math.Round(cpu):0}%";
            _glintCpuItem.Button.ToolTip = $"CPU {cpu:0.0}% · {svc.LogicalCores} logical cores · Uptime {GlintUi.FormatUptime(svc.Uptime)}";
        }

        if (GlintMetricsService.IsOnBar("ram"))
        {
            double ram = svc.RamPercent;
            _glintRamDot.Background = GlintUi.Brush(GlintUi.RamStatusHex(ram));
            _glintRamText.Text = $"RAM {Math.Round(ram):0}%";
            _glintRamItem.Button.ToolTip = $"RAM {svc.RamUsedGb:0.0} / {svc.RamTotalGb:0.0} GB ({Math.Round(ram):0}%)";
        }

        if (GlintMetricsService.IsOnBar("net"))
        {
            string d = GlintUi.FormatCompactRate(svc.DownBytesPerSec);
            string u = GlintUi.FormatCompactRate(svc.UpBytesPerSec);
            _glintNetText.Text = $"↓{d} ↑{u}";
            _glintNetItem.Button.ToolTip = $"Down {GlintUi.FormatRateFull(svc.DownBytesPerSec)} · Up {GlintUi.FormatRateFull(svc.UpBytesPerSec)}";
        }
    }

    private void RenderGlintWeatherTile()
    {
        if (!_glintInitialized || !GlintMetricsService.IsOnBar("weather")) return;
        var w = GlintMetricsService.Instance.GetWeatherSnapshot();
        if (w == null)
        {
            _glintWeatherText.Text = "--°";
            return;
        }
        var (glyph, colorHex, label) = GlintMetricsService.DescribeWeather(w.WeatherCode);
        double val = GlintMetricsService.FormatTempValue(w.TempC, S.GlintWeatherFahrenheit);
        string unit = S.GlintWeatherFahrenheit ? "°F" : "°C";
        _glintWeatherIcon.Text = glyph;
        _glintWeatherIcon.Foreground = GlintUi.Brush(colorHex);
        _glintWeatherText.Text = $"{Math.Round(val):0}°";
        _glintWeatherItem.Button.ToolTip = $"{w.City}: {Math.Round(val):0}{unit} ({label})";
    }

    private void RenderGlintCryptoTile()
    {
        if (!_glintInitialized || !GlintMetricsService.IsOnBar("crypto")) return;
        var snap = GlintMetricsService.Instance.GetCryptoSnapshot();
        var btc = snap?.Assets?.FirstOrDefault(a => a.Code == "BTC");
        if (btc == null)
        {
            _glintCryptoText.Text = "₿ --";
            _glintCryptoPct.Text = "";
            return;
        }

        string pText = btc.PriceUsd >= 1000 ? $"{btc.PriceUsd / 1000.0:0.#}K" : $"{btc.PriceUsd:0}";
        _glintCryptoText.Text = $"₿ {pText}";
        bool up = btc.Change24hPercent >= 0;
        _glintCryptoPct.Text = $"{(up ? "+" : "")}{btc.Change24hPercent:0.0}%";
        _glintCryptoPct.Foreground = GlintUi.Brush(up ? GlintUi.HexGood : GlintUi.HexBad);
        _glintCryptoItem.Button.ToolTip = $"BTC ${btc.PriceUsd:N0} ({(up ? "+" : "")}{btc.Change24hPercent:0.00}% 24h)";
    }

    private void RenderGlintCurrencyTile()
    {
        if (!_glintInitialized || !GlintMetricsService.IsOnBar("currency")) return;
        var snap = GlintMetricsService.Instance.GetCurrencySnapshot();
        if (snap?.RatesFromUsd != null && snap.RatesFromUsd.TryGetValue("BRL", out double brl))
        {
            _glintCurrencyText.Text = $"$1 R${brl:0.00}";
            double eur = snap.RatesFromUsd.TryGetValue("EUR", out double e) ? e : 0;
            _glintCurrencyItem.Button.ToolTip = eur > 0
                ? $"1 USD = R${brl:0.00} BRL · €{eur:0.00} EUR"
                : $"1 USD = R${brl:0.00} BRL";
        }
        else
        {
            _glintCurrencyText.Text = "$1 R$--";
        }
    }

    private void RenderGlintDayTile()
    {
        if (!_glintInitialized || !GlintMetricsService.IsOnBar("day")) return;
        var dp = GlintMetricsService.GetDayProgress();
        _glintDayText.Text = $"Dia {Math.Round(dp.DayPercent):0}%";
        _glintDayFill.Width = Math.Clamp(24.0 * dp.DayPercent / 100.0, 2, 24);
        _glintDayFill.Background = GlintUi.Brush(dp.DayPercent >= 85 ? GlintUi.HexWarn : GlintUi.HexGood);
        _glintDayItem.Button.ToolTip = $"Day {dp.DayPercent:0.0}% · Month {dp.MonthPercent:0.0}% · Year {dp.YearPercent:0.0}%";
    }

    private void DisposeGlintWidgets()
    {
        if (!_glintInitialized) return;
        _glintFastTimer?.Stop();
        _glintApiTimer?.Stop();
        GlintMetricsService.GlintSettingsChanged -= OnGlintSettingsChanged;
        GlintMetricsService.Instance.TelemetryUpdated -= OnGlintTelemetryUpdated;
        GlintMetricsService.Instance.WeatherUpdated -= OnGlintWeatherUpdated;
        GlintMetricsService.Instance.CryptoUpdated -= OnGlintCryptoUpdated;
        GlintMetricsService.Instance.CurrencyUpdated -= OnGlintCurrencyUpdated;
    }
}

// ============================================================================
// 4. Rich GlintBar Popover Cards (BarPopup)
// ============================================================================

/// <summary>CPU live load, 60-second area chart, avg/peak/cores/uptime, and Task Manager shortcut.</summary>
public sealed class GlintCpuPopup : BarPopup
{
    private readonly TextBlock _bigPct, _avgVal, _peakVal, _coresVal, _uptimeVal;
    private readonly Border _dot;
    private readonly GlintAreaChart _chart;
    private readonly DispatcherTimer _timer;

    public GlintCpuPopup() : base(340)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };

        var title = PopupParts.Title("CPU Monitor");
        title.Margin = new Thickness(0);
        _dot = GlintUi.StatusDot(8);
        _bigPct = GlintUi.TabularText("--%", 24, FontWeights.Bold);
        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerRight.Children.Add(_dot);
        headerRight.Children.Add(_bigPct);

        var head = PopupParts.Line(title, headerRight);
        head.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(head);

        _chart = new GlintAreaChart(88, GlintUi.HexGood);
        _chart.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_chart);

        var statsGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.RowDefinitions.Add(new RowDefinition());
        statsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        statsGrid.RowDefinitions.Add(new RowDefinition());

        AddStatCell(statsGrid, 0, 0, "Average (60s)", out _avgVal);
        AddStatCell(statsGrid, 2, 0, "Peak (60s)", out _peakVal);
        AddStatCell(statsGrid, 0, 2, "Logical Cores", out _coresVal);
        AddStatCell(statsGrid, 2, 2, "System Uptime", out _uptimeVal);
        root.Children.Add(statsGrid);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(GlintUi.ActionPillButton("Task Manager", () =>
        {
            CloseMenu();
            try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
        }));
        root.Children.Add(footer);

        Content = root;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _timer.Tick += (_, _) =>
        {
            GlintMetricsService.Instance.SampleFastIfDue(true, false, false);
            Refresh();
        };
        Closed += (_, _) => _timer.Stop();
        Refresh();
        _timer.Start();
    }

    private static void AddStatCell(Grid g, int col, int row, string label, out TextBlock value)
    {
        value = GlintUi.TabularText("—", 13.5, FontWeights.SemiBold);
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = label, FontSize = 11, Opacity = 0.62 });
        stack.Children.Add(value);
        var card = GlintUi.CardSurface(stack, new Thickness(10, 7, 10, 7));
        Grid.SetColumn(card, col);
        Grid.SetRow(card, row);
        g.Children.Add(card);
    }

    private void Refresh()
    {
        var svc = GlintMetricsService.Instance;
        double cpu = svc.CpuPercent;
        string hex = GlintUi.CpuStatusHex(cpu);

        _dot.Background = GlintUi.Brush(hex);
        _bigPct.Text = $"{cpu:0.0}%";
        _chart.SetColors(hex);

        var hist = svc.GetCpuHistory(out double avg, out double peak);
        _chart.Update(hist, 100.0);

        _avgVal.Text = $"{avg:0.0}%";
        _peakVal.Text = $"{peak:0.0}%";
        _coresVal.Text = $"{svc.LogicalCores}";
        _uptimeVal.Text = GlintUi.FormatUptime(svc.Uptime);
    }
}

/// <summary>RAM usage, 60-second area chart, Used/Available/Total GB, Top 5 RAM apps, and Optimize RAM.</summary>
public sealed class GlintRamPopup : BarPopup
{
    private readonly TextBlock _bigPct, _usedVal, _availVal, _totalVal, _optStatus;
    private readonly Border _dot;
    private readonly GlintAreaChart _chart;
    private readonly StackPanel _appsPanel = new();
    private readonly Button _optBtn;
    private readonly DispatcherTimer _timer;
    private int _tickCount;

    public GlintRamPopup() : base(340)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };

        var title = PopupParts.Title("Memory (RAM)");
        title.Margin = new Thickness(0);
        _dot = GlintUi.StatusDot(8);
        _bigPct = GlintUi.TabularText("--%", 24, FontWeights.Bold);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_dot);
        right.Children.Add(_bigPct);

        var head = PopupParts.Line(title, right);
        head.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(head);

        _chart = new GlintAreaChart(78, GlintUi.HexGood);
        _chart.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_chart);

        var memGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        memGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        memGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        memGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        memGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        memGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddMemPill(memGrid, 0, "Used", out _usedVal);
        AddMemPill(memGrid, 2, "Available", out _availVal);
        AddMemPill(memGrid, 4, "Total", out _totalVal);
        root.Children.Add(memGrid);

        var appsHeader = new TextBlock { Text = "Top Memory Apps", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Opacity = 0.72, Margin = new Thickness(0, 0, 0, 6) };
        root.Children.Add(appsHeader);
        root.Children.Add(GlintUi.CardSurface(_appsPanel, new Thickness(10, 6, 10, 6)));

        _optStatus = PopupParts.Small("");
        _optStatus.FontSize = 11;
        _optStatus.VerticalAlignment = VerticalAlignment.Center;
        _optBtn = GlintUi.ActionPillButton("Optimize RAM", () => _ = OptimizeAsync());

        var footer = PopupParts.Line(_optStatus, _optBtn);
        footer.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(footer);

        Content = root;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) =>
        {
            GlintMetricsService.Instance.SampleFastIfDue(false, true, false);
            Refresh(includeProcs: (++_tickCount % 2 == 0));
        };
        Closed += (_, _) => _timer.Stop();
        Refresh(includeProcs: true);
        _timer.Start();
    }

    private static void AddMemPill(Grid g, int col, string label, out TextBlock val)
    {
        val = GlintUi.TabularText("—", 12.5, FontWeights.SemiBold);
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Opacity = 0.6 });
        sp.Children.Add(val);
        var card = GlintUi.CardSurface(sp, new Thickness(8, 6, 8, 6));
        Grid.SetColumn(card, col);
        g.Children.Add(card);
    }

    private void Refresh(bool includeProcs)
    {
        var svc = GlintMetricsService.Instance;
        double pct = svc.RamPercent;
        string hex = GlintUi.RamStatusHex(pct);

        _dot.Background = GlintUi.Brush(hex);
        _bigPct.Text = $"{Math.Round(pct):0}%";
        _chart.SetColors(hex);
        _chart.Update(svc.GetRamHistory(out _, out _), 100.0);

        _usedVal.Text = $"{svc.RamUsedGb:0.0} GB";
        _availVal.Text = $"{svc.RamAvailableGb:0.0} GB";
        _totalVal.Text = $"{svc.RamTotalGb:0.0} GB";

        if (includeProcs)
            _ = LoadTopProcessesAsync();
    }

    private async Task LoadTopProcessesAsync()
    {
        var top = await Task.Run(() => GlintMetricsService.GetTopRamProcesses(5));
        if (!IsVisible && _appsPanel.Children.Count > 0) return;

        _appsPanel.Children.Clear();
        if (top.Count == 0)
        {
            _appsPanel.Children.Add(PopupParts.Small("No process data available."));
            return;
        }

        double maxGb = Math.Max(0.1, top[0].Gb);
        for (int i = 0; i < top.Count; i++)
        {
            var p = top[i];
            var row = new StackPanel { Margin = new Thickness(0, i == 0 ? 0 : 5, 0, 0) };
            var nameTb = new TextBlock { Text = p.Name, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
            var memTb = GlintUi.TabularText($"{p.Gb:0.00} GB", 11.5, FontWeights.SemiBold);
            memTb.Opacity = 0.85;
            row.Children.Add(PopupParts.Line(nameTb, memTb));

            var track = new Border { Height = 3.5, CornerRadius = new CornerRadius(1.75), Margin = new Thickness(0, 3, 0, 0) };
            track.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
            double fillW = Math.Clamp(p.Gb / maxGb * 288.0, 6.0, 288.0);
            var fill = new Border
            {
                Height = 3.5,
                Width = fillW,
                CornerRadius = new CornerRadius(1.75),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = GlintUi.Brush(p.SharePercent > 20 ? GlintUi.HexWarn : GlintUi.HexGood),
            };
            var bar = new Grid();
            bar.Children.Add(track);
            bar.Children.Add(fill);
            row.Children.Add(bar);
            _appsPanel.Children.Add(row);
        }
        GlintUi.FitPopupHeight(this);
    }

    private async Task OptimizeAsync()
    {
        _optBtn.IsEnabled = false;
        _optStatus.Text = "Trimming working sets…";
        try
        {
            double freedMb = await Task.Run(SystemMetricsService.OptimizeMemory);
            GlintMetricsService.Instance.SampleFastIfDue(false, true, false, force: true);
            Refresh(includeProcs: true);
            _optStatus.Text = freedMb > 0 ? $"Freed {freedMb:0.#} MB" : "Memory trimmed";
        }
        catch
        {
            _optStatus.Text = "Optimization failed";
        }
        finally
        {
            _optBtn.IsEnabled = true;
        }
    }
}

/// <summary>Network live Down/Up rates, dual 60s sparkline, session totals, and active adapters.</summary>
public sealed class GlintNetPopup : BarPopup
{
    private readonly TextBlock _downRate, _upRate, _sessionDown, _sessionUp;
    private readonly GlintAreaChart _chart;
    private readonly StackPanel _adaptersPanel = new();
    private readonly DispatcherTimer _timer;

    public GlintNetPopup() : base(350)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(PopupParts.Title("Network Monitor"));

        var rateGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        rateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        rateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddRateCard(rateGrid, 0, "Download", GlintUi.HexSky, out _downRate, out _sessionDown);
        AddRateCard(rateGrid, 2, "Upload", GlintUi.HexPurple, out _upRate, out _sessionUp);
        root.Children.Add(rateGrid);

        _chart = new GlintAreaChart(84, GlintUi.HexSky, GlintUi.HexPurple);
        _chart.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_chart);

        root.Children.Add(new TextBlock { Text = "Active Adapters", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Opacity = 0.72, Margin = new Thickness(0, 0, 0, 6) });
        root.Children.Add(GlintUi.CardSurface(_adaptersPanel, new Thickness(10, 6, 10, 6)));

        Content = root;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _timer.Tick += (_, _) =>
        {
            GlintMetricsService.Instance.SampleFastIfDue(false, false, true);
            Refresh();
        };
        Closed += (_, _) => _timer.Stop();
        Refresh();
        _timer.Start();
    }

    private static void AddRateCard(Grid g, int col, string title, string hex, out TextBlock rate, out TextBlock total)
    {
        var sp = new StackPanel();
        var dot = GlintUi.StatusDot(6);
        dot.Background = GlintUi.Brush(hex);
        var hdr = new StackPanel { Orientation = Orientation.Horizontal };
        hdr.Children.Add(dot);
        hdr.Children.Add(new TextBlock { Text = title, FontSize = 11, Opacity = 0.65 });
        sp.Children.Add(hdr);

        rate = GlintUi.TabularText("0 B/s", 16, FontWeights.Bold);
        rate.Margin = new Thickness(0, 2, 0, 2);
        sp.Children.Add(rate);

        total = GlintUi.TabularText("Session: 0 B", 10.5, FontWeights.Normal);
        total.Opacity = 0.62;
        sp.Children.Add(total);

        var card = GlintUi.CardSurface(sp, new Thickness(10, 7, 10, 7));
        Grid.SetColumn(card, col);
        g.Children.Add(card);
    }

    private void Refresh()
    {
        var svc = GlintMetricsService.Instance;
        _downRate.Text = GlintUi.FormatRateFull(svc.DownBytesPerSec);
        _upRate.Text = GlintUi.FormatRateFull(svc.UpBytesPerSec);
        _sessionDown.Text = $"Session: {GlintUi.FormatBytesTotal(svc.SessionDownBytes)}";
        _sessionUp.Text = $"Session: {GlintUi.FormatBytesTotal(svc.SessionUpBytes)}";

        svc.GetNetHistory(out var downHist, out var upHist, out double peak);
        _chart.Update(downHist, Math.Max(64 * 1024, peak * 1.15), upHist);

        _adaptersPanel.Children.Clear();
        var adapters = svc.ActiveAdapters;
        if (adapters == null || adapters.Count == 0)
        {
            _adaptersPanel.Children.Add(PopupParts.Small("No active network adapters."));
        }
        else
        {
            foreach (var a in adapters.Take(4))
            {
                var row = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
                string link = a.LinkSpeedBps > 0 ? $" · {a.LinkSpeedBps / 1_000_000} Mbps" : "";
                var nameTb = new TextBlock { Text = a.Name + link, FontSize = 11.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
                var spdTb = GlintUi.TabularText($"↓{GlintUi.FormatCompactRate(a.DownBytesPerSec)}  ↑{GlintUi.FormatCompactRate(a.UpBytesPerSec)}", 11, FontWeights.Normal);
                spdTb.Opacity = 0.78;
                row.Children.Add(PopupParts.Line(nameTb, spdTb));
                _adaptersPanel.Children.Add(row);
            }
        }
        GlintUi.FitPopupHeight(this);
    }
}

/// <summary>Open-Meteo Weather popup: city input + Update, current conditions, 6h strip, 5-day High/Low bars, °C/°F toggle.</summary>
public sealed class GlintWeatherPopup : BarPopup
{
    private readonly TextBox _cityBox;
    private readonly Button _unitBtn;
    private readonly StackPanel _body = new();

    public GlintWeatherPopup() : base(350)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };

        var title = PopupParts.Title("Weather");
        title.Margin = new Thickness(0);
        _unitBtn = GlintUi.ActionPillButton(SettingsStore.Current.GlintWeatherFahrenheit ? "°F" : "°C", ToggleUnit);
        var head = PopupParts.Line(title, _unitBtn);
        head.Margin = new Thickness(0, 0, 0, 8);
        root.Children.Add(head);

        var searchGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _cityBox = new TextBox
        {
            Text = SettingsStore.Current.GlintWeatherCity ?? "",
            Padding = new Thickness(7, 4, 7, 4),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "City name (leave empty for auto-detect)",
        };
        _cityBox.SetResourceReference(Control.BackgroundProperty, "Brush.Field");
        _cityBox.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        _cityBox.SetResourceReference(Control.BorderBrushProperty, "Brush.Separator");
        _cityBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyCity(); };

        var updateBtn = GlintUi.ActionPillButton("Update", ApplyCity);
        Grid.SetColumn(_cityBox, 0);
        Grid.SetColumn(updateBtn, 2);
        searchGrid.Children.Add(_cityBox);
        searchGrid.Children.Add(updateBtn);
        root.Children.Add(searchGrid);

        root.Children.Add(_body);
        Content = root;

        GlintMetricsService.Instance.WeatherUpdated += OnWeatherUpdated;
        Closed += (_, _) => GlintMetricsService.Instance.WeatherUpdated -= OnWeatherUpdated;

        Render();
        GlintMetricsService.Instance.EnsureWeatherIfDue();
    }

    private void OnWeatherUpdated() => Dispatcher.BeginInvoke(Render);

    private void ApplyCity()
    {
        SettingsStore.Current.GlintWeatherCity = (_cityBox.Text ?? "").Trim();
        SettingsStore.Save(raiseEvent: false);
        GlintMetricsService.NotifyGlintSettingsChanged();
        GlintMetricsService.Instance.EnsureWeatherIfDue(force: true);
    }

    private void ToggleUnit()
    {
        SettingsStore.Current.GlintWeatherFahrenheit = !SettingsStore.Current.GlintWeatherFahrenheit;
        SettingsStore.Save(raiseEvent: false);
        _unitBtn.Content = SettingsStore.Current.GlintWeatherFahrenheit ? "°F" : "°C";
        GlintMetricsService.NotifyGlintSettingsChanged();
        Render();
    }

    private void Render()
    {
        _body.Children.Clear();
        var w = GlintMetricsService.Instance.GetWeatherSnapshot();
        if (w == null)
        {
            _body.Children.Add(PopupParts.Small("Fetching weather from Open-Meteo…"));
            GlintUi.FitPopupHeight(this);
            return;
        }

        if (!string.IsNullOrEmpty(w.Error) && w.Daily.Count == 0)
        {
            _body.Children.Add(PopupParts.Small($"Could not load weather: {w.Error}"));
            GlintUi.FitPopupHeight(this);
            return;
        }

        bool f = SettingsStore.Current.GlintWeatherFahrenheit;
        string unit = f ? "°F" : "°C";
        var (glyph, hex, label) = GlintMetricsService.DescribeWeather(w.WeatherCode);

        // Hero block
        var heroLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = PopupParts.Glyph(glyph, 32);
        icon.Foreground = GlintUi.Brush(hex);
        icon.Margin = new Thickness(0, 0, 10, 0);
        heroLeft.Children.Add(icon);

        var tempStack = new StackPanel();
        double temp = GlintMetricsService.FormatTempValue(w.TempC, f);
        double feels = GlintMetricsService.FormatTempValue(w.FeelsLikeC, f);
        tempStack.Children.Add(GlintUi.TabularText($"{Math.Round(temp):0}{unit}", 26, FontWeights.Bold));
        tempStack.Children.Add(new TextBlock { Text = $"{label} · Feels {Math.Round(feels):0}{unit}", FontSize = 11.5, Opacity = 0.72 });
        heroLeft.Children.Add(tempStack);

        var placeTb = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(w.Region) ? w.City : $"{w.City}, {w.Region}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.75,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 140,
        };
        var hero = PopupParts.Line(heroLeft, placeTb);
        hero.Margin = new Thickness(0, 0, 0, 10);
        _body.Children.Add(hero);

        // Wind & Humidity pills
        var pills = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        pills.Children.Add(GlintUi.PillBadge(GlintUi.TabularText($"Wind {w.WindKmh:0.#} km/h", 11, FontWeights.SemiBold), GlintUi.HexSky));
        var humBadge = GlintUi.PillBadge(GlintUi.TabularText($"Humidity {w.Humidity}%", 11, FontWeights.SemiBold), GlintUi.HexPurple);
        humBadge.Margin = new Thickness(6, 0, 0, 0);
        pills.Children.Add(humBadge);
        _body.Children.Add(pills);

        // 6-hour strip
        if (w.Hourly.Count > 0)
        {
            var strip = new Grid();
            for (int i = 0; i < w.Hourly.Count; i++)
                strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (int i = 0; i < w.Hourly.Count; i++)
            {
                var hPt = w.Hourly[i];
                var (hGlyph, hHex, _) = GlintMetricsService.DescribeWeather(hPt.Code);
                var col = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                col.Children.Add(GlintUi.TabularText(hPt.Time.ToString("HH:mm", CultureInfo.InvariantCulture), 10.5, FontWeights.Normal));
                var hIc = PopupParts.Glyph(hGlyph, 14);
                hIc.Foreground = GlintUi.Brush(hHex);
                hIc.Margin = new Thickness(0, 4, 0, 4);
                col.Children.Add(hIc);
                col.Children.Add(GlintUi.TabularText($"{Math.Round(GlintMetricsService.FormatTempValue(hPt.TempC, f)):0}°", 11.5, FontWeights.SemiBold));
                Grid.SetColumn(col, i);
                strip.Children.Add(col);
            }
            var stripCard = GlintUi.CardSurface(strip, new Thickness(8, 7, 8, 7));
            stripCard.Margin = new Thickness(0, 0, 0, 10);
            _body.Children.Add(stripCard);
        }

        // 5-day forecast with High/Low range bars
        if (w.Daily.Count > 0)
        {
            double globalMin = w.Daily.Min(d => d.MinC);
            double globalMax = w.Daily.Max(d => d.MaxC);
            double span = Math.Max(1.0, globalMax - globalMin);

            var daysStack = new StackPanel();
            foreach (var d in w.Daily)
            {
                var (dGlyph, dHex, _) = GlintMetricsService.DescribeWeather(d.Code);
                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

                string dayName = d.Date.Date == DateTime.Today ? "Today" : d.Date.ToString("ddd", CultureInfo.CurrentCulture);
                var dayTb = new TextBlock { Text = dayName, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
                var ic = PopupParts.Glyph(dGlyph, 13);
                ic.Foreground = GlintUi.Brush(dHex);
                var loTb = GlintUi.TabularText($"{Math.Round(GlintMetricsService.FormatTempValue(d.MinC, f)):0}°", 11, FontWeights.Normal);
                loTb.Opacity = 0.65;
                loTb.HorizontalAlignment = HorizontalAlignment.Right;

                var hiTb = GlintUi.TabularText($"{Math.Round(GlintMetricsService.FormatTempValue(d.MaxC, f)):0}°", 11.5, FontWeights.SemiBold);
                hiTb.HorizontalAlignment = HorizontalAlignment.Right;

                const double barTotalW = 100.0;
                double leftFrac = Math.Clamp((d.MinC - globalMin) / span, 0, 1);
                double widthFrac = Math.Clamp((d.MaxC - d.MinC) / span, 0.12, 1);
                var barGrid = new Grid { Width = barTotalW, Height = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
                var track = new Border { CornerRadius = new CornerRadius(2.5) };
                track.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
                var rangeFill = new Border
                {
                    CornerRadius = new CornerRadius(2.5),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(leftFrac * barTotalW, 0, 0, 0),
                    Width = Math.Max(8, widthFrac * barTotalW),
                    Background = new LinearGradientBrush(GlintUi.ParseColor(GlintUi.HexSky), GlintUi.ParseColor(GlintUi.HexWarn), 0),
                };
                barGrid.Children.Add(track);
                barGrid.Children.Add(rangeFill);

                Grid.SetColumn(dayTb, 0);
                Grid.SetColumn(ic, 1);
                Grid.SetColumn(loTb, 2);
                Grid.SetColumn(barGrid, 3);
                Grid.SetColumn(hiTb, 4);
                row.Children.Add(dayTb);
                row.Children.Add(ic);
                row.Children.Add(loTb);
                row.Children.Add(barGrid);
                row.Children.Add(hiTb);
                daysStack.Children.Add(row);
            }
            _body.Children.Add(GlintUi.CardSurface(daysStack, new Thickness(10, 6, 10, 6)));
        }

        GlintUi.FitPopupHeight(this);
    }
}

/// <summary>Binance public crypto ticker popup for BTC, ETH, SOL.</summary>
public sealed class GlintCryptoPopup : BarPopup
{
    private readonly StackPanel _list = new();
    private readonly TextBlock _updated = PopupParts.Small("");

    public GlintCryptoPopup() : base(340)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };

        var title = PopupParts.Title("Crypto Prices");
        title.Margin = new Thickness(0);
        var refreshBtn = GlintUi.ActionPillButton("Refresh", () => GlintMetricsService.Instance.EnsureCryptoIfDue(force: true));
        var head = PopupParts.Line(title, refreshBtn);
        head.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(head);

        root.Children.Add(_list);
        _updated.FontSize = 10.5;
        _updated.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(_updated);

        Content = root;
        GlintMetricsService.Instance.CryptoUpdated += OnCryptoUpdated;
        Closed += (_, _) => GlintMetricsService.Instance.CryptoUpdated -= OnCryptoUpdated;

        Render();
        GlintMetricsService.Instance.EnsureCryptoIfDue();
    }

    private void OnCryptoUpdated() => Dispatcher.BeginInvoke(Render);

    private void Render()
    {
        _list.Children.Clear();
        var snap = GlintMetricsService.Instance.GetCryptoSnapshot();
        if (snap == null)
        {
            _list.Children.Add(PopupParts.Small("Loading Binance market prices…"));
            GlintUi.FitPopupHeight(this);
            return;
        }

        if (snap.Assets == null || snap.Assets.Count == 0)
        {
            _list.Children.Add(PopupParts.Small($"Unavailable: {snap.Error ?? "Network error"}"));
            GlintUi.FitPopupHeight(this);
            return;
        }

        foreach (var a in snap.Assets)
        {
            bool up = a.Change24hPercent >= 0;
            string hex = up ? GlintUi.HexGood : GlintUi.HexBad;

            var left = new StackPanel();
            left.Children.Add(new TextBlock { Text = $"{a.Name} ({a.Code})", FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            string range = a.Low24hUsd >= 100
                ? $"24h L ${a.Low24hUsd:N0} · H ${a.High24hUsd:N0}"
                : $"24h L ${a.Low24hUsd:N2} · H ${a.High24hUsd:N2}";
            left.Children.Add(new TextBlock { Text = range, FontSize = 10.5, Opacity = 0.6 });

            var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            string priceStr = a.PriceUsd >= 100 ? $"${a.PriceUsd:N2}" : $"${a.PriceUsd:N3}";
            var priceTb = GlintUi.TabularText(priceStr, 13.5, FontWeights.Bold);
            priceTb.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(priceTb);

            var pctTb = GlintUi.TabularText($"{(up ? "+" : "")}{a.Change24hPercent:0.00}%", 11, FontWeights.SemiBold);
            pctTb.Foreground = GlintUi.Brush(hex);
            var badge = GlintUi.PillBadge(pctTb, hex);
            badge.HorizontalAlignment = HorizontalAlignment.Right;
            badge.Margin = new Thickness(0, 3, 0, 0);
            right.Children.Add(badge);

            var card = GlintUi.CardSurface(PopupParts.Line(left, right), new Thickness(10, 8, 10, 8));
            card.Margin = new Thickness(0, 0, 0, 7);
            _list.Children.Add(card);
        }

        _updated.Text = $"Binance 24h · Updated {snap.FetchedAt.ToLocalTime():HH:mm:ss}";
        GlintUi.FitPopupHeight(this);
    }
}

/// <summary>Interactive currency converter popup (USD, BRL, EUR, GBP, JPY, ARS).</summary>
public sealed class GlintCurrencyPopup : BarPopup
{
    private readonly TextBox _amountBox;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _meta = PopupParts.Small("");
    private string _baseCode = "USD";
    private readonly Dictionary<string, Button> _baseButtons = new();

    public GlintCurrencyPopup() : base(330)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };

        var title = PopupParts.Title("Currency Exchange");
        title.Margin = new Thickness(0);
        var refreshBtn = GlintUi.ActionPillButton("Refresh", () => GlintMetricsService.Instance.EnsureCurrencyIfDue(force: true));
        var head = PopupParts.Line(title, refreshBtn);
        head.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(head);

        // Amount + quick base selector
        var inputGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _amountBox = new TextBox
        {
            Text = "1",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _amountBox.SetResourceReference(Control.BackgroundProperty, "Brush.Field");
        _amountBox.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        _amountBox.SetResourceReference(Control.BorderBrushProperty, "Brush.Separator");
        _amountBox.TextChanged += (_, _) => Render();

        var basePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (string code in new[] { "USD", "EUR", "BRL", "GBP" })
        {
            string c = code;
            var b = GlintUi.ActionPillButton(c, () =>
            {
                _baseCode = c;
                UpdateBaseButtons();
                Render();
            });
            b.Margin = new Thickness(2, 0, 0, 0);
            _baseButtons[c] = b;
            basePanel.Children.Add(b);
        }

        Grid.SetColumn(_amountBox, 0);
        Grid.SetColumn(basePanel, 2);
        inputGrid.Children.Add(_amountBox);
        inputGrid.Children.Add(basePanel);
        root.Children.Add(inputGrid);

        root.Children.Add(GlintUi.CardSurface(_rows, new Thickness(10, 6, 10, 6)));
        _meta.FontSize = 10.5;
        _meta.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(_meta);

        Content = root;
        UpdateBaseButtons();
        GlintMetricsService.Instance.CurrencyUpdated += OnCurrencyUpdated;
        Closed += (_, _) => GlintMetricsService.Instance.CurrencyUpdated -= OnCurrencyUpdated;

        Render();
        GlintMetricsService.Instance.EnsureCurrencyIfDue();
    }

    private void OnCurrencyUpdated() => Dispatcher.BeginInvoke(Render);

    private void UpdateBaseButtons()
    {
        foreach (var (code, btn) in _baseButtons)
        {
            if (code == _baseCode)
                btn.Background = GlintUi.Brush(GlintUi.HexSky);
            else
                btn.SetResourceReference(Control.BackgroundProperty, "Brush.Hover");
        }
    }

    private void Render()
    {
        _rows.Children.Clear();
        var snap = GlintMetricsService.Instance.GetCurrencySnapshot();
        if (snap == null)
        {
            _rows.Children.Add(PopupParts.Small("Loading exchange rates…"));
            GlintUi.FitPopupHeight(this);
            return;
        }
        if (snap.RatesFromUsd == null || snap.RatesFromUsd.Count <= 1)
        {
            _rows.Children.Add(PopupParts.Small($"Unavailable: {snap.Error ?? "Network error"}"));
            GlintUi.FitPopupHeight(this);
            return;
        }

        string raw = (_amountBox.Text ?? "").Trim().Replace(',', '.');
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) || amount < 0)
            amount = 0;

        double baseRateFromUsd = snap.RatesFromUsd.TryGetValue(_baseCode, out double br) && br > 0 ? br : 1.0;
        double usdAmount = amount / baseRateFromUsd;

        (string Code, string Name, string Symbol)[] targets =
        {
            ("USD", "US Dollar", "$"),
            ("BRL", "Brazilian Real", "R$"),
            ("EUR", "Euro", "€"),
            ("GBP", "British Pound", "£"),
            ("JPY", "Japanese Yen", "¥"),
            ("ARS", "Argentine Peso", "$"),
        };

        foreach (var (code, name, sym) in targets)
        {
            if (!snap.RatesFromUsd.TryGetValue(code, out double rate)) continue;
            double converted = usdAmount * rate;
            string formatted = code == "JPY" ? $"{sym}{converted:N0}" : $"{sym}{converted:N2}";

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock { Text = code, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Width = 38 });
            left.Children.Add(new TextBlock { Text = name, FontSize = 11.5, Opacity = 0.65 });

            var valTb = GlintUi.TabularText(formatted, 13, FontWeights.SemiBold);
            var row = PopupParts.Line(left, valTb);
            row.Margin = new Thickness(0, 4, 0, 4);
            _rows.Children.Add(row);
        }

        _meta.Text = $"Source: {snap.Source} · Cached {snap.FetchedAt.ToLocalTime():HH:mm}";
        GlintUi.FitPopupHeight(this);
    }
}

/// <summary>Day, Month, and Year progress with time remaining until midnight.</summary>
public sealed class GlintDayProgressPopup : BarPopup
{
    private readonly TextBlock _remainingTb;
    private readonly Border _dayFill, _monthFill, _yearFill;
    private readonly TextBlock _dayVal, _monthVal, _yearVal;
    private readonly DispatcherTimer _timer;

    public GlintDayProgressPopup() : base(300)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(PopupParts.Title("Day & Year Progress"));

        _remainingTb = GlintUi.TabularText("", 13, FontWeights.SemiBold);
        _remainingTb.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_remainingTb);

        var cardStack = new StackPanel();
        cardStack.Children.Add(BuildBarRow("Today", GlintUi.HexGood, out _dayVal, out _dayFill));
        cardStack.Children.Add(BuildBarRow("This Month", GlintUi.HexSky, out _monthVal, out _monthFill));
        cardStack.Children.Add(BuildBarRow("This Year", GlintUi.HexPurple, out _yearVal, out _yearFill));
        root.Children.Add(GlintUi.CardSurface(cardStack, new Thickness(10, 8, 10, 8)));

        Content = root;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => _timer.Stop();
        Refresh();
        _timer.Start();
    }

    private static StackPanel BuildBarRow(string label, string hex, out TextBlock valTb, out Border fill)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
        valTb = GlintUi.TabularText("0%", 12, FontWeights.SemiBold);
        sp.Children.Add(PopupParts.Line(new TextBlock { Text = label, FontSize = 12, Opacity = 0.8 }, valTb));

        var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 5, 0, 0) };
        track.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        fill = new Border
        {
            Height = 6,
            Width = 10,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = GlintUi.Brush(hex),
        };
        var bar = new Grid();
        bar.Children.Add(track);
        bar.Children.Add(fill);
        sp.Children.Add(bar);
        return sp;
    }

    private void Refresh()
    {
        var dp = GlintMetricsService.GetDayProgress();
        _remainingTb.Text = $"{(int)dp.TimeLeftToday.TotalHours}h {dp.TimeLeftToday.Minutes:00}m left until midnight";

        const double barW = 250.0;
        _dayVal.Text = $"{dp.DayPercent:0.0}%";
        _dayFill.Width = Math.Clamp(barW * dp.DayPercent / 100.0, 4, barW);

        _monthVal.Text = $"{dp.MonthPercent:0.0}%";
        _monthFill.Width = Math.Clamp(barW * dp.MonthPercent / 100.0, 4, barW);

        _yearVal.Text = $"{dp.YearPercent:0.0}%";
        _yearFill.Width = Math.Clamp(barW * dp.YearPercent / 100.0, 4, barW);
    }
}
