using System.Windows;
using System.Windows.Input;
using PearUI.Native;
using PearUI.Shell;

namespace PearUI.MenuBar;

/// <summary>A frosted popup that drops down from a menu bar item and closes when it loses focus or on Esc.</summary>
public abstract class BarPopup : OverlayWindow
{
    private bool _closing;

    public event Action PopupClosed;

    private int _winX, _winY;
    private bool _placed;

    /// <summary>The height (DIPs) between the popup's top edge and the bottom of the work area, less a margin. Valid once the popup has been placed.</summary>
    protected double AvailableHeight { get; private set; } = double.PositiveInfinity;

    /// <summary>A popup whose content can be taller than the screen turns this on: it is measured against <see cref="AvailableHeight"/> (so a ScrollViewer inside it scrolls).</summary>
    protected bool ConstrainHeight { get; set; }

    protected BarPopup(double width) : this(width, SurfaceKind.Popup) { }

    protected BarPopup(double width, SurfaceKind kind) : base(kind, noActivate: false)
    {
        FallbackCornerRadius = 12;
        SizeToContent = SizeToContent.Manual;
        Width = width;
        Deactivated += (_, _) => CloseMenu();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { CloseMenu(); e.Handled = true; } };
    }

    /// <summary>
    /// Opens with the top-left corner at a screen point (device pixels), clamped to the screen. With <paramref name="centered"/> the
    /// point is the middle of the popup's top edge instead (the calendar under a clock in the middle of the bar).
    /// </summary>
    public void ShowAt(int x, int y, bool centered = false)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle(); // glass + corners
        double s = Win32.GetScaleForWindow(handle);

        if (Content is UIElement root)
        {
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(x, y)).WorkingArea;
            AvailableHeight = Math.Max(120, (screen.Bottom - y) / s - 12);
            root.Measure(new Size(Width, ConstrainHeight ? AvailableHeight : double.PositiveInfinity));
            Height = Math.Ceiling(root.DesiredSize.Height);
            int w = (int)Math.Ceiling(Width * s), h = (int)Math.Ceiling(Height * s);
            if (centered) x -= w / 2;
            if (x + w > screen.Right) x = screen.Right - w - 8;
            if (y + h > screen.Bottom) y = Math.Max(screen.Top, screen.Bottom - h - 4);
            if (x < screen.Left) x = screen.Left;
        }
        _winX = x; _winY = y; _placed = true;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = x / s; Top = y / s;
        Win32.SetWindowPos(handle, Win32.HWND_TOPMOST, x, y, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        Show();
        Win32.SetWindowPos(handle, Win32.HWND_TOPMOST, x, y, 0, 0, Win32.SWP_NOSIZE);
        Win32.ActivateWindow(handle);
        OnShown();
    }

    protected virtual void OnShown() { }

    /// <summary>
    /// The content changed (a notification came or went, a group opened): measures it again and gives the window the height it now needs,
    /// up to the work area, keeping the top edge where it is.
    /// </summary>
    protected void Resize()
    {
        if (!_placed || _closing || Content is not UIElement root) return;
        var handle = Handle;
        if (handle == IntPtr.Zero) return;
        double s = Win32.GetScaleForWindow(handle);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(_winX, _winY)).WorkingArea;
        AvailableHeight = Math.Max(120, (screen.Bottom - _winY) / s - 12);
        root.Measure(new Size(Width, ConstrainHeight ? AvailableHeight : double.PositiveInfinity));
        double h = Math.Ceiling(root.DesiredSize.Height);
        if (Math.Abs(h - Height) < 0.5) return;
        Height = h;
        int y = _winY;
        int hpx = (int)Math.Ceiling(h * s);
        if (y + hpx > screen.Bottom) y = Math.Max(screen.Top, screen.Bottom - hpx - 4);
        Win32.SetWindowPos(handle, Win32.HWND_TOPMOST, _winX, y, (int)Math.Ceiling(Width * s), hpx, Win32.SWP_NOACTIVATE);
    }

    public void CloseMenu()
    {
        if (_closing) return;
        _closing = true;
        PopupClosed?.Invoke();
        Close();
    }
}
