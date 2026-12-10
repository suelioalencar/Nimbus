using System.ComponentModel;
using System.Data;
using System.Data.OleDb;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using Nimbus.Core;
using Nimbus.Native;

namespace Nimbus.Launcher;

public sealed class SearchResult : INotifyPropertyChanged
{
    private ImageSource _icon;
    public string Title { get; init; }
    public string Subtitle { get; init; }
    public string Category { get; init; }
    public string Glyph { get; init; }
    public Action Execute { get; init; }
    public string RevealPath { get; init; }
    public double Score { get; init; }
    public string IconSource { get; init; }
    public string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsFileResult { get; init; }
    public long SizeBytes { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public string Section { get; init; } = "";
    /// <summary>The installed app this result opens (for Run as administrator and Uninstall), or null.</summary>
    public AppEntry App { get; init; }
    internal int LoadedIconPixels { get; set; }

    public ImageSource Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GlyphVisibility)));
        }
    }

    public Visibility GlyphVisibility => _icon == null && !string.IsNullOrEmpty(Glyph) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SubtitleVisibility => string.IsNullOrEmpty(Subtitle) ? Visibility.Collapsed : Visibility.Visible;
    public event PropertyChangedEventHandler PropertyChanged;
}

/// <summary>Search sources for the launcher: apps, calculator, settings pages, commands, files, web.</summary>
public static class SearchProviders
{
    private static readonly (string Name, string Uri, string Keywords)[] SettingsPages =
    {
        ("Wi-Fi", "network-wifi", "wireless internet network rede sem fio"),
        ("Bluetooth & devices", "bluetooth", "devices mouse headphones dispositivos fone"),
        ("Display", "display", "brightness resolution screen monitor scale night light tela brilho resolução escala luz noturna vídeo"),
        ("Sound", "sound", "volume audio speakers microphone som áudio alto-falantes microfone"),
        ("Notifications", "notifications", "focus do not disturb notificações foco não perturbe"),
        ("Power & battery", "batterysaver", "energy sleep energia bateria suspender economia"),
        ("Installed apps", "appsfeatures", "uninstall programs desinstalar remover programas aplicativos instalados apps"),
        ("Startup apps", "startupapps", "startup login inicialização iniciar com windows"),
        ("Default apps", "defaultapps", "browser aplicativos padrão navegador padrão"),
        ("Background", "personalization-background", "wallpaper desktop papel de parede plano de fundo área de trabalho"),
        ("Colors", "colors", "dark mode light accent theme cores modo escuro claro destaque"),
        ("Themes", "themes", "personalization temas personalização"),
        ("Network & internet", "network", "ethernet vpn proxy rede internet"),
        ("Windows Update", "windowsupdate", "updates atualizações atualizar"),
        ("Privacy & security", "privacy", "permissions privacidade segurança permissões"),
        ("Windows Security", "windowsdefender", "antivirus defender segurança do windows vírus firewall"),
        ("Accounts", "accounts", "user sign-in password contas usuário senha entrar"),
        ("Date & time", "dateandtime", "clock timezone data hora relógio fuso horário"),
        ("Language & region", "regionlanguage", "keyboard idioma região língua"),
        ("Mouse", "mousetouchpad", "pointer cursor ponteiro touchpad"),
        ("Keyboard", "typing", "typing teclado digitação"),
        ("Storage", "storagesense", "disk space armazenamento espaço em disco"),
        ("Printers & scanners", "printers", "printer impressoras impressora scanner"),
        ("Multitasking", "multitasking", "snap desktops multitarefa ajustar áreas de trabalho"),
        ("Sign-in options", "signinoptions", "pin windows hello fingerprint opções de entrada digital"),
        ("Optional features", "optionalfeatures", "recursos opcionais"),
        ("About this PC", "about", "system info specs sobre sistema especificações nome do computador"),
    };

    /// <summary>Windows tools started by program name (and arguments), with Portuguese words too.</summary>
    private static readonly (string Name, string Glyph, string Keywords, string Program, string Args, bool Admin)[] WindowsTools =
    {
        ("Control Panel", "\uE713", "painel de controle control", "control.exe", null, false),
        ("Programs and Features", "\uE74D", "programas e recursos desinstalar remover appwiz", "control.exe", "appwiz.cpl", false),
        ("Device Manager", "\uE7F8", "gerenciador de dispositivos drivers hardware devmgmt", "devmgmt.msc", null, false),
        ("Disk Management", "\uEDA2", "gerenciamento de disco partições formatar diskmgmt", "diskmgmt.msc", null, false),
        ("Services", "\uE912", "serviços services.msc", "services.msc", null, false),
        ("Task Scheduler", "\uE787", "agendador de tarefas tarefas agendadas", "taskschd.msc", null, false),
        ("Event Viewer", "\uE7BA", "visualizador de eventos logs erros", "eventvwr.msc", null, false),
        ("Task Manager", "\uE9D9", "gerenciador de tarefas processos taskmgr", "taskmgr.exe", null, false),
        ("Registry Editor", "\uE943", "editor do registro regedit registro", "regedit.exe", null, false),
        ("System Information", "\uE946", "informações do sistema msinfo32 hardware", "msinfo32.exe", null, false),
        ("Network Connections", "\uE968", "conexões de rede adaptadores ncpa", "control.exe", "ncpa.cpl", false),
        ("Environment Variables", "\uE943", "variáveis de ambiente path env", "rundll32.exe", "sysdm.cpl,EditEnvironmentVariables", false),
        ("System Properties", "\uE7F8", "propriedades do sistema nome do computador sysdm avançado", "control.exe", "sysdm.cpl", false),
        ("Disk Cleanup", "\uE74D", "limpeza de disco limpar disco cleanmgr", "cleanmgr.exe", null, false),
        ("Command Prompt as Administrator", "\uE756", "prompt de comando admin administrador cmd elevado", "cmd.exe", null, true),
        ("PowerShell as Administrator", "\uE756", "powershell admin administrador elevado", "powershell.exe", null, true),
        ("Flush DNS", "\uE968", "limpar dns flushdns ipconfig rede", "ipconfig.exe", "/flushdns", false),
    };

    private static (string Name, string Glyph, string Keywords, Action Run)[] Commands => new (string, string, string, Action)[]
    {
        ("Nimbus Settings", "", "preferences dock menu bar configurações do nimbus preferências", () => App.Instance.ShowSettings()),
        ("Terminal", "", "command prompt shell cmd powershell console prompt de comando", () => Launch.Terminal()),
        ("Lock Screen", "", "lock bloquear tela travar", Launch.Lock),
        ("Power Menu", "", "power shutdown restart sleep log out energia desligar reiniciar", () => App.Instance.ShowPowerMenu()),
        ("Sleep","", "suspend suspender dormir hibernar", Launch.Sleep),
        ("Restart", "", "reboot reiniciar", Launch.Restart),
        ("Shut Down", "", "power off shutdown desligar", Launch.ShutDown),
        ("Log Out", "", "sign out logout sair fazer logoff trocar usuário", Launch.LogOut),
        ("Empty Recycle Bin", "", "trash empty esvaziar lixeira", () => Win32.SHEmptyRecycleBin(IntPtr.Zero, null, 0)),
        ("Recycle Bin", "\uE74D", "trash lixeira abrir lixeira", () => Launch.Open("shell:RecycleBinFolder")),
        ("Activity Monitor", "", "task manager force quit processes cpu memory monitor de atividade forçar encerrar processos memória", () => Nimbus.ActivityMonitor.ActivityMonitorWindow.ShowWindow()),
        ("File Explorer", "", "files folders browse explorer finder arquivos pastas explorador de arquivos", () => Launch.Open("explorer.exe")),
        ("Toggle Dark Mode", "", "appearance theme light modo escuro claro tema aparência", () => SystemStatus.SetSystemDark(!SystemStatus.IsSystemDark())),
        ("Quit Nimbus", "", "exit close sair do nimbus fechar", () => App.Instance.Quit()),
    };

    /// <summary>0 = no match; higher = better.</summary>
    /// <summary>A built-in item's score by its English name or the name shown in the user's language.</summary>
    private static double ScoreNamed(string name, string query, string keywords) =>
        Math.Max(Score(name, query, keywords), Loc.Active ? Score(Loc.T(name), query, keywords) : 0);

    public static double Score(string text, string query, string keywords = null)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query)) return 0;
        var ci = CultureInfo.CurrentCulture.CompareInfo;
        const CompareOptions o = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        if (ci.Compare(text, query, o) == 0) return 120;
        if (ci.IsPrefix(text, query, o)) return 100 - Math.Min(text.Length, 30) * 0.3;
        foreach (var word in text.Split(' ', '-', '_', '.', '(', ')'))
            if (word.Length > 0 && ci.IsPrefix(word, query, o)) return 80;
        // Initials: "vsc" -> "Visual Studio Code"
        var initials = new string(text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w[0]).ToArray());
        if (query.Length >= 2 && ci.IsPrefix(initials, query, o)) return 75;
        if (ci.IndexOf(text, query, o) >= 0) return 60;
        if (keywords != null && ci.IndexOf(keywords, query, o) >= 0) return 45;
        // Subsequence (fuzzy)
        int qi = 0;
        string t = text.ToLowerInvariant(), q = query.ToLowerInvariant();
        foreach (char c in t) if (qi < q.Length && c == q[qi]) qi++;
        return qi == q.Length && q.Length >= 3 ? 25 : 0;
    }

    private static readonly Regex UninstallPrefix = new(@"^(desinstalar|desinstale|uninstall|remover|remove)\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static List<SearchResult> Instant(string query)
    {
        var results = new List<SearchResult>();
        query = query.Trim();
        if (query.Length == 0) return results;

        // Calculator
        var calc = TryCalculate(query);
        if (calc != null)
        {
            string value = calc;
            results.Add(new SearchResult
            {
                Title = "= " + value, Subtitle = query + "   (Enter to copy)", Category = "Calculator", Glyph = "", Score = 200,
                Execute = () => Clipboard.SetText(value),
            });
        }

        // "desinstalar zapfast" / "uninstall zapfast": the matching apps, each with its own uninstaller.
        var uninstall = UninstallPrefix.Match(query);
        if (uninstall.Success)
        {
            string appQuery = uninstall.Groups[2].Value.Trim();
            foreach (var app in AppCatalog.Instance.Apps)
            {
                double s = Score(app.Name, appQuery);
                if (s <= 0) continue;
                var entry = app;
                results.Add(new SearchResult
                {
                    Title = Loc.F("Uninstall {0}", app.Name), Subtitle = app.ExePath ?? "", Category = "Command",
                    Score = s + 150, IconSource = app.IconSource, App = app,
                    Execute = () => AppUninstaller.Uninstall(entry),
                });
            }
        }

        // Apps
        foreach (var app in AppCatalog.Instance.Apps)
        {
            double s = Score(app.Name, query);
            if (s <= 0) continue;
            var entry = app;
            results.Add(new SearchResult
            {
                Title = app.Name, Category = "Application", Score = s + 10, IconSource = app.IconSource,
                Subtitle = app.ExePath,
                RevealPath = app.ExePath,
                FullPath = app.ExePath,
                Section = "Applications",
                App = app,
                Execute = () => Launch.Open(entry.Target),
            });
        }

        // Nimbus commands
        foreach (var c in Commands)
        {
            double s = ScoreNamed(c.Name, query, c.Keywords);
            if (s > 0) results.Add(new SearchResult { Title = Loc.T(c.Name), Category = "Command", Glyph = c.Glyph, Score = s, Execute = c.Run });
        }

        // Windows tools (Device Manager, Services, …)
        foreach (var t in WindowsTools)
        {
            double s = ScoreNamed(t.Name, query, t.Keywords);
            if (s <= 0) continue;
            var tool = t;
            results.Add(new SearchResult
            {
                Title = Loc.T(t.Name), Subtitle = "Windows", Category = "Command", Glyph = t.Glyph, Score = s,
                Execute = () =>
                {
                    if (tool.Admin) Launch.RunAsAdmin(tool.Program);
                    else if (tool.Program == "ipconfig.exe")
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tool.Program, tool.Args) { CreateNoWindow = true, UseShellExecute = false }); } catch { }
                    }
                    else Launch.Open(tool.Program, tool.Args);
                },
            });
        }

        // Settings pages
        foreach (var p in SettingsPages)
        {
            double s = ScoreNamed(p.Name, query, p.Keywords);
            string uri = p.Uri;
            if (s > 0) results.Add(new SearchResult
            {
                Title = Loc.T(p.Name), Subtitle = Loc.T("Settings"), Category = "System Settings", Glyph = "", Score = s - 5,
                Execute = () => Launch.Settings(uri),
            });
        }

        var top = results.OrderByDescending(r => r.Score).Take(12).ToList();

        // Web search fallback is always last.
        string q = query;
        top.Add(new SearchResult
        {
            Title = $"Search the web for “{query}”", Category = "Web", Glyph = "", Score = 1,
            Execute = () => Launch.Open("https://www.bing.com/search?q=" + Uri.EscapeDataString(q)),
        });
        return top;
    }

    private static readonly Regex MathChars = new(@"^[\d\s\.\,\+\-\*/\(\)%\^x×÷]+$", RegexOptions.Compiled);

    public static string TryCalculate(string q)
    {
        if (!MathChars.IsMatch(q) || !q.Any(c => "+-*/%^x×÷".Contains(c)) || !q.Any(char.IsDigit)) return null;
        string expr = q.Replace('×', '*').Replace('x', '*').Replace('÷', '/').Replace(",", "");
        try
        {
            expr = ExpandPower(expr);
            var result = new DataTable().Compute(expr, null);
            if (result == null || result is DBNull) return null;
            double d = Convert.ToDouble(result, CultureInfo.InvariantCulture);
            if (double.IsNaN(d) || double.IsInfinity(d)) return null;
            return Math.Round(d, 10).ToString("#,0.##########", CultureInfo.CurrentCulture);
        }
        catch { return null; }
    }

    /// <summary>DataTable.Compute has no '^'; evaluate simple "a^b" pairs up front.</summary>
    private static string ExpandPower(string expr)
    {
        var rx = new Regex(@"(\d+(?:\.\d+)?)\s*\^\s*(\d+(?:\.\d+)?)");
        while (rx.IsMatch(expr))
            expr = rx.Replace(expr, m => Math.Pow(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture), 1);
        return expr;
    }

    /// <summary>Queries the fast in-memory universal file index (with direct path resolution).</summary>
    public static List<SearchResult> UniversalFiles(string query, int maxResults = 50, CancellationToken ct = default)
    {
        var list = new List<SearchResult>();
        if (string.IsNullOrWhiteSpace(query)) return list;

        string trimmed = query.Trim().Trim('"');
        string exactPath = null;
        if (trimmed.Length >= 2 && Path.IsPathRooted(trimmed))
        {
            try
            {
                bool isDir = Directory.Exists(trimmed);
                bool isFile = !isDir && File.Exists(trimmed);
                if (isDir || isFile)
                {
                    exactPath = Path.GetFullPath(trimmed);
                    string cleaned = exactPath.TrimEnd('\\', '/');
                    string name = Path.GetFileName(cleaned);
                    if (string.IsNullOrEmpty(name)) name = exactPath;
                    string parent = Path.GetDirectoryName(cleaned) ?? "";
                    long size = 0;
                    DateTime modified = DateTime.MinValue;
                    try
                    {
                        if (isDir) modified = new DirectoryInfo(exactPath).LastWriteTimeUtc;
                        else
                        {
                            var fi = new FileInfo(exactPath);
                            size = fi.Length;
                            modified = fi.LastWriteTimeUtc;
                        }
                    }
                    catch { }

                    var exactHit = new UniversalFileIndex.FileHit(exactPath, name, parent, isDir, size, modified, int.MaxValue);
                    list.Add(MapFileHit(exactHit));
                }
            }
            catch { }
        }

        if (ct.IsCancellationRequested) return list;

        var hits = UniversalFileIndex.Instance.Search(query, maxResults, ct);
        foreach (var hit in hits)
        {
            if (ct.IsCancellationRequested) break;
            if (exactPath != null && string.Equals(hit.FullPath, exactPath, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(MapFileHit(hit));
            if (list.Count >= maxResults) break;
        }
        return list;
    }

    private static SearchResult MapFileHit(UniversalFileIndex.FileHit hit)
    {
        string fullPath = hit.FullPath;
        return new SearchResult
        {
            Title = hit.Name,
            Subtitle = TruncateMiddle(hit.ParentDir, 56),
            Category = hit.IsDirectory ? "Folder" : FormatFileBadge(hit),
            Glyph = hit.IsDirectory ? "\uE8B7" : "\uE8A5",
            IconSource = fullPath,
            RevealPath = fullPath,
            FullPath = fullPath,
            IsDirectory = hit.IsDirectory,
            IsFileResult = true,
            SizeBytes = hit.SizeBytes,
            ModifiedUtc = hit.ModifiedUtc,
            Section = "On this PC",
            Score = 5,
            Execute = () => Launch.Open(fullPath),
        };
    }

    private static string TruncateMiddle(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= maxLen || maxLen < 5) return s ?? "";
        int head = (maxLen - 1) / 2;
        int tail = maxLen - 1 - head;
        return s[..head] + "…" + s[^tail..];
    }

    private static string FormatFileBadge(UniversalFileIndex.FileHit hit)
    {
        string ext = Path.GetExtension(hit.Name);
        string kind = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "File";
        return hit.SizeBytes > 0 ? $"{kind} · {FormatSize(hit.SizeBytes)}" : kind;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.#} {units[u]}";
    }

    /// <summary>Queries the Windows Search index for files in the user's profile.</summary>
    public static List<SearchResult> Files(string query, CancellationToken ct)
    {
        var list = new List<SearchResult>();
        query = query.Trim();
        if (query.Length < 2) return list;
        string term = new string(query.Where(c => c != '"' && c != '\'' && c != '*').ToArray()).Trim();
        if (term.Length < 2) return list;

        string scope = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/');
        string sql = "SELECT TOP 12 System.ItemPathDisplay, System.ItemNameDisplay, System.ItemTypeText FROM SYSTEMINDEX " +
                     $"WHERE SCOPE='file:{scope.Replace("'", "''")}' AND CONTAINS(System.FileName, '\"{term}*\"') " +
                     "ORDER BY System.DateModified DESC";
        try
        {
            using var conn = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
            conn.Open();
            using var cmd = new OleDbCommand(sql, conn);
            using var reader = cmd.ExecuteReader();
            while (reader != null && reader.Read())
            {
                if (ct.IsCancellationRequested) break;
                string path = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (path == null) continue;
                string name = reader.IsDBNull(1) ? Path.GetFileName(path) : reader.GetString(1);
                string type = reader.IsDBNull(2) ? "File" : reader.GetString(2);
                bool isDir = Directory.Exists(path);
                list.Add(new SearchResult
                {
                    Title = name,
                    Subtitle = TruncateMiddle(Path.GetDirectoryName(path) ?? "", 56),
                    Category = type,
                    Glyph = isDir ? "\uE8B7" : "\uE8A5",
                    IconSource = path,
                    RevealPath = path,
                    FullPath = path,
                    IsDirectory = isDir,
                    IsFileResult = true,
                    Section = "On this PC",
                    Score = 5,
                    Execute = () => Launch.Open(path),
                });
            }
        }
        catch { /* Windows Search not available */ }
        return list;
    }
}
