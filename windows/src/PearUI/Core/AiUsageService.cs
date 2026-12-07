using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace PearUI.Core;

/// <summary>One rate-limit window of an AI tool: how much of it is used and when it starts over.</summary>
public sealed record AiLimit(string Provider, string Label, double Percent, DateTimeOffset? ResetsAt);

public enum AiStatus { Unknown, Ok, NotInstalled, SignedOut, Expired, Error }

/// <summary>What the last poll found for one provider.</summary>
public sealed record AiProviderState(string Provider, AiStatus Status, IReadOnlyList<AiLimit> Limits, string Message = "")
{
    public static AiProviderState Empty(string provider) => new(provider, AiStatus.Unknown, Array.Empty<AiLimit>());

    /// <summary>The window that is closest to its limit (what the compact bar form shows).</summary>
    public AiLimit Highest => Limits.Count == 0 ? null : Limits.MaxBy(l => l.Percent);
}

/// <summary>
/// Usage limits of the AI coding tools signed in on this PC (Claude Code, Codex). Polls every 5 minutes while at least one consumer
/// is subscribed to <see cref="Updated"/>; the sign-in files those tools keep are only read, fresh on every poll. A token lives in
/// a local variable for the one request: it is never stored, never logged. Failures are swallowed (and written, token-free, to error.log).
/// </summary>
public static class AiUsageService
{
    public const string Claude = "Claude";
    public const string Codex = "Codex";

    private static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(5);
    private static readonly HttpClient Http = CreateHttp();

    private static readonly object Gate = new();
    private static AiProviderState _claude = AiProviderState.Empty(Claude);
    private static AiProviderState _codex = AiProviderState.Empty(Codex);
    private static DateTimeOffset? _lastPoll;
    private static DispatcherTimer _timer;
    private static int _subscribers;
    private static int _inFlight;
    private static Action _updated;

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("PearUI-GlintBar/1.0");
        return c;
    }

    /// <summary>Raised on the UI dispatcher after every poll. The first subscriber starts the polling, the last one leaving stops it.</summary>
    public static event Action Updated
    {
        add
        {
            bool first;
            lock (Gate) { _updated += value; first = ++_subscribers == 1; }
            if (first) Start();
        }
        remove
        {
            bool last;
            lock (Gate) { _updated -= value; last = _subscribers > 0 && --_subscribers == 0; }
            if (last) Stop();
        }
    }

    public static AiProviderState ClaudeState { get { lock (Gate) return _claude; } }
    public static AiProviderState CodexState { get { lock (Gate) return _codex; } }
    public static DateTimeOffset? LastPoll { get { lock (Gate) return _lastPoll; } }
    public static IReadOnlyList<AiProviderState> States { get { lock (Gate) return new[] { _claude, _codex }; } }

    /// <summary>Polls now unless a poll is already running (e.g. when a popup opens and the data is stale).</summary>
    public static void RefreshNow() => _ = PollAsync();

    /// <summary>Polls now only if the data is older than the poll interval.</summary>
    public static void RefreshIfStale()
    {
        var last = LastPoll;
        if (last == null || DateTimeOffset.Now - last.Value > PollEvery) RefreshNow();
    }

    private static void Start()
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null) return;
        disp.BeginInvoke(() =>
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background, disp) { Interval = PollEvery };
                _timer.Tick += (_, _) => _ = PollAsync();
            }
            if (!_timer.IsEnabled) _timer.Start();
            RefreshIfStale();
        });
    }

    private static void Stop()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            bool none; lock (Gate) none = _subscribers == 0;
            if (none) _timer?.Stop();
        });
    }

    /// <summary>One poll of both providers. Never throws.</summary>
    public static async Task PollAsync()
    {
        if (Interlocked.Exchange(ref _inFlight, 1) == 1) return;
        try
        {
            var claudeTask = Task.Run(() => SafeAsync(Claude, FetchClaudeAsync));
            var codexTask = Task.Run(() => SafeAsync(Codex, FetchCodexAsync));
            var claude = await claudeTask.ConfigureAwait(false);
            var codex = await codexTask.ConfigureAwait(false);
            Action handlers;
            lock (Gate)
            {
                _claude = claude;
                _codex = codex;
                _lastPoll = DateTimeOffset.Now;
                handlers = _updated;
            }
            var disp = Application.Current?.Dispatcher;
            if (handlers != null && disp != null) disp.BeginInvoke(() => { try { handlers(); } catch (Exception ex) { LogError("handler", ex); } });
        }
        catch (Exception ex) { LogError("poll", ex); }
        finally { Interlocked.Exchange(ref _inFlight, 0); }
    }

    private static async Task<AiProviderState> SafeAsync(string provider, Func<Task<AiProviderState>> fetch)
    {
        try { return await fetch().ConfigureAwait(false); }
        catch (Exception ex)
        {
            LogError(provider, ex);
            return new AiProviderState(provider, AiStatus.Error, Array.Empty<AiLimit>(), "Sem resposta");
        }
    }

    // ---------------------------------------------------------------- Claude

    private static IEnumerable<string> ClaudeDirs()
    {
        var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            foreach (var p in env.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) yield return p;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            yield return Path.Combine(home, ".claude");
            yield return Path.Combine(home, ".config", "claude");
        }
    }

    private static async Task<AiProviderState> FetchClaudeAsync()
    {
        string token = null;
        long? expiresMs = null;
        bool installed = false;
        foreach (var dir in ClaudeDirs().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(dir)) installed = true;
            var file = Path.Combine(dir, ".credentials.json");
            if (!File.Exists(file)) continue;
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(file).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out var o) || o.ValueKind != JsonValueKind.Object) continue;
            token = Str(o, "accessToken");
            if (token == null) continue;
            expiresMs = Ms(o, "expiresAt");
            break;
        }

        if (token == null)
            return new AiProviderState(Claude, installed ? AiStatus.SignedOut : AiStatus.NotInstalled, Array.Empty<AiLimit>(),
                installed ? "Faça login no Claude Code" : "Claude Code não encontrado");
        if (expiresMs is long e && e <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            return new AiProviderState(Claude, AiStatus.Expired, Array.Empty<AiLimit>(), "Login expirado: abra o Claude Code");

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
        req.Headers.Accept.ParseAdd("application/json");
        token = null;
        using var resp = await Http.SendAsync(req).ConfigureAwait(false);
        if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            return new AiProviderState(Claude, AiStatus.Expired, Array.Empty<AiLimit>(), "Login expirado: abra o Claude Code");
        if (!resp.IsSuccessStatusCode)
            return new AiProviderState(Claude, AiStatus.Error, Array.Empty<AiLimit>(), $"Erro HTTP {(int)resp.StatusCode}");

        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
        var limits = ParseClaude(json.RootElement);
        return limits.Count == 0
            ? new AiProviderState(Claude, AiStatus.Error, limits, "Resposta sem limites")
            : new AiProviderState(Claude, AiStatus.Ok, limits);
    }

    internal static List<AiLimit> ParseClaude(JsonElement root)
    {
        var list = new List<AiLimit>();
        if (root.ValueKind != JsonValueKind.Object) return list;
        void Add(string key, string label, bool always)
        {
            if (!root.TryGetProperty(key, out var w)) return;
            if (w.ValueKind == JsonValueKind.Object)
            {
                var pct = Num(w, "utilization");
                var reset = Time(w, "resets_at");
                if (pct != null) { if (always || pct > 0 || reset != null) list.Add(new AiLimit(Claude, label, Clamp(pct.Value), reset)); }
                else if (always) list.Add(new AiLimit(Claude, label, 0, null));
            }
            else if (always && w.ValueKind == JsonValueKind.Null) list.Add(new AiLimit(Claude, label, 0, null));
        }
        Add("five_hour", "5h", true);
        Add("seven_day", "Semana", true);
        Add("seven_day_opus", "Opus (semana)", false);
        Add("seven_day_sonnet", "Sonnet (semana)", false);
        return list;
    }

    // ---------------------------------------------------------------- Codex

    private static async Task<AiProviderState> FetchCodexAsync()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var file = Path.Combine(home, "auth.json");
        if (!File.Exists(file))
            return new AiProviderState(Codex, Directory.Exists(home) ? AiStatus.SignedOut : AiStatus.NotInstalled, Array.Empty<AiLimit>(),
                Directory.Exists(home) ? "Faça login no Codex" : "Codex não encontrado");

        string token, accountId;
        long? expMs;
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(file).ConfigureAwait(false)))
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object)
                return new AiProviderState(Codex, AiStatus.SignedOut, Array.Empty<AiLimit>(), "Faça login no Codex com a conta ChatGPT");
            token = Str(tokens, "access_token");
            accountId = Str(tokens, "account_id");
            if (accountId == null)
            {
                var claims = JwtClaims(Str(tokens, "id_token"));
                if (claims?.ValueKind == JsonValueKind.Object && claims.Value.TryGetProperty("https://api.openai.com/auth", out var a))
                    accountId = Str(a, "chatgpt_account_id");
            }
            expMs = token == null ? null : (JwtClaims(token) is { } tc ? Ms(tc, "exp") : null);
        }
        if (token == null)
            return new AiProviderState(Codex, AiStatus.SignedOut, Array.Empty<AiLimit>(), "Faça login no Codex com a conta ChatGPT");
        if (expMs is long e && e <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            return new AiProviderState(Codex, AiStatus.Expired, Array.Empty<AiLimit>(), "Login expirado: abra o Codex");

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(accountId)) req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);
        token = null;
        using var resp = await Http.SendAsync(req).ConfigureAwait(false);
        if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            return new AiProviderState(Codex, AiStatus.Expired, Array.Empty<AiLimit>(), "Login expirado: abra o Codex");
        if (!resp.IsSuccessStatusCode)
            return new AiProviderState(Codex, AiStatus.Error, Array.Empty<AiLimit>(), $"Erro HTTP {(int)resp.StatusCode}");

        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
        var limits = ParseCodex(json.RootElement, DateTimeOffset.UtcNow);
        return limits.Count == 0
            ? new AiProviderState(Codex, AiStatus.Error, limits, "Resposta sem limites")
            : new AiProviderState(Codex, AiStatus.Ok, limits);
    }

    internal static List<AiLimit> ParseCodex(JsonElement root, DateTimeOffset now)
    {
        var list = new List<AiLimit>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rate_limit", out var rl) || rl.ValueKind != JsonValueKind.Object) return list;
        int i = 0;
        foreach (var key in new[] { "primary_window", "secondary_window" })
        {
            i++;
            if (!rl.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) continue;
            var used = Num(w, "used_percent");
            if (used == null) continue;
            double minutes = Num(w, "window_minutes") ?? (Num(w, "limit_window_seconds") is double s ? Math.Floor(s / 60) : (i == 1 ? 300 : 10080));
            DateTimeOffset? reset = Time(w, "resets_at") ?? Time(w, "reset_at");
            if (reset == null && (Num(w, "resets_in_seconds") ?? Num(w, "reset_after_seconds")) is double after)
                reset = now.AddSeconds(after);
            string label = minutes <= 24 * 60 ? "5h" : "Semana";
            // a window whose reset time has passed has started over
            if (reset != null && reset <= now) list.Add(new AiLimit(Codex, label, 0, null));
            else list.Add(new AiLimit(Codex, label, Clamp(used.Value), reset));
        }
        return list;
    }

    // ---------------------------------------------------------------- helpers

    private static double Clamp(double v) => Math.Clamp(v, 0, 100);

    private static string Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString() : null;

    private static double? Num(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    /// <summary>A unix time in seconds or milliseconds (below 1e10 means seconds), or an ISO string, as unix ms.</summary>
    private static long? Ms(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d > 0 && double.IsFinite(d))
            return d < 10_000_000_000d ? (long)(d * 1000) : (long)d;
        if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t))
            return t.ToUnixTimeMilliseconds();
        return null;
    }

    private static DateTimeOffset? Time(JsonElement o, string name) =>
        Ms(o, name) is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    private static JsonElement? JwtClaims(string jwt)
    {
        try
        {
            if (string.IsNullOrEmpty(jwt)) return null;
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var p = parts[1].Replace('-', '+').Replace('_', '/');
            p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
            using var d = JsonDocument.Parse(Convert.FromBase64String(p));
            return d.RootElement.Clone();
        }
        catch { return null; }
    }

    /// <summary>"2h 10m", "35m", "3d 4h": time left until a reset.</summary>
    public static string FormatRemaining(DateTimeOffset? resetsAt)
    {
        if (resetsAt == null) return "";
        var t = resetsAt.Value - DateTimeOffset.Now;
        if (t <= TimeSpan.Zero) return "agora";
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
        return $"{Math.Max(1, t.Minutes)}m";
    }

    private static void LogError(string what, Exception ex)
    {
        try
        {
            // only the exception type and message: nothing here ever holds a token
            Directory.CreateDirectory(SettingsStore.Folder);
            File.AppendAllText(Path.Combine(SettingsStore.Folder, "error.log"),
                $"[{DateTime.Now:O}] ai usage ({what}): {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }
}
