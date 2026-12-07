using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using Nimbus.Native;
using Nimbus.Shell;
using Nimbus.Themes;

namespace Nimbus.Widgets;

/// <summary>
/// One desktop widget: a frosted panel that sits above the wallpaper and below every app window.
///
/// Z-order: the window is an ordinary (not topmost) tool window placed at HWND_BOTTOM, and it answers every
/// WM_WINDOWPOSCHANGING by putting itself back at the bottom, so clicks or other apps can't bring it forward. Windows keeps
/// the desktop's own window (Progman) under everything, so "bottom" is just above the wallpaper. Show Desktop (Win+D)
/// lifts the desktop over every window, ours included; <see cref="WidgetHost"/> then lifts the widgets above it
/// (<see cref="RaiseAboveDesktop"/>) and puts them back at the bottom as soon as an app is in front again.
/// It is never parented into the desktop's WorkerW: that breaks with Explorer restarts and wallpaper tools.
///
/// It never takes focus (no activation on click); drag moves it on an 8 DIP grid and right-click opens its menu.
/// </summary>
internal sealed class WidgetWindow : OverlayWindow
{
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint GW_HWNDPREV = 3;
    private const int DragThreshold = 4; // device pixels before a press becomes a drag

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd, hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    public WidgetPlacement Placement { get; }
    public WidgetContent Body { get; }
    /// <summary>When the content should be read again (the host's single timer runs to the earliest of these).</summary>
    public DateTime NextDue { get; set; } = DateTime.MinValue;
    /// <summary>True while the widget sits above other windows because the desktop was brought forward (Show Desktop).</summary>
    public bool Raised { get; private set; }
    public bool IsClosed { get; private set; }
    public bool IsDragging => _dragging;

    private bool _down, _dragging;
    private Win32.POINT _pressCursor;
    private Win32.RECT _pressRect;

    public WidgetWindow(WidgetPlacement placement, WidgetContent body) : base(SurfaceKind.Popup, noActivate: true)
    {
        Placement = placement;
        Body = body;
        Topmost = false; // every other shell surface is topmost; widgets live at the bottom instead (see the class notes)
        Title = "Nimbus Widget";
        Focusable = false;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var size = WidgetLayout.SizeOf(placement.Kind, placement.Size);
        Width = size.Width;
        Height = size.Height;
        Content = body.Root;

        MouseLeftButtonDown += OnPress;
        MouseMove += OnMove;
        MouseLeftButtonUp += (_, e) => { if (_down) { e.Handled = true; EndDrag(); } };
        LostMouseCapture += (_, _) => { if (_down) EndDrag(); };
        MouseRightButtonUp += OnMenu;
        DpiChanged += (_, _) => { if (!_dragging && !IsClosed) Dispatcher.BeginInvoke(() => { if (!IsClosed) WidgetHost.Instance.Place(this); }); };
        Closed += (_, _) => { IsClosed = true; Body.Dispose(); };
    }

    /// <summary>Frosted with the tint meant for text over any wallpaper.</summary>
    protected override System.Windows.Media.Color GlassTint => ThemeManager.ReadableGlassTint;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(Handle)?.AddHook(KeepAtBottom);
    }

    private IntPtr KeepAtBottom(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && !Raised && lParam != IntPtr.Zero)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & Win32.SWP_NOZORDER) == 0 && pos.hwndInsertAfter != Win32.HWND_BOTTOM)
            {
                pos.hwndInsertAfter = Win32.HWND_BOTTOM;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>Applies the values the content just read to the screen-reader name.</summary>
    public void RefreshName() => AutomationProperties.SetName(this, Body.AccessibleName ?? "");

    /// <summary>Moves and sizes the window in device pixels, keeping its place in the z-order rules above.</summary>
    public void PlaceAt(int x, int y, int w, int h) =>
        Win32.SetWindowPos(Handle, Raised ? Win32.HWND_TOP : Win32.HWND_BOTTOM, x, y, w, h, Win32.SWP_NOACTIVATE);

    /// <summary>Back to just above the wallpaper. HWND_BOTTOM also clears the topmost state <see cref="RaiseAboveDesktop"/> set.</summary>
    public void SendToBottom()
    {
        Raised = false;
        Win32.SetWindowPos(Handle, Win32.HWND_BOTTOM, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Above the desktop while Show Desktop has it in front. Windows does not let a background process put a window above
    /// the foreground window (HWND_TOP lands it under the desktop), so the widget is made topmost until an app is in front
    /// again and <see cref="SendToBottom"/> runs.
    /// </summary>
    public void RaiseAboveDesktop()
    {
        Raised = true;
        Win32.SetWindowPos(Handle, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>True when <paramref name="other"/> is above this window in the z-order (it covers us where they overlap).</summary>
    public bool IsBelow(IntPtr other)
    {
        if (other == IntPtr.Zero) return false;
        for (IntPtr h = Win32.GetWindow(Handle, GW_HWNDPREV); h != IntPtr.Zero; h = Win32.GetWindow(h, GW_HWNDPREV))
            if (h == other) return true;
        return false;
    }

    // ---------- drag to move ----------
    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1) return;
        Win32.GetCursorPos(out _pressCursor);
        Win32.GetWindowRect(Handle, out _pressRect);
        _down = true;
        _dragging = false;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_down) return;
        Win32.GetCursorPos(out var p);
        int dx = p.X - _pressCursor.X, dy = p.Y - _pressCursor.Y;
        if (!_dragging && Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold) return;
        _dragging = true;
        WidgetHost.Instance.DragTo(this, _pressRect.Left + dx, _pressRect.Top + dy, p);
    }

    private void EndDrag()
    {
        bool moved = _dragging;
        _down = false;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (moved) WidgetHost.Instance.Drop(this);
        else Body.OnClick();
    }

    // ---------- menu ----------
    private void OnMenu(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        string id = Placement.Id;
        string size = WidgetLayout.NormalizeSize(Placement.Size);
        var menu = new GlassMenu(new[]
        {
            new GlassMenu.Entry("Small", Action: () => WidgetHost.Instance.Resize(id, "Small"), Checked: size == "Small"),
            new GlassMenu.Entry("Medium", Action: () => WidgetHost.Instance.Resize(id, "Medium"), Checked: size == "Medium"),
            null,
            new GlassMenu.Entry(WidgetHost.EditWidgetsText, Action: () => App.Instance.ShowSettings("Desktop")),
            null,
            new GlassMenu.Entry("Remove", Action: () => WidgetHost.Instance.Remove(id)),
        });
        Win32.GetCursorPos(out var p);
        menu.ShowAt(p.X, p.Y);
    }
}
