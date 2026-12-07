using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nimbus.Core;
using Windows.ApplicationModel;
using Windows.Media.Control;

namespace Nimbus.OpenPixel;

public sealed record LyricLine(double TimestampSec, string Text);

public sealed record AppAudioSession(
    int ProcessId,
    string ProcessName,
    string DisplayName,
    float Volume,
    bool IsMuted,
    ImageSource Icon);

public sealed class RichMediaState
{
    public bool HasSession { get; init; }
    public bool IsPlaying { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string SourceAppName { get; init; } = "";
    public ImageSource AlbumArt { get; init; }
    public ImageSource SourceAppIcon { get; init; }
    public Color DominantColor { get; init; } = Color.FromRgb(0x0A, 0x84, 0xFF);
    public Color SecondaryColor { get; init; } = Color.FromRgb(0x16, 0x24, 0x3D);
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public DateTimeOffset TimelineUpdatedAt { get; init; }
    public bool CanSeek { get; init; }
    public string TrackKey => $"{Title}||{Artist}";
}

/// <summary>
/// Provides rich SMTC media state, vibrant album art color extraction, universal auto-loop,
/// LRCLIB synced lyrics, and CoreAudio peak metering / per-app volume control.
/// </summary>
public sealed class OpenPixelMediaService
{
    public static OpenPixelMediaService Instance { get; } = new();

    private static readonly Color DefaultDominant = Color.FromRgb(0x0A, 0x84, 0xFF);
    private static readonly Color DefaultSecondary = Color.FromRgb(0x16, 0x24, 0x3D);

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Regex TagStripRegex = new(
        @"\s*[\(\[](?:official\s*(?:music\s*)?video|official\s*audio|lyric\s*video|lyrics?|audio|visualizer|hd|4k|mv|hq|remastered(?:\s*\d{4})?|(?:feat|ft)\.?\s*[^\)\]]*)[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LrcLineRegex = new(
        @"\[(\d{1,3}):(\d{2})(?:[\.:](\d{1,3}))?\]",
        RegexOptions.Compiled);
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".flv", ".wmv", ".m4v"
    };

    private readonly SemaphoreSlim _managerLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (Color Dom, Color Sec)> _colorCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Name, ImageSource Icon)> _appCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<LyricLine>> _lyricsCache = new(StringComparer.Ordinal);

    private GlobalSystemMediaTransportControlsSessionManager _manager;
    private DateTimeOffset _lastAutoLoopAt = DateTimeOffset.MinValue;
    private string _cachedArtKey;
    private ImageSource _cachedArtImage;

    private OpenPixelMediaService() { }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Nimbus-OpenPixel/1.0");
        return client;
    }

    public bool LoopEnabled
    {
        get => SettingsStore.Current.OpenPixelMediaLoop;
        set
        {
            if (SettingsStore.Current.OpenPixelMediaLoop == value) return;
            SettingsStore.Current.OpenPixelMediaLoop = value;
            SettingsStore.Save();
        }
    }

    private async Task<GlobalSystemMediaTransportControlsSessionManager> GetManagerAsync()
    {
        if (_manager != null) return _manager;
        await _managerLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_manager == null)
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        }
        catch { }
        finally
        {
            _managerLock.Release();
        }
        return _manager;
    }

    private static bool IsWebView2(GlobalSystemMediaTransportControlsSession session) =>
        session?.SourceAppUserModelId?.Contains("msedgewebview2", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session?.GetPlaybackInfo()?.PlaybackStatus ==
                   GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch { return false; }
    }

    private async Task<GlobalSystemMediaTransportControlsSession> GetActiveSessionAsync()
    {
        try
        {
            var mgr = await GetManagerAsync().ConfigureAwait(false);
            if (mgr == null) return null;

            var cur = mgr.GetCurrentSession();
            var sessions = mgr.GetSessions();

            if (IsPlaying(cur) && !IsWebView2(cur))
                return cur;

            var playingNonWebView = sessions.FirstOrDefault(s => IsPlaying(s) && !IsWebView2(s));
            if (playingNonWebView != null)
                return playingNonWebView;

            var anyPlaying = sessions.FirstOrDefault(IsPlaying);
            if (anyPlaying != null)
                return anyPlaying;

            if (cur != null && !IsWebView2(cur))
                return cur;

            return sessions.FirstOrDefault(s => !IsWebView2(s)) ?? cur ?? sessions.FirstOrDefault();
        }
        catch { return null; }
    }

    public async Task<RichMediaState> GetStateAsync()
    {
        var session = await GetActiveSessionAsync().ConfigureAwait(false);
        if (session == null)
            return new RichMediaState { HasSession = false };

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var tl = session.GetTimelineProperties();

            string title = props?.Title?.Trim() ?? "";
            string artist = props?.Artist?.Trim() ?? "";
            string album = props?.AlbumTitle?.Trim() ?? "";
            bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            TimeSpan dur = tl != null && tl.EndTime > tl.StartTime ? tl.EndTime - tl.StartTime : TimeSpan.Zero;
            TimeSpan pos = tl != null ? tl.Position - tl.StartTime : TimeSpan.Zero;
            DateTimeOffset now = DateTimeOffset.UtcNow;

            if (playing && tl != null && tl.LastUpdatedTime > DateTimeOffset.MinValue)
            {
                var elapsed = now - tl.LastUpdatedTime;
                if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(12))
                    pos += elapsed;
            }
            if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
            if (dur > TimeSpan.Zero && pos > dur) pos = dur;

            string trackKey = $"{title}||{artist}";
            ImageSource art = await LoadThumbnailAsync(props, trackKey).ConfigureAwait(false);

            var (domColor, secColor) = ResolveColors(trackKey, art);
            var (appName, appIcon) = await ResolveSourceAppAsync(session.SourceAppUserModelId).ConfigureAwait(false);

            return new RichMediaState
            {
                HasSession = true,
                IsPlaying = playing,
                Title = title,
                Artist = artist,
                Album = album,
                SourceAppName = appName,
                AlbumArt = art,
                SourceAppIcon = appIcon,
                DominantColor = domColor,
                SecondaryColor = secColor,
                Position = pos,
                Duration = dur,
                TimelineUpdatedAt = now,
                CanSeek = playback?.Controls?.IsPlaybackPositionEnabled ?? false
            };
        }
        catch
        {
            return new RichMediaState { HasSession = false };
        }
    }

    private async Task<ImageSource> LoadThumbnailAsync(GlobalSystemMediaTransportControlsSessionMediaProperties props, string trackKey)
    {
        if (props?.Thumbnail == null)
        {
            if (string.Equals(_cachedArtKey, trackKey, StringComparison.Ordinal))
                return _cachedArtImage;
            return null;
        }

        try
        {
            using var rs = await props.Thumbnail.OpenReadAsync();
            using var ms = new MemoryStream();
            await rs.AsStreamForRead().CopyToAsync(ms).ConfigureAwait(false);
            if (ms.Length == 0) return null;
            ms.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _cachedArtKey = trackKey;
            _cachedArtImage = bmp;
            return bmp;
        }
        catch
        {
            return string.Equals(_cachedArtKey, trackKey, StringComparison.Ordinal) ? _cachedArtImage : null;
        }
    }

    private (Color Dom, Color Sec) ResolveColors(string trackKey, ImageSource art)
    {
        if (_colorCache.TryGetValue(trackKey, out var cached))
            return cached;

        if (art is not BitmapSource bs)
            return (DefaultDominant, DefaultSecondary);

        var extracted = ExtractDominantVibrantColor(bs);
        if (!string.IsNullOrWhiteSpace(trackKey.Replace("|", "")))
            _colorCache[trackKey] = extracted;
        return extracted;
    }

    private static (Color Dom, Color Sec) ExtractDominantVibrantColor(BitmapSource source)
    {
        try
        {
            if (source.PixelWidth <= 0 || source.PixelHeight <= 0)
                return (DefaultDominant, DefaultSecondary);

            double sx = 24.0 / source.PixelWidth;
            double sy = 24.0 / source.PixelHeight;
            var scaled = new TransformedBitmap(source, new ScaleTransform(sx, sy));
            var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);

            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w <= 0 || h <= 0) return (DefaultDominant, DefaultSecondary);

            int stride = w * 4;
            var pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);

            var weights = new double[12];
            var sumR = new double[12];
            var sumG = new double[12];
            var sumB = new double[12];

            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 128) continue;

                double b = pixels[i] / 255.0;
                double g = pixels[i + 1] / 255.0;
                double r = pixels[i + 2] / 255.0;

                double max = Math.Max(r, Math.Max(g, b));
                double min = Math.Min(r, Math.Min(g, b));
                double d = max - min;
                double l = (max + min) * 0.5;
                if (l < 0.12 || l > 0.88 || d < 0.01) continue;

                double s = d / (1.0 - Math.Abs(2.0 * l - 1.0));
                if (s < 0.18) continue;

                double hue;
                if (max == r)
                    hue = 60.0 * (((g - b) / d) % 6.0);
                else if (max == g)
                    hue = 60.0 * (((b - r) / d) + 2.0);
                else
                    hue = 60.0 * (((r - g) / d) + 4.0);
                if (hue < 0) hue += 360.0;

                int bucket = ((int)(hue / 30.0)) % 12;
                double weight = s * s * (1.0 - Math.Abs(l - 0.5) * 0.5);

                weights[bucket] += weight;
                sumR[bucket] += r * weight;
                sumG[bucket] += g * weight;
                sumB[bucket] += b * weight;
            }

            int best1 = -1;
            double maxW1 = 0;
            for (int b = 0; b < 12; b++)
            {
                if (weights[b] > maxW1)
                {
                    maxW1 = weights[b];
                    best1 = b;
                }
            }

            if (best1 < 0 || maxW1 <= 0)
                return (DefaultDominant, DefaultSecondary);

            Color dom = Color.FromRgb(
                (byte)Math.Clamp(sumR[best1] / maxW1 * 255.0, 0, 255),
                (byte)Math.Clamp(sumG[best1] / maxW1 * 255.0, 0, 255),
                (byte)Math.Clamp(sumB[best1] / maxW1 * 255.0, 0, 255));

            int best2 = -1;
            double maxW2 = 0;
            for (int b = 0; b < 12; b++)
            {
                int dist = Math.Abs(b - best1);
                if (dist > 6) dist = 12 - dist;
                if (dist < 2) continue;

                if (weights[b] > maxW2)
                {
                    maxW2 = weights[b];
                    best2 = b;
                }
            }

            Color sec;
            if (best2 >= 0 && maxW2 > maxW1 * 0.15)
            {
                sec = Color.FromRgb(
                    (byte)Math.Clamp(sumR[best2] / maxW2 * 255.0 * 0.55, 0, 255),
                    (byte)Math.Clamp(sumG[best2] / maxW2 * 255.0 * 0.55, 0, 255),
                    (byte)Math.Clamp(sumB[best2] / maxW2 * 255.0 * 0.55, 0, 255));
            }
            else
            {
                sec = Color.FromRgb(
                    (byte)Math.Clamp(dom.R * 0.35, 0, 255),
                    (byte)Math.Clamp(dom.G * 0.35, 0, 255),
                    (byte)Math.Clamp(dom.B * 0.45, 0, 255));
            }

            return (dom, sec);
        }
        catch
        {
            return (DefaultDominant, DefaultSecondary);
        }
    }

    private async Task<(string Name, ImageSource Icon)> ResolveSourceAppAsync(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid))
            return ("Media", null);

        if (_appCache.TryGetValue(aumid, out var cached) && cached.Icon != null)
            return cached;

        string name = null;
        ImageSource icon = null;

        // 1. UWP / packaged AppInfo lookup
        if (aumid.Contains('!'))
        {
            try
            {
                var info = AppInfo.GetFromAppUserModelId(aumid);
                if (info != null)
                {
                    name = info.DisplayInfo?.DisplayName;
                    var logoRef = info.DisplayInfo?.GetLogo(new Windows.Foundation.Size(64, 64));
                    if (logoRef != null)
                    {
                        using var stream = await logoRef.OpenReadAsync();
                        using var ms = new MemoryStream();
                        await stream.AsStreamForRead().CopyToAsync(ms).ConfigureAwait(false);
                        if (ms.Length > 0)
                        {
                            ms.Position = 0;
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.StreamSource = ms;
                            bmp.EndInit();
                            bmp.Freeze();
                            icon = bmp;
                        }
                    }
                }
            }
            catch { }

            if (icon == null)
                try { icon = Nimbus.Native.ShellIcons.Get(@"shell:AppsFolder\" + aumid, 64); } catch { }
        }

        // 2. Win32 executable lookup
        if (string.IsNullOrWhiteSpace(name) || icon == null)
        {
            string procBase = Path.GetFileNameWithoutExtension(aumid);
            if (!string.IsNullOrWhiteSpace(procBase))
            {
                try
                {
                    foreach (var proc in Process.GetProcessesByName(procBase))
                    {
                        using (proc)
                        {
                            string exePath = null;
                            try { exePath = proc.MainModule?.FileName; } catch { }
                            if (string.IsNullOrEmpty(exePath))
                                exePath = Nimbus.Native.Win32.GetProcessPath((uint)proc.Id);

                            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                            {
                                if (string.IsNullOrWhiteSpace(name))
                                {
                                    try
                                    {
                                        var fvi = FileVersionInfo.GetVersionInfo(exePath);
                                        if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                                            name = fvi.FileDescription.Trim();
                                        else if (!string.IsNullOrWhiteSpace(fvi.ProductName))
                                            name = fvi.ProductName.Trim();
                                    }
                                    catch { }
                                }
                                icon ??= Nimbus.Native.ShellIcons.Get(exePath, 64);
                                break;
                            }
                        }
                    }
                }
                catch { }
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            string raw = Path.GetFileNameWithoutExtension(aumid);
            if (raw.Contains('!')) raw = raw.Split('!').Last();
            if (raw.Contains('.')) raw = raw.Split('.').Last();
            name = string.IsNullOrWhiteSpace(raw) ? aumid : CultureInfo.CurrentCulture.TextInfo.ToTitleCase(raw);
        }

        var result = (name, icon);
        _appCache[aumid] = result;
        return result;
    }

    public async Task PlayPauseAsync()
    {
        bool ok = false;
        var session = await GetActiveSessionAsync().ConfigureAwait(false);
        if (session != null)
        {
            try
            {
                bool playing = IsPlaying(session);
                ok = playing ? await session.TryPauseAsync() : await session.TryPlayAsync();
                if (!ok) ok = await session.TryTogglePlayPauseAsync();
            }
            catch { }
        }
        if (!ok) SendMediaKey(Nimbus.Native.Win32.VK_MEDIA_PLAY_PAUSE);
    }

    public async Task NextAsync()
    {
        bool ok = false;
        var session = await GetActiveSessionAsync().ConfigureAwait(false);
        if (session != null)
            try { ok = await session.TrySkipNextAsync(); } catch { }
        if (!ok) SendMediaKey(Nimbus.Native.Win32.VK_MEDIA_NEXT_TRACK);
    }

    public async Task PreviousAsync()
    {
        bool ok = false;
        var session = await GetActiveSessionAsync().ConfigureAwait(false);
        if (session != null)
            try { ok = await session.TrySkipPreviousAsync(); } catch { }
        if (!ok) SendMediaKey(Nimbus.Native.Win32.VK_MEDIA_PREV_TRACK);
    }

    public async Task SeekAsync(TimeSpan pos)
    {
        if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
        var session = await GetActiveSessionAsync().ConfigureAwait(false);
        if (session != null)
            try { await session.TryChangePlaybackPositionAsync(pos.Ticks); } catch { }
    }

    public async Task CheckAutoLoopAsync(RichMediaState state)
    {
        if (!LoopEnabled || state == null || !state.HasSession || !state.IsPlaying) return;
        if (!state.CanSeek || state.Duration.TotalSeconds <= 5.0) return;

        TimeSpan elapsed = state.TimelineUpdatedAt > DateTimeOffset.MinValue
            ? DateTimeOffset.UtcNow - state.TimelineUpdatedAt
            : TimeSpan.Zero;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        double livePos = (state.Position + elapsed).TotalSeconds;
        if (livePos >= state.Duration.TotalSeconds - 1.5)
        {
            if ((DateTimeOffset.UtcNow - _lastAutoLoopAt).TotalSeconds < 4.0) return;
            _lastAutoLoopAt = DateTimeOffset.UtcNow;
            await SeekAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
    }

    private static void SendMediaKey(byte vk)
    {
        Nimbus.Native.Win32.keybd_event(vk, 0, 0, UIntPtr.Zero);
        Nimbus.Native.Win32.keybd_event(vk, 0, Nimbus.Native.Win32.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    // ---------- Synced Lyrics (LRCLIB) ----------

    public async Task<IReadOnlyList<LyricLine>> GetLyricsAsync(RichMediaState state, CancellationToken ct = default)
    {
        if (state == null || !state.HasSession || string.IsNullOrWhiteSpace(state.Title))
            return Array.Empty<LyricLine>();

        string ext = Path.GetExtension(state.Title.Trim());
        if (string.IsNullOrWhiteSpace(state.Artist) && VideoExtensions.Contains(ext))
            return Array.Empty<LyricLine>();

        string key = state.TrackKey;
        if (_lyricsCache.TryGetValue(key, out var cached))
            return cached;

        var (cleanTitle, cleanArtist) = SanitizeTitleAndArtist(state.Title, state.Artist);
        if (string.IsNullOrWhiteSpace(cleanTitle))
            return Array.Empty<LyricLine>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(6));

        IReadOnlyList<LyricLine> lines = Array.Empty<LyricLine>();
        try
        {
            lines = await QueryLrcLibGetAsync(cleanTitle, cleanArtist, state.Album, state.Duration, cts.Token).ConfigureAwait(false);
            if (lines.Count == 0)
                lines = await QueryLrcLibSearchAsync(cleanTitle, cleanArtist, state.Duration, cts.Token).ConfigureAwait(false);

            _lyricsCache[key] = lines;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Network timeout / failure: return empty without poisoning cache permanently
        }

        return lines;
    }

    private static (string Title, string Artist) SanitizeTitleAndArtist(string rawTitle, string rawArtist)
    {
        string artist = rawArtist?.Trim() ?? "";
        string title = rawTitle?.Trim() ?? "";

        bool artistWasTopicOrVevo = false;
        if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
        {
            artist = artist[..^8].Trim();
            artistWasTopicOrVevo = true;
        }
        else if (artist.EndsWith("VEVO", StringComparison.OrdinalIgnoreCase) && artist.Length > 4)
        {
            artist = artist[..^4].Trim();
            artistWasTopicOrVevo = true;
        }

        title = TagStripRegex.Replace(title, "").Trim();

        if (string.IsNullOrWhiteSpace(artist) || artistWasTopicOrVevo)
        {
            foreach (var sep in new[] { " - ", " — ", " – " })
            {
                int idx = title.IndexOf(sep, StringComparison.Ordinal);
                if (idx > 0 && idx + sep.Length < title.Length)
                {
                    string left = title[..idx].Trim();
                    string right = title[(idx + sep.Length)..].Trim();
                    if (!string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right))
                    {
                        if (string.IsNullOrWhiteSpace(artist)) artist = left;
                        title = right;
                        break;
                    }
                }
            }
        }

        artist = TagStripRegex.Replace(artist, "").Trim();
        return (title, artist);
    }

    private static async Task<IReadOnlyList<LyricLine>> QueryLrcLibGetAsync(
        string title, string artist, string album, TimeSpan duration, CancellationToken ct)
    {
        var qs = new List<string> { "track_name=" + Uri.EscapeDataString(title) };
        if (!string.IsNullOrWhiteSpace(artist))
            qs.Add("artist_name=" + Uri.EscapeDataString(artist));
        if (!string.IsNullOrWhiteSpace(album))
            qs.Add("album_name=" + Uri.EscapeDataString(album));
        if (duration.TotalSeconds > 1)
            qs.Add("duration=" + ((int)Math.Round(duration.TotalSeconds)).ToString(CultureInfo.InvariantCulture));

        string url = "https://lrclib.net/api/get?" + string.Join("&", qs);
        using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return Array.Empty<LyricLine>();

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        return ParseLyricElement(doc.RootElement);
    }

    private static async Task<IReadOnlyList<LyricLine>> QueryLrcLibSearchAsync(
        string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        string q = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
        string url = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(q);
        using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return Array.Empty<LyricLine>();

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return Array.Empty<LyricLine>();

        JsonElement? bestSynced = null;
        double bestSyncedDelta = double.MaxValue;
        JsonElement? bestPlain = null;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            string synced = item.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String
                ? sl.GetString() : null;
            string plain = item.TryGetProperty("plainLyrics", out var pl) && pl.ValueKind == JsonValueKind.String
                ? pl.GetString() : null;

            double delta = double.MaxValue;
            if (duration.TotalSeconds > 1 && item.TryGetProperty("duration", out var dProp) && dProp.TryGetDouble(out double d))
                delta = Math.Abs(d - duration.TotalSeconds);

            if (!string.IsNullOrWhiteSpace(synced))
            {
                if (bestSynced == null || delta < bestSyncedDelta)
                {
                    bestSynced = item;
                    bestSyncedDelta = delta;
                }
            }
            else if (!string.IsNullOrWhiteSpace(plain) && bestPlain == null)
            {
                bestPlain = item;
            }
        }

        if (bestSynced.HasValue) return ParseLyricElement(bestSynced.Value);
        if (bestPlain.HasValue) return ParseLyricElement(bestPlain.Value);
        return Array.Empty<LyricLine>();
    }

    private static IReadOnlyList<LyricLine> ParseLyricElement(JsonElement el)
    {
        if (el.TryGetProperty("syncedLyrics", out var syncedProp) && syncedProp.ValueKind == JsonValueKind.String)
        {
            string synced = syncedProp.GetString();
            if (!string.IsNullOrWhiteSpace(synced))
            {
                var parsed = ParseLrc(synced);
                if (parsed.Count > 0) return parsed;
            }
        }

        if (el.TryGetProperty("plainLyrics", out var plainProp) && plainProp.ValueKind == JsonValueKind.String)
        {
            string plain = plainProp.GetString();
            if (!string.IsNullOrWhiteSpace(plain))
            {
                var lines = new List<LyricLine>();
                foreach (var raw in plain.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                {
                    string t = raw.Trim();
                    if (t.Length > 0) lines.Add(new LyricLine(-1, t));
                }
                if (lines.Count > 0) return lines;
            }
        }

        return Array.Empty<LyricLine>();
    }

    private static List<LyricLine> ParseLrc(string lrc)
    {
        var result = new List<LyricLine>();
        foreach (var rawLine in lrc.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var matches = LrcLineRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = LrcLineRegex.Replace(rawLine, "").Trim();
            if (text.Length == 0) text = "♪";

            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int sec = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                double frac = 0;
                if (m.Groups[3].Success)
                {
                    string f = m.Groups[3].Value;
                    frac = int.Parse(f, CultureInfo.InvariantCulture) / Math.Pow(10, f.Length);
                }
                result.Add(new LyricLine(min * 60.0 + sec + frac, text));
            }
        }
        result.Sort((a, b) => a.TimestampSec.CompareTo(b.TimestampSec));
        return result;
    }

    public static int GetActiveLyricIndex(IReadOnlyList<LyricLine> lines, double positionSec)
    {
        if (lines == null || lines.Count == 0) return -1;
        if (lines[0].TimestampSec < 0) return -1;

        double target = positionSec + 0.18;
        int lo = 0, hi = lines.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (lines[mid].TimestampSec <= target)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans;
    }

    // ---------- CoreAudio Peak Meter & Per-App Volume Mixer ----------

    public float GetRenderPeakLevel() => CoreAudioInterop.GetRenderPeakLevel();

    public List<AppAudioSession> GetAppAudioSessions() => CoreAudioInterop.GetAppAudioSessions();

    public void SetAppVolume(string processName, float scalar) => CoreAudioInterop.SetAppVolume(processName, scalar);

    public void ToggleAppMute(string processName) => CoreAudioInterop.ToggleAppMute(processName);

    internal static class CoreAudioInterop
    {
        private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-475B-9D00-04689241205A");
        private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        private static readonly object PeakLock = new();

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [ComImport, Guid("C02216F6-8C67-475B-9D00-04689241205A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float pfPeak);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid ctx);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid ctx);
            [PreserveSig] int GetGroupingParam(out Guid param);
            [PreserveSig] int SetGroupingParam(ref Guid param, ref Guid ctx);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        private static IMMDevice GetDefaultRenderDevice(out IMMDeviceEnumerator enumerator)
        {
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator));
            if (enumerator == null) return null;
            if (enumerator.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out var device) != 0)
                return null;
            return device;
        }

        private static void ReleaseCom(object com)
        {
            if (com != null && Marshal.IsComObject(com))
                try { Marshal.ReleaseComObject(com); } catch { }
        }

        public static float GetRenderPeakLevel()
        {
            lock (PeakLock)
            {
                IMMDeviceEnumerator enumerator = null;
                IMMDevice device = null;
                object meterObj = null;
                try
                {
                    device = GetDefaultRenderDevice(out enumerator);
                    if (device == null) return 0f;
                    var iid = IidIAudioMeterInformation;
                    if (device.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out meterObj) != 0)
                        return 0f;
                    if (meterObj is IAudioMeterInformation meter && meter.GetPeakValue(out float peak) == 0)
                        return Math.Clamp(peak, 0f, 1f);
                }
                catch { }
                finally
                {
                    ReleaseCom(meterObj);
                    ReleaseCom(device);
                    ReleaseCom(enumerator);
                }
                return 0f;
            }
        }

        public static List<AppAudioSession> GetAppAudioSessions()
        {
            var result = new List<AppAudioSession>();
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            object mgrObj = null;
            IAudioSessionEnumerator sessions = null;

            try
            {
                device = GetDefaultRenderDevice(out enumerator);
                if (device == null) return result;

                var iid = IidIAudioSessionManager2;
                if (device.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out mgrObj) != 0 || mgrObj is not IAudioSessionManager2 mgr)
                    return result;

                if (mgr.GetSessionEnumerator(out sessions) != 0 || sessions == null)
                    return result;

                sessions.GetCount(out int count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl2 ctl = null;
                    try
                    {
                        if (sessions.GetSession(i, out ctl) != 0 || ctl == null) continue;
                        if (ctl.IsSystemSoundsSession() == 0) continue;
                        if (ctl.GetState(out int state) == 0 && state == 2) continue; // AudioSessionStateExpired

                        if (ctl is not ISimpleAudioVolume vol) continue;
                        if (ctl.GetProcessId(out uint pid) != 0 || pid == 0) continue;

                        string procName = null;
                        string displayName = null;
                        string exePath = null;
                        try
                        {
                            using var proc = Process.GetProcessById((int)pid);
                            procName = proc.ProcessName;
                            try { exePath = proc.MainModule?.FileName; } catch { }
                            if (string.IsNullOrEmpty(exePath))
                                exePath = Nimbus.Native.Win32.GetProcessPath(pid);

                            if (!string.IsNullOrEmpty(exePath))
                            {
                                try
                                {
                                    var fvi = FileVersionInfo.GetVersionInfo(exePath);
                                    if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                                        displayName = fvi.FileDescription.Trim();
                                }
                                catch { }
                            }
                        }
                        catch { continue; }

                        if (string.IsNullOrWhiteSpace(procName) || !seen.Add(procName))
                            continue;

                        if (string.IsNullOrWhiteSpace(displayName))
                        {
                            if (ctl.GetDisplayName(out string dn) == 0 && !string.IsNullOrWhiteSpace(dn) && !dn.StartsWith("@"))
                                displayName = dn.Trim();
                            else
                                displayName = procName;
                        }

                        vol.GetMasterVolume(out float volume);
                        vol.GetMute(out bool muted);
                        ImageSource icon = !string.IsNullOrEmpty(exePath)
                            ? Nimbus.Native.ShellIcons.Get(exePath, 48)
                            : null;

                        result.Add(new AppAudioSession(
                            (int)pid,
                            procName,
                            displayName,
                            Math.Clamp(volume, 0f, 1f),
                            muted,
                            icon));
                    }
                    catch { }
                    finally
                    {
                        ReleaseCom(ctl);
                    }
                }
            }
            catch { }
            finally
            {
                ReleaseCom(sessions);
                ReleaseCom(mgrObj);
                ReleaseCom(device);
                ReleaseCom(enumerator);
            }

            result.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase));
            return result;
        }

        public static void SetAppVolume(string processName, float scalar)
        {
            if (string.IsNullOrWhiteSpace(processName)) return;
            float clamped = Math.Clamp(scalar, 0f, 1f);
            ForMatchingSessions(processName, vol =>
            {
                var ctx = Guid.Empty;
                vol.SetMasterVolume(clamped, ref ctx);
                if (clamped > 0f) vol.SetMute(false, ref ctx);
            });
        }

        public static void ToggleAppMute(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return;
            bool? targetMute = null;
            ForMatchingSessions(processName, vol =>
            {
                if (!targetMute.HasValue)
                {
                    vol.GetMute(out bool current);
                    targetMute = !current;
                }
                var ctx = Guid.Empty;
                vol.SetMute(targetMute.Value, ref ctx);
            });
        }

        private static void ForMatchingSessions(string processName, Action<ISimpleAudioVolume> action)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            object mgrObj = null;
            IAudioSessionEnumerator sessions = null;

            try
            {
                device = GetDefaultRenderDevice(out enumerator);
                if (device == null) return;

                var iid = IidIAudioSessionManager2;
                if (device.Activate(ref iid, 23, IntPtr.Zero, out mgrObj) != 0 || mgrObj is not IAudioSessionManager2 mgr)
                    return;

                if (mgr.GetSessionEnumerator(out sessions) != 0 || sessions == null)
                    return;

                sessions.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl2 ctl = null;
                    try
                    {
                        if (sessions.GetSession(i, out ctl) != 0 || ctl == null) continue;
                        if (ctl.IsSystemSoundsSession() == 0) continue;
                        if (ctl.GetState(out int state) == 0 && state == 2) continue;
                        if (ctl is not ISimpleAudioVolume vol) continue;
                        if (ctl.GetProcessId(out uint pid) != 0 || pid == 0) continue;

                        using var proc = Process.GetProcessById((int)pid);
                        if (string.Equals(proc.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                            action(vol);
                    }
                    catch { }
                    finally
                    {
                        ReleaseCom(ctl);
                    }
                }
            }
            catch { }
            finally
            {
                ReleaseCom(sessions);
                ReleaseCom(mgrObj);
                ReleaseCom(device);
                ReleaseCom(enumerator);
            }
        }
    }
}
