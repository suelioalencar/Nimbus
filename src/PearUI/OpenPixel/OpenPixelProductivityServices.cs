using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using PearUI.Core;

namespace PearUI.OpenPixel;

/// <summary>Lightweight inline command runner with persistent working directory.</summary>
public sealed class InlineTerminalService
{
    public string CurrentDirectory { get; private set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public async Task<(string Output, bool IsError)> RunCommandAsync(string command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return ("", false);

        string trimmed = command.Trim();

        if (string.Equals(trimmed, "cls", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "clear", StringComparison.OrdinalIgnoreCase))
        {
            return ("", false);
        }

        if (TryHandleDirectoryChange(trimmed, out var dirOutput, out var dirError))
            return (dirOutput, dirError);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(25));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = Directory.Exists(CurrentDirectory)
                ? CurrentDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add($"[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; {trimmed}");

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
                return ("Failed to start powershell.exe.", true);

            proc.StandardInput.Close();

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return ("Command timed out after 25s.", true);
            }

            string stdout = (await stdoutTask.ConfigureAwait(false)).TrimEnd('\r', '\n');
            string stderr = (await stderrTask.ConfigureAwait(false)).TrimEnd('\r', '\n');

            if (!string.IsNullOrEmpty(stdout) && !string.IsNullOrEmpty(stderr))
                return ($"{stdout}{Environment.NewLine}{stderr}", proc.ExitCode != 0);

            if (!string.IsNullOrEmpty(stderr))
                return (stderr, true);

            return (stdout, proc.ExitCode != 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (ex.Message, true);
        }
    }

    private bool TryHandleDirectoryChange(string trimmed, out string output, out bool isError)
    {
        output = "";
        isError = false;

        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            string driveRoot = char.ToUpperInvariant(trimmed[0]) + ":\\";
            if (Directory.Exists(driveRoot))
            {
                CurrentDirectory = driveRoot;
                return true;
            }
            output = $"Drive not found: {driveRoot}";
            isError = true;
            return true;
        }

        string target = null;
        if (string.Equals(trimmed, "cd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "pwd", StringComparison.OrdinalIgnoreCase))
        {
            output = CurrentDirectory;
            return true;
        }
        if (trimmed.StartsWith("cd ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("cd\t", StringComparison.OrdinalIgnoreCase))
        {
            target = trimmed[2..].Trim();
        }
        else if (string.Equals(trimmed, "cd..", StringComparison.OrdinalIgnoreCase))
        {
            target = "..";
        }
        else if (string.Equals(trimmed, "cd\\", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(trimmed, "cd/", StringComparison.OrdinalIgnoreCase))
        {
            target = Path.GetPathRoot(CurrentDirectory) ?? "\\";
        }
        else if (trimmed.StartsWith("Set-Location ", StringComparison.OrdinalIgnoreCase))
        {
            target = trimmed["Set-Location ".Length..].Trim();
        }

        if (target == null) return false;

        if ((target.StartsWith('"') && target.EndsWith('"') && target.Length >= 2) ||
            (target.StartsWith('\'') && target.EndsWith('\'') && target.Length >= 2))
        {
            target = target[1..^1];
        }

        if (string.IsNullOrWhiteSpace(target) || target == "~")
        {
            CurrentDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return true;
        }

        if (target.StartsWith("~\\", StringComparison.Ordinal) || target.StartsWith("~/", StringComparison.Ordinal))
        {
            target = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                target[2..]);
        }

        target = Environment.ExpandEnvironmentVariables(target);
        try
        {
            string resolved = Path.GetFullPath(Path.IsPathRooted(target)
                ? target
                : Path.Combine(CurrentDirectory, target));

            if (Directory.Exists(resolved))
            {
                CurrentDirectory = resolved;
                return true;
            }

            output = $"cd: cannot find path '{resolved}'";
            isError = true;
            return true;
        }
        catch (Exception ex)
        {
            output = $"cd: {ex.Message}";
            isError = true;
            return true;
        }
    }
}

/// <summary>Fetches and caches public GitHub contribution calendars.</summary>
public sealed class GitHubContribService
{
    public sealed record ContribDay(DateOnly Date, int Count, int Level);
    public sealed record ContribYear(string Username, int Year, int TotalContributions, List<ContribDay> Days);

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Regex TdRegex = new(@"<td\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DateAttrRegex = new(@"data-date\s*=\s*[""'](\d{4}-\d{2}-\d{2})[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LevelAttrRegex = new(@"data-level\s*=\s*[""'](\d)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex IdAttrRegex = new(@"\bid\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TooltipRegex = new(
        @"<tool-tip\b[^>]*for\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</tool-tip>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex TotalHeadingRegex = new(
        @"([\d,]+)\s+contributions?\s+in\s+(?:\d{4}|the\s+last\s+year)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FirstNumberRegex = new(@"([\d,]+)\s+contribution", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConcurrentDictionary<(string User, int Year), (DateTimeOffset FetchedAt, ContribYear Data)> _cache = new();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PearUI-OpenPixel/1.0");
        return client;
    }

    public static string DetectDefaultUsername()
    {
        string configured = SettingsStore.Current.OpenPixelGitHubUser;
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim().TrimStart('@');

        try
        {
            string gitconfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gitconfig");
            if (File.Exists(gitconfig))
            {
                bool inUserSection = false;
                foreach (var rawLine in File.ReadLines(gitconfig))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith('[') && line.EndsWith(']'))
                    {
                        inUserSection = string.Equals(line, "[user]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (inUserSection && line.StartsWith("name", StringComparison.OrdinalIgnoreCase))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                        {
                            string val = line[(eq + 1)..].Trim().Trim('"', '\'');
                            if (!string.IsNullOrWhiteSpace(val))
                                return val;
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            var psi = new ProcessStartInfo("git", "config --global user.name")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string output = proc.StandardOutput.ReadToEnd().Trim();
                proc.WaitForExit(1500);
                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                    return output;
            }
        }
        catch { }

        return "";
    }

    public async Task<ContribYear> FetchYearAsync(string username, int year, CancellationToken ct = default)
    {
        string cleanUser = (username ?? "").Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(cleanUser))
            return new ContribYear("", year, 0, new List<ContribDay>());

        var cacheKey = (cleanUser.ToLowerInvariant(), year);
        if (_cache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15))
        {
            return cached.Data;
        }

        string url = $"https://github.com/users/{Uri.EscapeDataString(cleanUser)}/contributions?from={year}-01-01&to={year}-12-31";
        using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var countsById = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match tm in TooltipRegex.Matches(html))
        {
            string id = tm.Groups[1].Value;
            string body = tm.Groups[2].Value;
            var nm = FirstNumberRegex.Match(body);
            if (nm.Success && int.TryParse(nm.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c))
                countsById[id] = c;
            else
                countsById[id] = 0;
        }

        var days = new List<ContribDay>(370);
        int sumFromDays = 0;

        foreach (Match td in TdRegex.Matches(html))
        {
            string tag = td.Value;
            var dm = DateAttrRegex.Match(tag);
            if (!dm.Success || !DateOnly.TryParseExact(dm.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;

            var lm = LevelAttrRegex.Match(tag);
            int level = lm.Success && int.TryParse(lm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lv)
                ? Math.Clamp(lv, 0, 4)
                : 0;

            int count = level;
            var idm = IdAttrRegex.Match(tag);
            if (idm.Success && countsById.TryGetValue(idm.Groups[1].Value, out int exact))
                count = exact;
            else if (level == 0)
                count = 0;

            sumFromDays += count;
            days.Add(new ContribDay(date, count, level));
        }

        days.Sort((a, b) => a.Date.CompareTo(b.Date));

        int total = sumFromDays;
        var hm = TotalHeadingRegex.Match(html);
        if (hm.Success && int.TryParse(hm.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTotal))
            total = parsedTotal;

        var result = new ContribYear(cleanUser, year, total, days);
        _cache[cacheKey] = (DateTimeOffset.UtcNow, result);
        return result;
    }
}

/// <summary>Detects local AI tools/CLIs (Ollama, Claude, Codex, Gemini), runs quick prompts, and scans local JSONL token usage.</summary>
public sealed class LocalAiService
{
    public sealed record DetectedAiTool(string Name, string Command, bool Available, string Detail);
    public sealed record TokenUsageSummary(long TodayTokens, long WeekTokens, Dictionary<string, long> ByModel);

    private static readonly HttpClient OllamaProbeHttp = new() { Timeout = TimeSpan.FromMilliseconds(800) };
    private static readonly HttpClient OllamaGenHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

    public async Task<List<DetectedAiTool>> DetectToolsAsync()
    {
        var tools = new List<DetectedAiTool>();

        var (ollamaUp, firstModel, modelCount) = await ProbeOllamaAsync().ConfigureAwait(false);
        string ollamaCmd = FindOnPath("ollama");
        tools.Add(new DetectedAiTool(
            "Ollama",
            ollamaCmd ?? "ollama",
            ollamaUp,
            ollamaUp
                ? (modelCount > 0 ? $"{modelCount} model(s) · {firstModel}" : "Running (no models)")
                : (ollamaCmd != null ? "Installed (server not running)" : "Not detected")));

        foreach (var (name, cmd) in new[] { ("Claude Code", "claude"), ("Codex CLI", "codex"), ("Gemini CLI", "gemini") })
        {
            string resolved = FindOnPath(cmd);
            tools.Add(new DetectedAiTool(
                name,
                resolved ?? cmd,
                resolved != null,
                resolved != null ? Path.GetFileName(resolved) : "Not in PATH"));
        }

        return tools;
    }

    public async Task<string> AskAsync(string prompt, string preferredTool = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return "Please enter a prompt.";

        var (ollamaUp, firstModel, _) = await ProbeOllamaAsync(ct).ConfigureAwait(false);
        bool preferOllama = string.Equals(preferredTool, "ollama", StringComparison.OrdinalIgnoreCase);
        bool hasPreferredCli = !string.IsNullOrWhiteSpace(preferredTool) && !preferOllama;

        if (!hasPreferredCli && ollamaUp && !string.IsNullOrWhiteSpace(firstModel))
        {
            string reply = await AskOllamaAsync(firstModel, prompt, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(reply))
                return reply;
        }

        string[] cliOrder = hasPreferredCli
            ? new[] { preferredTool.Trim().ToLowerInvariant(), "claude", "gemini", "codex" }.Distinct().ToArray()
            : new[] { "claude", "gemini", "codex" };

        foreach (string cli in cliOrder)
        {
            string exe = FindOnPath(cli);
            if (exe == null) continue;

            string reply = await RunAiCliAsync(cli, exe, prompt, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(reply))
                return reply;
        }

        if (hasPreferredCli && ollamaUp && !string.IsNullOrWhiteSpace(firstModel))
        {
            string reply = await AskOllamaAsync(firstModel, prompt, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(reply))
                return reply;
        }

        return "No local AI engine is ready.\nStart Ollama (`ollama serve` and `ollama pull llama3.2`) or install `claude`, `gemini`, or `codex` on your PATH.";
    }

    public Task<TokenUsageSummary> ScanLocalTokenUsageAsync() => Task.Run(() =>
    {
        var byModel = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long todayTokens = 0;
        long weekTokens = 0;

        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var roots = new[]
            {
                Path.Combine(home, ".claude", "projects"),
                Path.Combine(home, ".codex", "sessions")
            };

            DateTime cutoff7d = DateTime.UtcNow.AddDays(-7);
            DateTime todayLocalUtc = DateTime.Today.ToUniversalTime();
            var files = new List<FileInfo>();

            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var path in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var fi = new FileInfo(path);
                            if (fi.Length <= 0 || fi.Length > 5 * 1024 * 1024) continue;
                            if (fi.LastWriteTimeUtc < cutoff7d) continue;
                            files.Add(fi);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            int limit = Math.Min(files.Count, 80);

            for (int i = 0; i < limit; i++)
            {
                var fi = files[i];
                bool fileIsToday = fi.LastWriteTimeUtc >= todayLocalUtc;
                try
                {
                    using var sr = new StreamReader(fi.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.Length == 0 || !line.Contains("tokens", StringComparison.OrdinalIgnoreCase))
                            continue;

                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var rootEl = doc.RootElement;

                            DateTime? ts = TryReadTimestamp(rootEl);
                            if (ts.HasValue && ts.Value < cutoff7d)
                                continue;

                            bool isToday = ts.HasValue ? ts.Value >= todayLocalUtc : fileIsToday;
                            long lineTokens = ExtractTokens(rootEl);
                            if (lineTokens <= 0) continue;

                            string model = ExtractModel(rootEl) ?? "unknown";
                            weekTokens += lineTokens;
                            if (isToday) todayTokens += lineTokens;

                            byModel.TryGetValue(model, out long prev);
                            byModel[model] = prev + lineTokens;
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        catch { }

        return new TokenUsageSummary(todayTokens, weekTokens, byModel);
    });

    private static async Task<(bool Up, string FirstModel, int Count)> ProbeOllamaAsync(CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(800));
            using var resp = await OllamaProbeHttp.GetAsync("http://127.0.0.1:11434/api/tags", cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, null, 0);

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                int count = 0;
                string first = null;
                foreach (var m in models.EnumerateArray())
                {
                    count++;
                    if (first == null && m.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        first = n.GetString();
                }
                return (true, first, count);
            }
            return (true, null, 0);
        }
        catch
        {
            return (false, null, 0);
        }
    }

    private static async Task<string> AskOllamaAsync(string model, string prompt, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(45));

            var payload = JsonSerializer.Serialize(new { model, prompt, stream = false });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await OllamaGenHttp.PostAsync("http://127.0.0.1:11434/api/generate", content, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.String)
                return r.GetString()?.Trim();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return null;
    }

    private static async Task<string> RunAiCliAsync(string tool, string executablePath, string prompt, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));

        bool isBatch = executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                       executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            FileName = isBatch ? "cmd.exe" : executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (isBatch)
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(executablePath);
        }

        if (tool == "codex")
            psi.ArgumentList.Add("exec");
        else
            psi.ArgumentList.Add("-p");

        psi.ArgumentList.Add(prompt);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            proc.StandardInput.Close();

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return $"{tool} timed out after 45s.";
            }

            string stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            string stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            if (!string.IsNullOrEmpty(stdout)) return stdout;
            if (!string.IsNullOrEmpty(stderr)) return stderr;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return null;
    }

    private static string FindOnPath(string command)
    {
        string[] exts = { ".exe", ".cmd", ".bat", "" };
        var dirs = new List<string>();

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        dirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        dirs.Add(Path.Combine(appData, "npm"));
        dirs.Add(Path.Combine(localApp, "Programs", "Ollama"));
        dirs.Add(Path.Combine(userProfile, ".local", "bin"));

        foreach (string dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (string ext in exts)
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), command + ext);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    private static DateTime? TryReadTimestamp(JsonElement root)
    {
        if (root.TryGetProperty("timestamp", out var tsProp) && tsProp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(tsProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            return dto.UtcDateTime;
        }
        return null;
    }

    private static string ExtractModel(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (el.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
        {
            string s = m.GetString();
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                string nested = ExtractModel(prop.Value);
                if (nested != null) return nested;
            }
        }
        return null;
    }

    private static long ExtractTokens(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return 0;

        if (el.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            return SumUsageObject(usage);

        if (el.TryGetProperty("total_tokens", out _) ||
            el.TryGetProperty("input_tokens", out _) ||
            el.TryGetProperty("output_tokens", out _))
        {
            return SumUsageObject(el);
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                long nested = ExtractTokens(prop.Value);
                if (nested > 0) return nested;
            }
        }
        return 0;
    }

    private static long SumUsageObject(JsonElement obj)
    {
        if (obj.TryGetProperty("total_tokens", out var totalProp) && totalProp.TryGetInt64(out long total) && total > 0)
            return total;

        long sum = 0;
        if (obj.TryGetProperty("input_tokens", out var inp) && inp.TryGetInt64(out long i)) sum += i;
        if (obj.TryGetProperty("output_tokens", out var outp) && outp.TryGetInt64(out long o)) sum += o;
        if (obj.TryGetProperty("cache_creation_input_tokens", out var cc) && cc.TryGetInt64(out long c1)) sum += c1;
        if (obj.TryGetProperty("cache_read_input_tokens", out var cr) && cr.TryGetInt64(out long c2)) sum += c2;
        return sum;
    }
}

public enum FocusPhase { Focus, ShortBreak, LongBreak }

/// <summary>Persistent Pomodoro / Focus countdown timer backed by a DispatcherTimer. Focus, short and long break lengths come from the settings.</summary>
public sealed class FocusTimerService
{
    public static FocusTimerService Instance { get; } = new();

    private readonly DispatcherTimer _timer;

    public TimeSpan Remaining { get; private set; }
    public TimeSpan Total { get; private set; }
    public bool IsRunning { get; private set; }
    public FocusPhase Phase { get; private set; } = FocusPhase.Focus;
    /// <summary>Focus sessions finished since the app started (drives the long break).</summary>
    public int SessionsDone { get; private set; }

    public event Action Tick;
    public event Action Completed;

    private FocusTimerService()
    {
        Total = Remaining = DurationFor(FocusPhase.Focus);
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, OnTick, dispatcher);
        _timer.Stop();
    }

    public static string PhaseName(FocusPhase p) => p switch { FocusPhase.ShortBreak => "Pausa curta", FocusPhase.LongBreak => "Pausa longa", _ => "Foco" };

    public static TimeSpan DurationFor(FocusPhase phase)
    {
        var s = SettingsStore.Current;
        int m = phase switch
        {
            FocusPhase.ShortBreak => s.PomodoroShortBreakMinutes,
            FocusPhase.LongBreak => s.PomodoroLongBreakMinutes,
            _ => s.PomodoroFocusMinutes,
        };
        return TimeSpan.FromMinutes(m > 0 ? m : 25);
    }

    /// <summary>Applies changed settings to a timer that has not started its current phase yet (a running or paused one keeps its length).</summary>
    public void ApplySettings()
    {
        if (IsRunning || Remaining != Total) { Tick?.Invoke(); return; }
        Total = Remaining = DurationFor(Phase);
        Tick?.Invoke();
    }

    public void Start(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) duration = DurationFor(Phase);
        Total = duration;
        Remaining = duration;
        IsRunning = true;
        _timer.Start();
        Tick?.Invoke();
    }

    public void Pause()
    {
        if (!IsRunning) return;
        IsRunning = false;
        _timer.Stop();
        Tick?.Invoke();
    }

    public void Resume()
    {
        if (IsRunning || Remaining <= TimeSpan.Zero) return;
        IsRunning = true;
        _timer.Start();
        Tick?.Invoke();
    }

    public void Reset(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) duration = DurationFor(Phase);
        IsRunning = false;
        _timer.Stop();
        Total = duration;
        Remaining = duration;
        Tick?.Invoke();
    }

    private void OnTick(object sender, EventArgs e)
    {
        if (!IsRunning) return;

        Remaining -= TimeSpan.FromSeconds(1);
        if (Remaining <= TimeSpan.Zero)
        {
            IsRunning = false;
            _timer.Stop();
            // Line up the next phase (focus -> short break, every Nth -> long break, break -> focus); it waits for the user to start it.
            if (Phase == FocusPhase.Focus)
            {
                SessionsDone++;
                int every = Math.Max(1, SettingsStore.Current.PomodoroSessionsBeforeLong);
                Phase = SessionsDone % every == 0 ? FocusPhase.LongBreak : FocusPhase.ShortBreak;
            }
            else Phase = FocusPhase.Focus;
            Total = Remaining = DurationFor(Phase);
            Tick?.Invoke();
            Completed?.Invoke();
            return;
        }

        Tick?.Invoke();
    }
}

/// <summary>Zero-WMI Win32 CPU, RAM, and working-set memory optimization metrics.</summary>
public static class SystemMetricsService
{
    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_SET_QUOTA = 0x0100;

    private static readonly object CpuLock = new();
    private static long _prevIdle;
    private static long _prevKernel;
    private static long _prevUser;
    private static bool _hasPrevCpu;

    static SystemMetricsService()
    {
        if (GetSystemTimes(out long idle, out long kernel, out long user))
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
        }
    }

    public static double GetCpuPercent()
    {
        lock (CpuLock)
        {
            if (!GetSystemTimes(out long idle, out long kernel, out long user))
                return 0;

            if (!_hasPrevCpu)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasPrevCpu = true;
                return 0;
            }

            long dIdle = idle - _prevIdle;
            long dKernel = kernel - _prevKernel;
            long dUser = user - _prevUser;

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            long total = dKernel + dUser;
            if (total <= 0) return 0;

            double busy = total - dIdle;
            return Math.Clamp(busy / total * 100.0, 0.0, 100.0);
        }
    }

    public static (double UsedGb, double TotalGb, int Percent) GetMemoryInfo()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref ms) || ms.ullTotalPhys == 0)
            return (0, 0, 0);

        const double gb = 1024.0 * 1024.0 * 1024.0;
        double totalGb = ms.ullTotalPhys / gb;
        double usedGb = (ms.ullTotalPhys - ms.ullAvailPhys) / gb;
        int percent = (int)Math.Clamp(ms.dwMemoryLoad, 0u, 100u);
        return (usedGb, totalGb, percent);
    }

    public static double OptimizeMemory()
    {
        var before = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref before);

        MemoryTrimmer.TrimNow();

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                using (proc)
                {
                    IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, proc.Id);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        if (!EmptyWorkingSet(h))
                            SetProcessWorkingSetSizeEx(h, new IntPtr(-1), new IntPtr(-1), 0);
                    }
                    finally
                    {
                        CloseHandle(h);
                    }
                }
            }
            catch { }
        }

        var after = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref after) || after.ullAvailPhys <= before.ullAvailPhys)
            return 0;

        ulong reclaimed = after.ullAvailPhys - before.ullAvailPhys;
        return Math.Round(reclaimed / (1024.0 * 1024.0), 1);
    }
}

/// <summary>JSON-persisted quick reminders list stored in %APPDATA%\PearUI\reminders.json.</summary>
public sealed class QuickRemindersService
{
    public sealed record ReminderItem(string Id, string Text, bool Done, DateTimeOffset CreatedAt);

    public static QuickRemindersService Instance { get; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PearUI",
        "reminders.json");

    private readonly object _gate = new();
    private List<ReminderItem> _items;

    private QuickRemindersService() { }

    public List<ReminderItem> GetAll()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return new List<ReminderItem>(_items);
        }
    }

    public ReminderItem Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        lock (_gate)
        {
            EnsureLoaded();
            var item = new ReminderItem(Guid.NewGuid().ToString("N")[..8], text.Trim(), false, DateTimeOffset.UtcNow);
            _items.Insert(0, item);
            Save();
            return item;
        }
    }

    public void Toggle(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_gate)
        {
            EnsureLoaded();
            int idx = _items.FindIndex(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (idx < 0) return;
            _items[idx] = _items[idx] with { Done = !_items[idx].Done };
            Save();
        }
    }

    public void Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_gate)
        {
            EnsureLoaded();
            if (_items.RemoveAll(x => string.Equals(x.Id, id, StringComparison.Ordinal)) > 0)
                Save();
        }
    }

    private void EnsureLoaded()
    {
        if (_items != null) return;
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                _items = JsonSerializer.Deserialize<List<ReminderItem>>(json, JsonOptions) ?? new();
                return;
            }
        }
        catch { }
        _items = new();
    }

    private void Save()
    {
        try
        {
            string dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_items, JsonOptions));
        }
        catch { }
    }
}
