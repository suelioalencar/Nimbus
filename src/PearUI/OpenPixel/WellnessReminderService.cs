using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PearUI.Core;

namespace PearUI.OpenPixel;

public sealed record WellnessAlert(
    string Id,
    string Title,
    string Subtitle,
    string Glyph,
    Color AccentColor,
    int IntervalMinutes);

/// <summary>
/// Schedules periodic wellness reminders (water, posture, 20-20-20 eyes, stretching)
/// and raises <see cref="AlertTriggered"/> when one becomes due outside fullscreen games.
/// </summary>
public sealed class WellnessReminderService
{
    public static WellnessReminderService Instance { get; } = new();

    private sealed record ReminderDefinition(
        string Id,
        string Title,
        string Subtitle,
        string Glyph,
        Color AccentColor);

    private static readonly ReminderDefinition[] Definitions =
    [
        new(
            "water",
            "Hora de beber água!",
            "Hidrate-se para manter foco e energia.",
            "\uEB42",
            Color.FromRgb(0x38, 0xBD, 0xF8)),
        new(
            "posture",
            "Arrume a postura!",
            "Alinhe os ombros, relaxe o pescoço e apoie as costas.",
            "\uE77B",
            Color.FromRgb(0x34, 0xD3, 0x99)),
        new(
            "eyes",
            "Descanse os olhos",
            "Regra 20-20-20: olhe a 6m de distância por 20 segundos.",
            "\uE890",
            Color.FromRgb(0xA7, 0x8B, 0xFA)),
        new(
            "stretch",
            "Hora de alongar!",
            "Levante-se por 1 minuto e movimente o corpo.",
            "\uE805",
            Color.FromRgb(0xFB, 0x92, 0x3C))
    ];

    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, DateTime> _nextDue = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _lastIntervals = new(StringComparer.OrdinalIgnoreCase);
    private bool _schedulesInitialized;

    public event Action<WellnessAlert> AlertTriggered;

    private WellnessReminderService()
    {
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(15), DispatcherPriority.Background, OnTick, dispatcher);
        _timer.Stop();
        SettingsStore.Changed += OnSettingsChanged;
    }

    public IReadOnlyList<WellnessAlert> AllReminders =>
        Definitions.Select(d => CreateAlert(d, GetConfiguredInterval(d.Id))).ToList();

    public void Start()
    {
        if (!_schedulesInitialized)
            ResetSchedules();

        if (!_timer.IsEnabled)
            _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
    }

    public void ResetSchedules()
    {
        DateTime now = DateTime.Now;
        foreach (var def in Definitions)
        {
            int interval = GetConfiguredInterval(def.Id);
            _lastIntervals[def.Id] = interval;
            if (interval > 0)
                _nextDue[def.Id] = now.AddMinutes(interval);
            else
                _nextDue.Remove(def.Id);
        }
        _schedulesInitialized = true;
    }

    public void TriggerNow(string id)
    {
        var def = FindDefinition(id);
        if (def == null) return;

        AlertTriggered?.Invoke(CreateAlert(def, GetConfiguredInterval(def.Id)));
    }

    public void Snooze(string id, int minutes = 10)
    {
        var def = FindDefinition(id);
        if (def == null) return;

        EnsureInitialized();
        _nextDue[def.Id] = DateTime.Now.AddMinutes(minutes);
    }

    public void MarkDone(string id)
    {
        var def = FindDefinition(id);
        if (def == null) return;

        EnsureInitialized();
        int interval = GetConfiguredInterval(def.Id);
        if (interval > 0)
            _nextDue[def.Id] = DateTime.Now.AddMinutes(interval);
        else
            _nextDue.Remove(def.Id);
    }

    public (WellnessAlert Alert, TimeSpan Remaining) GetNextUpcoming()
    {
        if (!SettingsStore.Current.WellnessRemindersEnabled)
            return (null, TimeSpan.Zero);

        EnsureInitialized();
        DateTime now = DateTime.Now;
        WellnessAlert soonestAlert = null;
        DateTime soonestDue = DateTime.MaxValue;

        foreach (var def in Definitions)
        {
            int interval = GetConfiguredInterval(def.Id);
            if (interval <= 0) continue;
            if (!_nextDue.TryGetValue(def.Id, out DateTime due)) continue;

            if (due < soonestDue)
            {
                soonestDue = due;
                soonestAlert = CreateAlert(def, interval);
            }
        }

        if (soonestAlert == null)
            return (null, TimeSpan.Zero);

        TimeSpan remaining = soonestDue - now;
        return (soonestAlert, remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining);
    }

    private void OnTick(object sender, EventArgs e)
    {
        if (!SettingsStore.Current.WellnessRemindersEnabled) return;
        if (GameDetector.IsGameInFront()) return;

        EnsureInitialized();
        DateTime now = DateTime.Now;

        foreach (var def in Definitions)
        {
            int interval = GetConfiguredInterval(def.Id);
            if (interval <= 0)
            {
                _nextDue.Remove(def.Id);
                continue;
            }

            if (!_nextDue.TryGetValue(def.Id, out DateTime due))
            {
                _nextDue[def.Id] = now.AddMinutes(interval);
                continue;
            }

            if (now >= due)
            {
                _nextDue[def.Id] = now.AddMinutes(interval);
                AlertTriggered?.Invoke(CreateAlert(def, interval));
            }
        }
    }

    private void OnSettingsChanged()
    {
        if (!_schedulesInitialized) return;

        DateTime now = DateTime.Now;
        foreach (var def in Definitions)
        {
            int interval = GetConfiguredInterval(def.Id);
            _lastIntervals.TryGetValue(def.Id, out int prevInterval);
            if (interval == prevInterval) continue;

            _lastIntervals[def.Id] = interval;
            if (interval <= 0)
            {
                _nextDue.Remove(def.Id);
            }
            else if (prevInterval <= 0 || !_nextDue.TryGetValue(def.Id, out DateTime existingDue) || now.AddMinutes(interval) < existingDue)
            {
                _nextDue[def.Id] = now.AddMinutes(interval);
            }
        }
    }

    private void EnsureInitialized()
    {
        if (!_schedulesInitialized)
            ResetSchedules();
    }

    private static ReminderDefinition FindDefinition(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return Array.Find(Definitions, d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private static int GetConfiguredInterval(string id) => id.ToLowerInvariant() switch
    {
        "water" => SettingsStore.Current.WellnessWaterMinutes,
        "posture" => SettingsStore.Current.WellnessPostureMinutes,
        "eyes" => SettingsStore.Current.WellnessEyesMinutes,
        "stretch" => SettingsStore.Current.WellnessStretchMinutes,
        _ => 0
    };

    private static WellnessAlert CreateAlert(ReminderDefinition def, int intervalMinutes) =>
        new(def.Id, def.Title, def.Subtitle, def.Glyph, def.AccentColor, intervalMinutes);
}
