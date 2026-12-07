using System.Windows;
using System.Windows.Media;

namespace Nimbus.AllApps;

/// <summary>Dock icon for Mission Control: a graphite tile with three overlapping window outlines, a wide one above two small ones.</summary>
public static class MissionControlIcon
{
    private static ImageSource _cached;

    public static ImageSource Create()
    {
        if (_cached != null) return _cached;
        var g = new DrawingGroup();

        var tile = new LinearGradientBrush(Color.FromRgb(0x4B, 0x4E, 0x57), Color.FromRgb(0x2A, 0x2C, 0x33), 90);
        g.Children.Add(new GeometryDrawing(tile, new Pen(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)), 1.5),
            new RectangleGeometry(new Rect(5, 5, 118, 118), 28, 28)));

        // One wide window on top, two smaller ones below it.
        void Window(Rect r, byte alpha)
        {
            var fill = new SolidColorBrush(Color.FromArgb(alpha, 0xF2, 0xF3, 0xF5));
            g.Children.Add(new GeometryDrawing(fill, null, new RectangleGeometry(r, 7, 7)));
            var bar = new SolidColorBrush(Color.FromArgb(0x66, 0x2A, 0x2C, 0x33));
            g.Children.Add(new GeometryDrawing(bar, null, new RectangleGeometry(new Rect(r.X, r.Y, r.Width, 7), 3, 3)));
        }
        Window(new Rect(26, 26, 76, 40), 0xF2);
        Window(new Rect(26, 74, 34, 28), 0xC8);
        Window(new Rect(68, 74, 34, 28), 0xC8);

        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 128, 128))));
        var img = new DrawingImage(g);
        img.Freeze();
        return _cached = img;
    }
}
