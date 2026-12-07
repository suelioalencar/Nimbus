using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Nimbus.Core;
using Nimbus.Native;
using Forms = System.Windows.Forms;

namespace Nimbus.Widgets;

/// <summary>
/// Owns the desktop widgets (Settings: WidgetsEnabled and Widgets). While widgets are off there is nothing at all: no
/// windows, no timer, no event subscriptions.
///
/// While on, one DispatcherTimer serves every widget and wakes only when the earliest one is due: on the minute for the
/// clock, calendar and battery, every 2 seconds while a System Stats widget is shown, every second only if a widget shows
/// seconds. It pauses while the session is locked and while a full-screen app (game, video, presentation) is in front.
///
/// App calls: <see cref="Apply"/> after settings change, <see cref="Rebuild"/> when the glass mode changes,
/// <see cref="Relayout"/> when displays change, <see cref="Stop"/> on exit. Settings calls <see cref="Add"/>,
/// <see cref="Remove"/>, <see cref="RemoveKind"/>, <see cref="Resize"/> and <see cref="ResetPositions"/>.
/// </summary>
public sealed class WidgetHost
{
    public static WidgetHost Instance { get; } = new();

    /// <summary>"Edit Widgets" followed by an ellipsis character (U+2026), the Loc key for the menu item.</summary>
    public static readonly string EditWidgetsText = "Edit Widgets" + (char)0x2026;

    private readonly List<WidgetWindow> _windows = new();
    private DispatcherTimer _timer;
    private bool _running, _locked, _fullScreen;
    private string _signature = "";
    private bool _clock24;
    private string _language;
    private IntPtr _lastForeground;

    /// <summary>Raised after the widget list changed from a widget's own menu or one of the methods below (Settings can redraw its list).</summary>
    public event Action WidgetsChanged;

    private WidgetHost() { }

    public bool IsRunning => _running;
    private bool Paused => _locked || _fullScreen;

    // ===================== lifecycle =====================
    /// <summary>Follows the settings: starts or stops, and adds, removes, resizes or moves windows to match the saved list. Cheap when nothing changed.</summary>
    public void Apply()
    {
        var s = SettingsStore.Current;
        if (!s.WidgetsEnabled) { Stop(); return; }
        if (!_running) { Start(); return; }
        if (_language != Loc.Current) { Rebuild(); return; } // fixed labels ("Battery", "CPU") are built once per window
        Sync();
        if (_clock24 != s.Clock24Hour) UpdateAll();
        Schedule();
    }

    /// <summary>Shows the saved widgets (does nothing while WidgetsEnabled is off or when already running).</summary>
    public void Start()
    {
        if (_running || !SettingsStore.Current.WidgetsEnabled) return;
        _running = true;
        _locked = false;
        _lastForeground = IntPtr.Zero;
        _fullScreen = FullScreenGuard.IsFullScreenAppActive();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        _workAreas = WorkAreaSignature();
        // The menu bar and Dock reserve their space a moment after sign-in; positions saved as fractions of the work area
        // must be worked out again once it has its final size, or widgets land under the menu bar.
        foreach (int ms in new[] { 2000, 6000 }) RelayoutLater(ms);
        WindowTracker.Instance.ForegroundChanged += OnForegroundChanged;
        WindowTracker.Instance.ForegroundMoved += OnForegroundMoved;
        // WindowTracker skips Nimbus's own windows, so a Nimbus window coming to the front from the desktop (Settings opened
        // from a widget's "Edit Widgets…", say) is reported here instead; without it raised widgets would stay above it.
        if (Application.Current != null) Application.Current.Activated += OnAppActivated;
        _timer = new DispatcherTimer(DispatcherPriority.Background);
        _timer.Tick += OnTick;
        Efficiency.Changed += OnEfficiencyChanged;
        Sync();
        Schedule();
    }

    /// <summary>Efficiency mode changes how often timed widgets refresh: refresh now and plan from there.</summary>
    private void OnEfficiencyChanged()
    {
        if (!_running || Paused) return;
        UpdateAll();
        Schedule();
    }

    /// <summary>Closes every widget window and lets go of the timer and every event.</summary>
    public void Stop()
    {
        if (!_running) return;
        _running = false;
        Efficiency.Changed -= OnEfficiencyChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        _raisedWatch?.Stop();
        WindowTracker.Instance.ForegroundChanged -= OnForegroundChanged;
        WindowTracker.Instance.ForegroundMoved -= OnForegroundMoved;
        if (Application.Current != null) Application.Current.Activated -= OnAppActivated;
        if (_timer != null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }
        CloseAll();
    }

    /// <summary>Recreates every window (glass and see-through windows are different window types, see OverlayWindow).</summary>
    public void Rebuild()
    {
        if (!_running) return;
        CloseAll();
        Sync();
        Schedule();
    }

    private string _workAreas = "";
    private DispatcherTimer _raisedWatch;

    private static string WorkAreaSignature() =>
        string.Join(";", Forms.Screen.AllScreens.Select(s => $"{s.DeviceName}|{s.WorkingArea}"));

    /// <summary>Windows reports a changed work area (a menu bar or Dock reserving space) as a settings change.</summary>
    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => RelayoutLater(300);

    private void RelayoutLater(int ms)
    {
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!_running || _windows.Any(w => w.IsDragging)) return;
            string now = WorkAreaSignature();
            if (now == _workAreas) return;
            _workAreas = now;
            Relayout();
        };
        t.Start();
    }

    /// <summary>While widgets are lifted above the desktop (Show Desktop), make sure they drop back once an app is in front.</summary>
    private void WatchRaised()
    {
        _raisedWatch ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _raisedWatch.Tick -= OnRaisedWatch;
        _raisedWatch.Tick += OnRaisedWatch;
        _raisedWatch.Start();
    }

    private void OnRaisedWatch(object sender, EventArgs e)
    {
        var raised = _windows.Where(w => !w.IsClosed && w.Raised).ToList();
        if (!_running || raised.Count == 0) { _raisedWatch.Stop(); return; }
        IntPtr fg = Win32.GetForegroundWindow();
        string cls = fg == IntPtr.Zero ? "" : Win32.GetClass(fg);
        if (cls is "Progman" or "WorkerW") return;
        foreach (var w in raised) w.SendToBottom();
    }

    /// <summary>Puts every widget back on its display after displays, resolutions or scaling changed.</summary>
    public void Relayout()
    {
        if (!_running) return;
        foreach (var w in _windows.ToList()) Place(w);
    }

    private void CloseAll()
    {
        foreach (var w in _windows.ToList())
            try { w.Close(); } catch { }
        _windows.Clear();
        _signature = "";
    }

    // ===================== Settings API =====================
    /// <summary>True when a widget of this kind is on the desktop list.</summary>
    public bool Has(string kind) => List.Any(p => p.Kind == kind);

    /// <summary>
    /// Adds a widget of this kind ("Clock", "Calendar", "Battery" or "Stats") at the first free spot from the top-right of
    /// the primary display, saves, and shows it if widgets are on. Returns null for an unknown kind.
    /// </summary>
    public WidgetPlacement Add(string kind, string size = "Small")
    {
        if (!WidgetLayout.IsKnownKind(kind)) return null;
        var screens = Screens();
        var primary = WidgetLayout.ResolveScreen("", screens.Select(s => s.Layout).ToList());
        var area = primary?.WorkArea ?? new LayoutRect(0, 0, 1280, 720);
        var onPrimary = List.Where(p => WidgetLayout.ResolveScreen(p.Screen, screens.Select(s => s.Layout).ToList())?.Name == primary?.Name);
        var placement = WidgetLayout.DefaultFor(kind, onPrimary.ToList(), area, size, "");
        List.Add(placement);
        Changed();
        return placement;
    }

    /// <summary>Removes one widget by its id. False when there is no such widget.</summary>
    public bool Remove(string id)
    {
        int n = List.RemoveAll(p => p.Id == id);
        if (n > 0) Changed();
        return n > 0;
    }

    /// <summary>Removes every widget of this kind; returns how many went.</summary>
    public int RemoveKind(string kind)
    {
        int n = List.RemoveAll(p => p.Kind == kind);
        if (n > 0) Changed();
        return n;
    }

    /// <summary>Switches a widget between "Small" and "Medium" (same top-left corner, kept inside the display).</summary>
    public bool Resize(string id, string size)
    {
        var p = List.FirstOrDefault(x => x.Id == id);
        size = WidgetLayout.NormalizeSize(size);
        if (p == null || p.Size == size) return false;
        p.Size = size;
        var scr = ScreenFor(p);
        if (scr != null)
        {
            var area = scr.Value.Layout.WorkArea;
            WidgetLayout.MoveTo(p, WidgetLayout.ToPixels(p.X, p.Y, area), area); // pull the bigger widget back inside
        }
        Changed();
        return true;
    }

    /// <summary>Moves every widget back to the primary display, laid out from the top-right in list order.</summary>
    public void ResetPositions()
    {
        var screens = Screens();
        var area = WidgetLayout.ResolveScreen("", screens.Select(s => s.Layout).ToList())?.WorkArea ?? new LayoutRect(0, 0, 1280, 720);
        var placed = new List<WidgetPlacement>();
        foreach (var p in List)
        {
            var d = WidgetLayout.DefaultFor(p.Kind, placed, area, p.Size, "");
            p.Screen = "";
            p.X = d.X;
            p.Y = d.Y;
            placed.Add(p);
        }
        Changed();
    }

    private static List<WidgetPlacement> List => SettingsStore.Current.Widgets ??= new();

    /// <summary>Saves without the settings-changed event (that would re-apply every setting for one widget) and updates the windows.</summary>
    private void Changed()
    {
        SettingsStore.Save(raiseEvent: false);
        if (_running)
        {
            Sync();
            Schedule();
        }
        WidgetsChanged?.Invoke();
    }

    // ===================== windows =====================
    private static string Signature(IEnumerable<WidgetPlacement> list) =>
        string.Join(";", list.Select(p => $"{p.Id}|{p.Kind}|{WidgetLayout.NormalizeSize(p.Size)}|{p.Screen}|{p.X:R}|{p.Y:R}"));

    /// <summary>Makes the open windows match the saved list.</summary>
    private void Sync()
    {
        var list = List;
        foreach (var p in list)
            if (string.IsNullOrEmpty(p.Id)) p.Id = Guid.NewGuid().ToString("N");

        string sig = Signature(list);
        if (sig == _signature && _windows.All(w => !w.IsClosed)) return;
        _signature = sig;

        var wanted = new Dictionary<string, WidgetPlacement>();
        foreach (var p in list)
            if (WidgetLayout.IsKnownKind(p.Kind) && !wanted.ContainsKey(p.Id)) wanted[p.Id] = p;

        // Close windows that are gone, changed kind or size, or were closed from outside.
        foreach (var w in _windows.ToList())
        {
            bool keep = !w.IsClosed && wanted.TryGetValue(w.Placement.Id, out var p) && ReferenceEquals(p, w.Placement)
                        && w.Body.Kind == p.Kind && w.Body.Size == WidgetLayout.NormalizeSize(p.Size);
            if (keep) continue;
            _windows.Remove(w);
            try { w.Close(); } catch { }
        }

        var now = DateTime.Now;
        foreach (var p in wanted.Values)
        {
            var w = _windows.FirstOrDefault(x => x.Placement.Id == p.Id);
            if (w != null) { Place(w); continue; }
            var body = Create(p.Kind, p.Size);
            if (body == null) continue;
            w = new WidgetWindow(p, body);
            new WindowInteropHelper(w).EnsureHandle(); // glass, styles and the bottom-keeping hook, before anything is drawn
            UpdateOne(w, now); // shows real values on the first frame, even while paused
            Place(w);
            w.Show();
            w.SendToBottom();
            _windows.Add(w);
        }
        _clock24 = SettingsStore.Current.Clock24Hour;
        _language = Loc.Current;
    }

    private static WidgetContent Create(string kind, string size) => kind switch
    {
        "Clock" => new ClockWidget(size),
        "Calendar" => new CalendarWidget(size),
        "Battery" => new BatteryWidget(size),
        "Stats" => new StatsWidget(size),
        "Date" => new DateWidget(size),
        "Storage" => new StorageWidget(size),
        "Year" => new YearWidget(size),
        "Network" => new NetworkWidget(size),
        "SpeedTest" => new SpeedTestWidget(size),
        "Uptime" => new UptimeWidget(size),
        "Weather" => new WeatherWidget(size),
        _ => null,
    };

    /// <summary>One display: the WinForms screen (device pixels), its scale, and its work area in DIP for the layout maths.</summary>
    private readonly record struct ScreenInfo(Forms.Screen Screen, double Scale, LayoutScreen Layout);

    private static List<ScreenInfo> Screens()
    {
        var list = new List<ScreenInfo>();
        foreach (var s in Forms.Screen.AllScreens)
        {
            double k = Win32.GetScaleForScreen(s);
            if (k <= 0) k = 1;
            var wa = s.WorkingArea;
            list.Add(new ScreenInfo(s, k, new LayoutScreen(s.DeviceName, s.Primary, new LayoutRect(wa.Left / k, wa.Top / k, wa.Width / k, wa.Height / k))));
        }
        return list;
    }

    private static ScreenInfo? ScreenFor(WidgetPlacement p)
    {
        var screens = Screens();
        var hit = WidgetLayout.ResolveScreen(p.Screen, screens.Select(s => s.Layout).ToList());
        if (hit == null) return null;
        return screens.First(s => s.Layout.Name == hit.Value.Name);
    }

    /// <summary>Puts a window where its placement says, on its display (or the primary one when that display is gone).</summary>
    internal void Place(WidgetWindow w)
    {
        if (w.IsClosed) return;
        var scr = ScreenFor(w.Placement);
        if (scr == null) return;
        var (_, k, layout) = scr.Value;
        var b = WidgetLayout.Bounds(w.Placement, layout.WorkArea);
        w.Width = b.Width;
        w.Height = b.Height;
        w.PlaceAt((int)Math.Round(b.X * k), (int)Math.Round(b.Y * k), (int)Math.Round(b.Width * k), (int)Math.Round(b.Height * k));
    }

    /// <summary>While dragging: the window's new top-left in device pixels, snapped to the grid of the display under the pointer.</summary>
    internal void DragTo(WidgetWindow w, int leftPx, int topPx, Win32.POINT cursor)
    {
        var (_, k, layout) = ScreenAt(cursor);
        var size = WidgetLayout.SizeOf(w.Placement.Kind, w.Placement.Size);
        var at = WidgetLayout.ClampToWorkArea(WidgetLayout.Snap(new LayoutPoint(leftPx / k, topPx / k), layout.WorkArea), size, layout.WorkArea);
        Win32.SetWindowPos(w.Handle, IntPtr.Zero, (int)Math.Round(at.X * k), (int)Math.Round(at.Y * k), 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    /// <summary>After a drag: saves the new display and position, then places the window exactly (its size may follow a new scaling).</summary>
    internal void Drop(WidgetWindow w)
    {
        if (w.IsClosed) return;
        Win32.GetWindowRect(w.Handle, out var r);
        Win32.GetCursorPos(out var cursor);
        var (screen, k, layout) = ScreenAt(cursor);
        WidgetLayout.MoveTo(w.Placement, new LayoutPoint(r.Left / k, r.Top / k), layout.WorkArea);
        w.Placement.Screen = screen.DeviceName;
        _signature = Signature(List); // the windows already match: no rebuild for a move
        SettingsStore.Save(raiseEvent: false);
        Place(w);
        WidgetsChanged?.Invoke();
    }

    private static ScreenInfo ScreenAt(Win32.POINT p)
    {
        var screens = Screens();
        var under = Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));
        foreach (var s in screens)
            if (s.Screen.DeviceName == under.DeviceName) return s;
        foreach (var s in screens)
            if (s.Screen.Primary) return s;
        return screens[0];
    }

    // ===================== timer =====================
    private static DateTime NextDueFor(WidgetContent c, DateTime now)
    {
        if (c.NeedsSeconds) return now.Date.AddSeconds(Math.Floor(now.TimeOfDay.TotalSeconds) + 1);
        if (c.Interval is TimeSpan t) return now + EfficiencyPolicy.WidgetInterval(t, Efficiency.Active);
        return now.Date.AddMinutes(Math.Floor(now.TimeOfDay.TotalMinutes) + 1); // on the minute
    }

    private static void UpdateOne(WidgetWindow w, DateTime now)
    {
        try { w.Body.Update(now); } catch { } // one bad reading must not stop the other widgets
        w.RefreshName();
        w.NextDue = NextDueFor(w.Body, now);
    }

    private void UpdateAll()
    {
        var now = DateTime.Now;
        foreach (var w in _windows.ToList()) if (!w.IsClosed) UpdateOne(w, now);
        _clock24 = SettingsStore.Current.Clock24Hour;
        _language = Loc.Current;
    }

    /// <summary>Sets the one timer to the earliest due widget (or stops it when paused or empty).</summary>
    private void Schedule()
    {
        if (_timer == null) return;
        _timer.Stop();
        if (Paused || _windows.Count == 0) return;
        var wait = _windows.Min(w => w.NextDue) - DateTime.Now;
        if (wait < TimeSpan.FromMilliseconds(50)) wait = TimeSpan.FromMilliseconds(50);
        if (wait > TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
        _timer.Interval = wait;
        _timer.Start();
    }

    private void OnTick(object sender, EventArgs e)
    {
        _timer?.Stop();
        if (!_running) return;
        if (FullScreenGuard.IsFullScreenAppActive()) { _fullScreen = true; return; } // resumes on the next foreground change
        var now = DateTime.Now;
        foreach (var w in _windows.ToList())
            if (!w.IsClosed && now >= w.NextDue) UpdateOne(w, now);
        Schedule();
    }

    /// <summary>Back from a pause: everything is stale, so read it all now and start ticking again.</summary>
    private void Resume()
    {
        if (!_running || Paused) return;
        UpdateAll();
        Schedule();
    }

    // ===================== pauses and Show Desktop =====================
    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null) return;
        d.BeginInvoke(() =>
        {
            if (!_running) return;
            switch (e.Reason)
            {
                case SessionSwitchReason.SessionLock:
                case SessionSwitchReason.ConsoleDisconnect:
                case SessionSwitchReason.RemoteDisconnect:
                    _locked = true;
                    _timer?.Stop();
                    break;
                case SessionSwitchReason.SessionUnlock:
                case SessionSwitchReason.ConsoleConnect:
                case SessionSwitchReason.RemoteConnect:
                    if (!_locked) break;
                    _locked = false;
                    Resume();
                    break;
            }
        });
    }

    private void OnForegroundChanged()
    {
        if (!_running) return;
        IntPtr fg = Win32.GetForegroundWindow();

        // Show Desktop (Win+D) brings the desktop window over every app window and over the widgets too: lift the widgets
        // above it while it is in front, and send them back to the bottom once an app is in front again.
        string cls = fg == IntPtr.Zero ? "" : Win32.GetClass(fg);
        bool desktop = cls is "Progman" or "WorkerW";
        // The foreground event arrives before Show Desktop has finished moving the desktop up, so a check made now still
        // finds the widgets above it: lift them at once and again a moment later, while the desktop is still in front.
        if (desktop)
        {
            RaiseAboveDesktop(fg);
            foreach (int ms in new[] { 200, 600 })
            {
                var again = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(ms) };
                again.Tick += (_, _) => { again.Stop(); if (_running && Win32.GetForegroundWindow() == fg) RaiseAboveDesktop(fg); };
                again.Start();
            }
        }
        else
        {
            foreach (var w in _windows)
                if (!w.IsClosed && w.Raised) w.SendToBottom();
        }

        // The title of the window in front changing raises this too: only look again when the window itself changed.
        if (fg == _lastForeground && !_fullScreen) return;
        _lastForeground = fg;
        CheckFullScreen();
    }

    private void OnAppActivated(object sender, EventArgs e) => OnForegroundChanged();

    /// <summary>Puts every widget above the desktop window <paramref name="desktop"/> when it covers them.</summary>
    private void RaiseAboveDesktop(IntPtr desktop)
    {
        foreach (var w in _windows)
            if (!w.IsClosed && (!w.Raised || w.IsBelow(desktop))) w.RaiseAboveDesktop();
        WatchRaised();
    }

    /// <summary>A full-screen app that leaves full screen (F11 again) only moves; check only while paused for it.</summary>
    private void OnForegroundMoved(IntPtr hwnd)
    {
        if (_running && _fullScreen) CheckFullScreen();
    }

    private void CheckFullScreen()
    {
        bool fs = FullScreenGuard.IsFullScreenAppActive();
        if (fs == _fullScreen) return;
        _fullScreen = fs;
        if (fs) _timer?.Stop();
        else Resume();
    }
}
