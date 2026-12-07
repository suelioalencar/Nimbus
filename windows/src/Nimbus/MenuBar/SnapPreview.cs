using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Nimbus.Native;

namespace Nimbus.MenuBar;

/// <summary>
/// The sheet of glass that shows where a window will land when you let go of it at the edge of the screen. Windows only draws
/// acrylic for the window you are using, and this one never is, so the glass is made here: a snapshot of what is behind it,
/// blurred, with a faint white veil.
/// </summary>
internal sealed class SnapPreview : Window
{
    private const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private const double Radius = 10;

    private readonly Image _snapshot = new() { Stretch = Stretch.Fill, Margin = new Thickness(-60), Effect = new BlurEffect { Radius = 38, KernelType = KernelType.Gaussian } };
    private readonly Grid _inner = new();
    private System.Drawing.Rectangle _last;

    public SnapPreview()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Width = Height = 10;

        _inner.Children.Add(_snapshot);
        _inner.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x2A, 0xF7, 0xF7, 0xF9)) });   // the Terminal's light-mode frosting
        _inner.SizeChanged += (_, e) => _inner.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), Radius, Radius);

        var root = new Grid();
        root.Children.Add(_inner);
        Content = root;
    }

    /// <summary>Shows the glass over a rectangle in screen pixels.</summary>
    public void ShowAt(System.Drawing.Rectangle r)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        Win32.AddExStyle(handle, WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

        if (r != _last)
        {
            if (IsVisible) base.Hide();   // so the snapshot does not contain the preview itself
            Capture(r);
            _last = r;
        }
        if (!IsVisible) Show();
        Win32.SetWindowPos(handle, Win32.HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }

    /// <summary>Hides it; the next showing takes a fresh snapshot.</summary>
    public new void Hide()
    {
        base.Hide();
        _last = default;
    }

    private void Capture(System.Drawing.Rectangle r)
    {
        try
        {
            using var bmp = new System.Drawing.Bitmap(r.Width, r.Height);
            using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left, r.Top, 0, 0, bmp.Size);
            IntPtr hbitmap = bmp.GetHbitmap();
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(hbitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                _snapshot.Source = source;
            }
            finally { Win32.DeleteObject(hbitmap); }
        }
        catch { _snapshot.Source = null; }
    }
}
