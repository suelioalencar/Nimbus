using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;
using Forms = System.Windows.Forms;

namespace Nimbus.MenuBar;

/// <summary>
/// The empty part of the menu bar works like the title bar of the window in front: drag to move it (a maximized window is restored
/// first), double-click to maximize or restore. Near the edges of the screen the window snaps, with an outline showing where it will go;
/// holding it at the far left or right edge carries it to the next virtual desktop.
/// </summary>
public partial class MenuBarWindow
{
    private enum SnapZone { None, Maximize, Left, Right, TopLeft, TopRight, BottomLeft, BottomRight }

    private static readonly TimeSpan EdgeDwell = TimeSpan.FromMilliseconds(700);
    private const long WS_THICKFRAME = 0x00040000L;

    private IntPtr _tbTarget;
    private Win32.POINT _tbStart;
    private Win32.RECT _tbRect;
    private bool _tbMoved;
    private SnapPreview _preview;
    private SnapZone _zone;
    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private int _dragEdgeSide;
    private DateTime _dragEdgeSince;
    private bool _dragEdgeFired;

    private void InitTitleBarDrag()
    {
        Root.Background = Brushes.Transparent;
        Root.MouseLeftButtonDown += TitleBar_MouseDown;
        Root.MouseMove += TitleBar_MouseMove;
        Root.MouseLeftButtonUp += TitleBar_MouseUp;
        Root.LostMouseCapture += (_, _) => EndTitleBarDrag(snap: false);
        _dragTimer.Tick += (_, _) => { if (_tbTarget != IntPtr.Zero && _tbMoved) { Win32.GetCursorPos(out var now); UpdateDragFeedback(now); } };
    }

    private static bool CanMaximize(IntPtr hwnd) => (Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64() & Win32.WS_MAXIMIZEBOX) != 0;
    private static bool CanResize(IntPtr hwnd) => (Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64() & WS_THICKFRAME) != 0;

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton != MouseButton.Left) return;
        var target = WindowTracker.Instance.ForegroundWindow;
        if (target == IntPtr.Zero || !Win32.IsWindow(target)) return;
        if (Win32.GetClass(target) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return;

        _popup?.CloseMenu();
        _openMenu?.CloseMenu();
        e.Handled = true;

        if (e.ClickCount == 2)
        {
            if (CanMaximize(target)) Win32.ShowWindow(target, Win32.IsZoomed(target) ? Win32.SW_RESTORE : Win32.SW_MAXIMIZE);
            return;
        }

        Win32.GetCursorPos(out _tbStart);
        Win32.GetWindowRect(target, out _tbRect);
        _tbTarget = target;
        _tbMoved = false;
        _zone = SnapZone.None;
        _dragEdgeSide = 0;
        _dragEdgeFired = false;
        Root.CaptureMouse();
    }

    private void TitleBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (_tbTarget == IntPtr.Zero || e.LeftButton != MouseButtonState.Pressed) return;
        Win32.GetCursorPos(out var now);

        if (!_tbMoved)
        {
            if (Math.Abs(now.X - _tbStart.X) < 4 && Math.Abs(now.Y - _tbStart.Y) < 4) return;
            _tbMoved = true;
            if (Win32.IsZoomed(_tbTarget)) RestoreUnderPointer();
            _dragTimer.Start();
        }

        var work = Forms.Screen.FromPoint(new System.Drawing.Point(now.X, now.Y)).WorkingArea;
        int left = _tbRect.Left + now.X - _tbStart.X;
        int top = Math.Max(work.Top, _tbRect.Top + now.Y - _tbStart.Y);
        Win32.SetWindowPos(_tbTarget, IntPtr.Zero, left, top, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        UpdateDragFeedback(now);
    }

    private void TitleBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        EndTitleBarDrag(snap: true);
        Root.ReleaseMouseCapture();
    }

    private void EndTitleBarDrag(bool snap)
    {
        var target = _tbTarget;
        bool moved = _tbMoved;
        var zone = _dragEdgeFired ? SnapZone.None : _zone;
        _tbTarget = IntPtr.Zero;
        _tbMoved = false;
        _dragTimer.Stop();
        _preview?.Hide();
        _zone = SnapZone.None;
        if (!snap || !moved || target == IntPtr.Zero || zone == SnapZone.None || !Win32.IsWindow(target)) return;

        Win32.GetCursorPos(out var now);
        var r = ZoneRect(zone, now);
        if (zone == SnapZone.Maximize) Win32.ShowWindow(target, Win32.SW_MAXIMIZE);
        else WindowActions.MoveTo(target, r.Left, r.Top, r.Width, r.Height);
    }

    /// <summary>The snap outline, and the hold-at-the-edge move to the next desktop.</summary>
    private void UpdateDragFeedback(Win32.POINT now)
    {
        var virtualScreen = Forms.SystemInformation.VirtualScreen;
        int side = now.X <= virtualScreen.Left + 2 ? -1 : now.X >= virtualScreen.Right - 3 ? 1 : 0;
        if (side == 0)
        {
            if (_dragEdgeSide != 0 && now.X > virtualScreen.Left + 40 && now.X < virtualScreen.Right - 40) { _dragEdgeSide = 0; _dragEdgeFired = false; }
        }
        else if (_dragEdgeSide != side)
        {
            _dragEdgeSide = side;
            _dragEdgeSince = DateTime.UtcNow;
            _dragEdgeFired = false;
        }
        else if (!_dragEdgeFired && DateTime.UtcNow - _dragEdgeSince >= EdgeDwell)
        {
            if (VirtualDesktops.MoveWindowAdjacent(_tbTarget, side > 0)) _dragEdgeFired = true;
            else _dragEdgeSince = DateTime.MaxValue;   // no desktop on that side: keep the snap, do not keep trying
        }

        var zone = _dragEdgeFired || !CanResize(_tbTarget) ? SnapZone.None : ZoneAt(now);
        if (zone == _zone) { if (zone != SnapZone.None) _preview?.ShowAt(Inset(ZoneRect(zone, now))); return; }
        _zone = zone;
        if (zone == SnapZone.None) { _preview?.Hide(); return; }
        _preview ??= new SnapPreview();
        _preview.ShowAt(Inset(ZoneRect(zone, now)));
    }

    private static SnapZone ZoneAt(Win32.POINT p)
    {
        var b = Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y)).Bounds;
        const int edge = 2, corner = 90;
        bool left = p.X <= b.Left + edge, right = p.X >= b.Right - 1 - edge, top = p.Y <= b.Top + edge;
        if (left || right)
        {
            if (p.Y <= b.Top + corner) return left ? SnapZone.TopLeft : SnapZone.TopRight;
            if (p.Y >= b.Bottom - 1 - corner) return left ? SnapZone.BottomLeft : SnapZone.BottomRight;
            return left ? SnapZone.Left : SnapZone.Right;
        }
        return top ? SnapZone.Maximize : SnapZone.None;
    }

    private static System.Drawing.Rectangle ZoneRect(SnapZone zone, Win32.POINT p)
    {
        var a = Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y)).WorkingArea;
        int hw = a.Width / 2, hh = a.Height / 2;
        return zone switch
        {
            SnapZone.Left => new(a.Left, a.Top, hw, a.Height),
            SnapZone.Right => new(a.Left + hw, a.Top, a.Width - hw, a.Height),
            SnapZone.TopLeft => new(a.Left, a.Top, hw, hh),
            SnapZone.TopRight => new(a.Left + hw, a.Top, a.Width - hw, hh),
            SnapZone.BottomLeft => new(a.Left, a.Top + hh, hw, a.Height - hh),
            SnapZone.BottomRight => new(a.Left + hw, a.Top + hh, a.Width - hw, a.Height - hh),
            _ => a,
        };
    }

    private static System.Drawing.Rectangle Inset(System.Drawing.Rectangle r) => new(r.Left + 8, r.Top + 8, Math.Max(10, r.Width - 16), Math.Max(10, r.Height - 16));

    /// <summary>Like dragging a title bar: the window returns to its normal size with the pointer at the same relative spot on it.</summary>
    private void RestoreUnderPointer()
    {
        double ratio = _tbRect.Width > 0 ? Math.Clamp((double)(_tbStart.X - _tbRect.Left) / _tbRect.Width, 0, 1) : 0.5;
        Win32.ShowWindow(_tbTarget, Win32.SW_RESTORE);
        Win32.GetWindowRect(_tbTarget, out var normal);
        int left = _tbStart.X - (int)(normal.Width * ratio);
        int top = _tbStart.Y - 16;
        Win32.SetWindowPos(_tbTarget, IntPtr.Zero, left, top, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        _tbRect = new Win32.RECT(left, top, left + normal.Width, top + normal.Height);
    }
}
