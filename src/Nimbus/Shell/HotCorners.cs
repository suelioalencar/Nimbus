using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Forms = System.Windows.Forms;

namespace Nimbus.Shell;

/// <summary>
/// macOS Hot Corners: push the pointer into a screen corner to trigger an action.
/// A short dwell avoids accidental triggers; the corner re-arms once the pointer leaves it.
/// </summary>
public sealed class HotCorners : IDisposable
{
    private const int CornerPx = 2;     // how close to the corner counts
    private const int RearmPx = 40;     // must move this far away before triggering again
    private static readonly TimeSpan Dwell = TimeSpan.FromMilliseconds(180);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private string _current;           // corner the pointer is in
    private DateTime _enteredAt;
    private bool _fired;

    private ScreenRect[] _screens;      // monitor bounds, read again only when the displays change
    private int _lastX = int.MinValue, _lastY = int.MinValue;

    public HotCorners()
    {
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
    }

    /// <summary>How often the pointer is checked (Efficiency mode checks less often).</summary>
    public TimeSpan Interval { get => _timer.Interval; set => _timer.Interval = value; }

    private void OnDisplaysChanged(object sender, EventArgs e) => _screens = null;

    private static ScreenRect[] ReadScreens() =>
        Forms.Screen.AllScreens.Select(sc => new ScreenRect(sc.Bounds.Left, sc.Bounds.Top, sc.Bounds.Right, sc.Bounds.Bottom)).ToArray();

    private void Tick()
    {
        var s = SettingsStore.Current;
        if (s.HotCornerTopLeft == "None" && s.HotCornerTopRight == "None" &&
            s.HotCornerBottomLeft == "None" && s.HotCornerBottomRight == "None") return;
        if (!Win32.GetCursorPos(out var p)) return;
        // Most ticks end here: the pointer has not moved, and no corner is waiting for its dwell or re-arm.
        bool moved = p.X != _lastX || p.Y != _lastY;
        _lastX = p.X; _lastY = p.Y;
        if (!moved && _current == null) return;

        _screens ??= ReadScreens();
        var (corner, screen) = HotCornerGeometry.CornerAt(p.X, p.Y, _screens, CornerPx);
        if (corner != null && (Forms.Control.MouseButtons & (Forms.MouseButtons.Left | Forms.MouseButtons.Right)) != 0)
        {
            _lastX = int.MinValue;   // dragging: look again on the next tick, so letting go in the corner still counts
            return;
        }

        if (corner == null)
        {
            // Re-arm only after moving clearly away from the corner.
            if (_current != null && (screen == null || HotCornerGeometry.FarFromCorners(p.X, p.Y, screen.Value, RearmPx)))
            { _current = null; _fired = false; }
            return;
        }

        if (corner != _current)
        {
            _current = corner;
            _enteredAt = DateTime.Now;
            _fired = false;
            return;
        }

        if (!_fired && DateTime.Now - _enteredAt >= Dwell)
        {
            _fired = true;
            string action = corner switch
            {
                "TL" => s.HotCornerTopLeft,
                "TR" => s.HotCornerTopRight,
                "BL" => s.HotCornerBottomLeft,
                _ => s.HotCornerBottomRight,
            };
            if (!string.IsNullOrEmpty(action) && action != "None" && !FullScreenGuard.IsFullScreenAppActive()) Features.Run(action); // never over a game or a movie
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
    }
}
