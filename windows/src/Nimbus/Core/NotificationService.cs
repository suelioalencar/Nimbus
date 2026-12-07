using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Win32;
using Nimbus.Native;
using Windows.UI.Notifications.Management;

namespace Nimbus.Core;

/// <summary>One notification Windows received (the same ones its Notification Center lists).</summary>
internal sealed class NotificationItem
{
    public long Id;
    public string Aumid;
    public string AppName;
    public string IconSource;
    public string Title;
    public string Body;
    public DateTime Arrived;
}

/// <summary>
/// Shows Windows notifications in Nimbus's own look. It reads the notifications Windows keeps (the same ones its Notification Center
/// shows) and turns off Windows' own pop-up banners for the apps (their notifications still reach the list), so each one appears once, as Nimbus's banner.
/// </summary>
internal sealed class NotificationService
{
    public static NotificationService Instance { get; } = new();

    private const string SettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    private static readonly string Db = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Notifications\wpndatabase.db");
    private static readonly string BackupFile = Path.Combine(SettingsStore.Folder, "notification-banners.json");

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly List<NotificationItem> _items = new();
    private readonly HashSet<long> _dismissed = new();
    private readonly HashSet<long> _seen = new();       // every row already shown, even if the list later drops it
    private bool _first = true, _polling, _running;

    /// <summary>The notifications in the list, newest first.</summary>
    public IReadOnlyList<NotificationItem> Items => _items;

    /// <summary>A notification just arrived (raised on the UI thread).</summary>
    public event Action<NotificationItem> Arrived;
    /// <summary>The list changed (raised on the UI thread).</summary>
    public event Action Changed;

    private NotificationService() { _timer.Tick += async (_, _) => await PollAsync(); }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _first = true;
        _timer.Start();
        _ = Task.Run(SuppressBanners);
    }

    public void Stop()
    {
        if (!_running) { RestoreBanners(); return; }
        _running = false;
        _timer.Stop();
        RestoreBanners();
    }

    public void Dismiss(long id)
    {
        _dismissed.Add(id);
        if (_items.RemoveAll(i => i.Id == id) > 0) Changed?.Invoke();
        _ = RemoveFromWindowsAsync(new[] { id });
    }

    public void Clear()
    {
        var ids = _items.Select(i => i.Id).ToArray();
        foreach (var id in ids) _dismissed.Add(id);
        _items.Clear();
        Changed?.Invoke();
        _ = RemoveFromWindowsAsync(ids);
    }

    private static async Task RemoveFromWindowsAsync(long[] ids)
    {
        try
        {
            var listener = UserNotificationListener.Current;
            if (await listener.RequestAccessAsync() != UserNotificationListenerAccessStatus.Allowed) return;
            foreach (var id in ids) listener.RemoveNotification((uint)id);
        }
        catch { }
    }

    // ---------- reading ----------
    private async Task PollAsync()
    {
        if (_polling || !_running) return;
        _polling = true;
        try
        {
            var found = await Task.Run(ReadAll);
            if (found == null) return;
            if (_first)
            {
                // Everything already in Windows' notification list when Nimbus starts is history. Remember every row,
                // so one that later slides into the visible window cannot pop up as if it had just arrived.
                foreach (var id in await Task.Run(ReadIds)) _seen.Add(id);
            }

            var ids = new HashSet<long>(found.Select(f => f.Id));
            bool changed = _items.RemoveAll(i => !ids.Contains(i.Id)) > 0;   // dismissed in Windows
            var fresh = new List<NotificationItem>();
            foreach (var n in found.OrderBy(f => f.Id))
            {
                if (_dismissed.Contains(n.Id)) continue;
                // _seen remembers every row ever added. The list is capped below the query's window, so a row that
                // falls out of the list (but stays in the database) must not count as a new notification next poll.
                bool first = _seen.Add(n.Id);
                if (_items.All(i => i.Id != n.Id)) { _items.Add(n); changed = true; }
                if (first) fresh.Add(n);
            }
            _items.Sort((a, b) => b.Id.CompareTo(a.Id));
            if (_items.Count > 60) _items.RemoveRange(60, _items.Count - 60);

            if (!_first) foreach (var n in fresh) Arrived?.Invoke(n);
            _first = false;
            if (changed) Changed?.Invoke();
            if (fresh.Count > 0) _ = Task.Run(SuppressBanners);   // a new app may have appeared: its next banner is Nimbus's too
        }
        catch { }
        finally { _polling = false; }
    }

    private static List<long> ReadIds()
    {
        var ids = new List<long>();
        try
        {
            using var db = WinSqlite.OpenRead(Db);
            if (db == null) return ids;
            db.Query("SELECT n.Id FROM Notification n WHERE n.Type = 'toast'", r => ids.Add(r.Int(0)));
        }
        catch { }
        return ids;
    }

    private static List<NotificationItem> ReadAll()
    {
        if (!File.Exists(Db)) return null;
        using var db = WinSqlite.OpenRead(Db);
        if (db == null) return null;
        var list = new List<NotificationItem>();
        bool ok = db.Query(
            "SELECT n.Id, h.PrimaryId, n.Payload, n.ArrivalTime FROM Notification n JOIN NotificationHandler h ON h.RecordId = n.HandlerId WHERE n.Type = 'toast' ORDER BY n.Id DESC LIMIT 60",
            r =>
            {
                var item = Parse(r.Int(0), r.Text(1), r.Text(2), r.Int(3));
                if (item != null) list.Add(item);
            });
        return ok ? list : null;
    }

    private static NotificationItem Parse(long id, string aumid, string payload, long arrival)
    {
        try
        {
            var doc = XDocument.Parse(payload);
            var texts = doc.Descendants("text")
                .Where(t => !string.Equals((string)t.Attribute("placement"), "attribution", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Value.Trim()).Where(t => t.Length > 0).ToList();
            if (texts.Count == 0) return null;

            var (name, icon) = AppInfo(aumid);
            DateTime when;
            try { when = DateTime.FromFileTime(arrival); } catch { when = DateTime.Now; }
            return new NotificationItem
            {
                Id = id, Aumid = aumid, AppName = name, IconSource = icon, Arrived = when,
                Title = texts[0], Body = string.Join("\n", texts.Skip(1)),
            };
        }
        catch { return null; }
    }

    private static (string name, string icon) AppInfo(string aumid)
    {
        try
        {
            var entry = AppCatalog.Instance.FindByAumid(aumid);
            if (entry != null) return (entry.Name, AppCatalog.Instance.IconFor(entry.Target));
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId\" + aumid);
            if (k?.GetValue("DisplayName") is string dn && !dn.StartsWith("@") && dn.Length > 0)
                return (dn, k.GetValue("IconUri") as string);
        }
        catch { }
        string last = aumid.Split('!', '\\').Last().Split('.').Last();
        return (string.IsNullOrWhiteSpace(last) ? aumid : last, null);
    }

    // ---------- turning Windows' banners off (and back on) ----------
    private static readonly object BackupGate = new();

    private static Dictionary<string, int> LoadBackup()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(BackupFile)) ?? new(); }
        catch { return new(); }
    }

    /// <summary>For every app that sends notifications: no Windows banner (the notification still goes to the list). The old setting is remembered.</summary>
    private static void SuppressBanners()
    {
        lock (BackupGate)
        {
            try
            {
                var backup = LoadBackup();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var root = Registry.CurrentUser.OpenSubKey(SettingsKey))
                    if (root != null) foreach (var n in root.GetSubKeyNames()) names.Add(n);
                try
                {
                    using var db = File.Exists(Db) ? WinSqlite.OpenRead(Db) : null;
                    db?.Query("SELECT PrimaryId FROM NotificationHandler", r => { string p = r.Text(0); if (p.Length > 0) names.Add(p); });
                }
                catch { }

                foreach (var name in names)
                {
                    try
                    {
                        using var k = Registry.CurrentUser.CreateSubKey(SettingsKey + "\\" + name);
                        if (k.GetValue("Enabled") is int en && en == 0) continue;         // the person turned this app's notifications off
                        if (k.GetValue("ShowBanner") is int sb && sb == 0 && !backup.ContainsKey(name)) continue;   // they already switched banners off themselves
                        if (!backup.ContainsKey(name)) backup[name] = k.GetValue("ShowBanner") is int old ? old : -1;
                        // Windows drops the notification when a settings key has no "Enabled" value, so set what it would assume anyway.
                        if (k.GetValue("Enabled") == null) k.SetValue("Enabled", 1, RegistryValueKind.DWord);
                        if (k.GetValue("ShowInActionCenter") == null) k.SetValue("ShowInActionCenter", 1, RegistryValueKind.DWord);
                        k.SetValue("ShowBanner", 0, RegistryValueKind.DWord);
                    }
                    catch { }
                }
                Directory.CreateDirectory(SettingsStore.Folder);
                File.WriteAllText(BackupFile, JsonSerializer.Serialize(backup));
            }
            catch { }
        }
    }

    /// <summary>Gives Windows its banners back.</summary>
    public static void RestoreBanners()
    {
        lock (BackupGate)
        {
            try
            {
                if (!File.Exists(BackupFile)) return;
                foreach (var (name, old) in LoadBackup())
                {
                    try
                    {
                        using var k = Registry.CurrentUser.OpenSubKey(SettingsKey + "\\" + name, writable: true);
                        if (k == null) continue;
                        if (old < 0) k.DeleteValue("ShowBanner", false); else k.SetValue("ShowBanner", old, RegistryValueKind.DWord);
                    }
                    catch { }
                }
                File.Delete(BackupFile);
            }
            catch { }
        }
    }
}
