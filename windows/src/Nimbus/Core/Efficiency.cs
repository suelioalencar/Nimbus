using System.Windows.Threading;
using Nimbus.Native;

namespace Nimbus.Core;

/// <summary>
/// Whether Efficiency mode is on right now, and the event the rest of the app follows. "Auto" watches Windows'
/// Energy Saver (a cheap read, every 5 seconds); the rules themselves live in EfficiencyPolicy.
/// </summary>
public static class Efficiency
{
    private static DispatcherTimer _watch;

    public static bool Active { get; private set; }

    /// <summary>Raised on the UI thread when Active changes.</summary>
    public static event Action Changed;

    public static TimeSpan Interval(Poll poll) => EfficiencyPolicy.Interval(poll, Active);

    public static void Start()
    {
        if (_watch != null) return;
        _watch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _watch.Tick += (_, _) => Evaluate();
        SettingsStore.Changed += () => _watch.Dispatcher.BeginInvoke(Evaluate);
        Evaluate();
    }

    private static void Evaluate()
    {
        string mode = SettingsStore.Current.EfficiencyMode;
        bool auto = mode != "On" && mode != "Off";
        // Only "Auto" needs Energy Saver's state, so only "Auto" keeps the watch running.
        if (auto) { if (!_watch.IsEnabled) _watch.Start(); } else _watch.Stop();
        bool active = EfficiencyPolicy.IsActive(mode, auto ? EnergySaver.ReadEffective() : SaverState.Unknown);
        if (active == Active) return;
        Active = active;
        ProcessPower.SetEfficient(active);
        Changed?.Invoke();
    }
}
