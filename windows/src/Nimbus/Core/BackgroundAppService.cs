namespace Nimbus.Core;

/// <summary>
/// Keeps the list of background programs up to date (every few seconds, off the UI thread) for everything that shows it:
/// the icons in the menu bar and the Background apps popup. One scan serves all menu bars.
/// </summary>
public sealed class BackgroundAppService
{
    public static BackgroundAppService Instance { get; } = new();

    private volatile List<BackgroundApp> _apps = new();
    private readonly SemaphoreSlim _now = new(0, int.MaxValue);
    private int _started;
    private string _signature = "";

    public IReadOnlyList<BackgroundApp> Apps => _apps;

    /// <summary>How an app is remembered in the settings (its order, its pin).</summary>
    public static string KeyOf(BackgroundApp a) => a.Target ?? a.ExePath ?? a.Name;

    public static bool IsPinned(BackgroundApp a) => (SettingsStore.Current.PinnedBackgroundApps ?? new()).Contains(KeyOf(a), StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised on the UI thread when an app is pinned to or unpinned from the menu bar.</summary>
    public static event Action PinsChanged;

    /// <summary>Moves a pinned app one place left (-1) or right (+1) among the pinned icons.</summary>
    public static void MovePinned(BackgroundApp a, int delta)
    {
        var list = new List<string>(SettingsStore.Current.PinnedBackgroundApps ?? new());
        int i = list.FindIndex(k => string.Equals(k, KeyOf(a), StringComparison.OrdinalIgnoreCase));
        if (i < 0) return;
        // Swap with the next pinned app that is running (only those show in the bar), skipping pins whose app is not running now.
        var running = Instance.Apps.Select(KeyOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int j = i + Math.Sign(delta);
        while (j >= 0 && j < list.Count && !running.Contains(list[j])) j += Math.Sign(delta);
        if (j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        SettingsStore.Current.PinnedBackgroundApps = list;
        SettingsStore.Save(raiseEvent: false);
        PinsChanged?.Invoke();
    }

    public static void SetPinned(BackgroundApp a, bool pinned)
    {
        var list = new List<string>(SettingsStore.Current.PinnedBackgroundApps ?? new());
        string key = KeyOf(a);
        list.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (pinned) list.Add(key);
        SettingsStore.Current.PinnedBackgroundApps = list;
        SettingsStore.Save(raiseEvent: false);
        PinsChanged?.Invoke();
    }

    /// <summary>Raised on a background thread when the list changed.</summary>
    public event Action Changed;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = Task.Run(Loop);
    }

    /// <summary>Scan again right away (after quitting something, or when a popup opens).</summary>
    public void RefreshNow()
    {
        if (_now.CurrentCount == 0) _now.Release();
    }

    private async Task Loop()
    {
        while (true)
        {
            try
            {
                var running = WindowTracker.Instance.Apps;
                var list = BackgroundAppManager.Find(WindowTracker.SnapshotProcesses(), running);
                string sig = string.Join("|", list.Select(a => a.Target ?? a.ExePath));
                if (sig != _signature)
                {
                    _signature = sig;
                    _apps = list;
                    Changed?.Invoke();
                }
            }
            catch { }
            await Task.WhenAny(Task.Delay(4000), _now.WaitAsync());
        }
    }
}
