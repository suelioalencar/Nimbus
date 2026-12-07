using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nimbus.Shell;

/// <summary>
/// The desktop wallpaper, blurred, as a small picture the size of a monitor. Windows can only shape its own blur like a window with
/// small rounded corners, so a surface with rounder corners (the notification banner) shows the part of this picture that is behind it,
/// under a tint, which looks like the frosted sidebar of Finder over the desktop. Windows that sit behind it do not show through
/// (only the wallpaper does).
/// </summary>
internal static class WallpaperBlur
{
    private const int Shrink = 8;        // the picture is 1/8 of the monitor's size: blurring it is cheap and the blur is wide
    private const int BlurRadius = 3;    // pixels of the small picture (about 24 px of the real screen), applied three times
    private static readonly Dictionary<(int W, int H), (string Key, ImageSource Image)> Cache = new();
    private static DateTime _checked = DateTime.MinValue;

    /// <summary>The blurred wallpaper for a monitor of this size in pixels, or null when the wallpaper can't be read.</summary>
    public static ImageSource ForMonitor(int widthPx, int heightPx)
    {
        // The wallpaper rarely changes: look at its file every couple of seconds at most, not at every frame of the Dock.
        bool recheck = (DateTime.UtcNow - _checked).TotalSeconds > 2;
        if (!recheck && Cache.TryGetValue((widthPx, heightPx), out var hit)) return hit.Image;
        _checked = DateTime.UtcNow;

        string key = KeyOfWallpaper();
        if (Cache.TryGetValue((widthPx, heightPx), out var cached) && cached.Key == key) return cached.Image;
        var image = Build(widthPx, heightPx);
        Cache[(widthPx, heightPx)] = (key, image);
        return image;
    }

    private static string KeyOfWallpaper()
    {
        try
        {
            string path = DesktopWallpaper.CurrentPath() ?? "";
            string style = (Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallpaperStyle", "") as string) ?? "";
            long stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
            return path + "|" + stamp + "|" + style;
        }
        catch { return ""; }
    }

    private static ImageSource Build(int widthPx, int heightPx)
    {
        try
        {
            if (DesktopWallpaper.Load(480) is not BitmapSource src) return null;
            int tw = Math.Max(16, widthPx / Shrink), th = Math.Max(9, heightPx / Shrink);

            string style = (Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallpaperStyle", "10") as string) ?? "10";
            double iw = src.PixelWidth, ih = src.PixelHeight;
            Rect target;
            if (style == "2") target = new Rect(0, 0, tw, th);   // stretch
            else
            {
                double scale = style == "6" ? Math.Min(tw / iw, th / ih) : Math.Max(tw / iw, th / ih);   // fit : fill (and the rest)
                target = new Rect((tw - iw * scale) / 2, (th - ih * scale) / 2, iw * scale, ih * scale);
            }

            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, tw, th));
                dc.DrawImage(src, target);
            }
            var rtb = new RenderTargetBitmap(tw, th, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            var px = new byte[tw * th * 4];
            rtb.CopyPixels(px, tw * 4, 0);

            for (int pass = 0; pass < 3; pass++) { BoxBlur(px, tw, th, BlurRadius, horizontal: true); BoxBlur(px, tw, th, BlurRadius, horizontal: false); }

            var blurred = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Pbgra32, null, px, tw * 4);
            blurred.Freeze();
            return blurred;
        }
        catch { return null; }
    }

    /// <summary>One box blur along rows or columns, the picture's edge repeated outwards.</summary>
    private static void BoxBlur(byte[] px, int w, int h, int r, bool horizontal)
    {
        int length = horizontal ? w : h, lines = horizontal ? h : w;
        int step = horizontal ? 4 : w * 4, lineStep = horizontal ? w * 4 : 4;
        var copy = new int[length];
        for (int line = 0; line < lines; line++)
        {
            int start = line * lineStep;
            for (int c = 0; c < 3; c++)
            {
                for (int i = 0; i < length; i++) copy[i] = px[start + i * step + c];
                int sum = 0;
                for (int k = -r; k <= r; k++) sum += copy[Math.Clamp(k, 0, length - 1)];
                for (int i = 0; i < length; i++)
                {
                    px[start + i * step + c] = (byte)(sum / (2 * r + 1));
                    sum += copy[Math.Min(i + r + 1, length - 1)] - copy[Math.Max(i - r, 0)];
                }
            }
        }
    }
}
