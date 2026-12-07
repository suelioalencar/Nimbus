using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Win32;
using PearUI.Native;
using PearUI.Shell;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PearUI.OpenPixel;

// ============================================================================
// 1. RadialFileConverter & FileConversionService
// ============================================================================

public static class RadialFileConverter
{
    private static RadialConverterWindow _active;

    public static void ShowForExplorerOrPicker()
    {
        string selected = TryGetActiveExplorerFile();
        if (string.IsNullOrEmpty(selected))
        {
            var dlg = new OpenFileDialog
            {
                Title = "OpenPixel Radial Converter — Select a file",
                Filter = "All files (*.*)|*.*",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() != true || string.IsNullOrEmpty(dlg.FileName))
                return;
            selected = dlg.FileName;
        }

        if (_active != null && _active.IsLoaded)
        {
            try { _active.Close(); } catch { }
        }

        _active = new RadialConverterWindow(selected);
        _active.Closed += (_, _) => _active = null;
        _active.Show();
        _active.Activate();
        _active.Focus();
    }

    private static string TryGetActiveExplorerFile()
    {
        try
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return null;
            string cls = Win32.GetClass(fg);

            if (cls == "CabinetWClass")
            {
                var items = QuickLook.ExplorerSelection(fg);
                foreach (string item in items)
                {
                    if (File.Exists(item)) return item;
                }
            }
            else if (cls is "Progman" or "WorkerW")
            {
                var el = AutomationElement.FocusedElement;
                var type = el?.Current.ControlType;
                if (type == ControlType.ListItem || type == ControlType.DataItem)
                {
                    string found = QuickLook.FindOnDesktop(el.Current.Name);
                    if (!string.IsNullOrEmpty(found) && File.Exists(found))
                        return found;
                }
            }
        }
        catch { }
        return null;
    }
}

public sealed record ConversionAction(string Label, string Subtitle, Func<string, Task<string>> ExecuteAsync);

public static class FileConversionService
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".ico",
    };

    private static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".mp3", ".wav", ".flac", ".m4a",
    };

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".m4a",
    };

    public static List<ConversionAction> GetActionsForFile(string filePath)
    {
        var actions = new List<ConversionAction>();
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return actions;

        string ext = System.IO.Path.GetExtension(filePath).ToLowerInvariant();

        // Images
        if (ImageExts.Contains(ext))
        {
            if (ext != ".png") actions.Add(new("PNG", "Image", p => ConvertImageAsync(p, ".png")));
            if (ext is not (".jpg" or ".jpeg")) actions.Add(new("JPG", "Image", p => ConvertImageAsync(p, ".jpg")));
            if (ext != ".bmp") actions.Add(new("BMP", "Bitmap", p => ConvertImageAsync(p, ".bmp")));
            if (ext != ".ico") actions.Add(new("ICO", "Icon", p => ConvertImageAsync(p, ".ico")));
        }
        // PDF
        else if (ext == ".pdf")
        {
            actions.Add(new("PDF → PNG", "Pages", p => RenderPdfPagesAsync(p, ".png")));
            actions.Add(new("PDF → JPG", "Pages", p => RenderPdfPagesAsync(p, ".jpg")));
        }
        // Data / Text
        else if (ext == ".json")
        {
            actions.Add(new("JSON Pretty", "Format", FormatJsonPrettyAsync));
            actions.Add(new("JSON Minify", "Compact", FormatJsonMinifyAsync));
            actions.Add(new("Copy Text", "Clipboard", CopyFileTextAsync));
        }
        else if (ext == ".csv")
        {
            actions.Add(new("CSV → TSV", "Table", p => ConvertDelimitedAsync(p, ',', '\t', ".tsv")));
            actions.Add(new("Copy Text", "Clipboard", CopyFileTextAsync));
        }
        else if (ext == ".tsv")
        {
            actions.Add(new("TSV → CSV", "Table", p => ConvertDelimitedAsync(p, '\t', ',', ".csv")));
            actions.Add(new("Copy Text", "Clipboard", CopyFileTextAsync));
        }
        else if (ext == ".md")
        {
            actions.Add(new("MD → HTML", "Web", ConvertMarkdownToHtmlAsync));
            actions.Add(new("Copy Text", "Clipboard", CopyFileTextAsync));
        }
        else if (ext is ".txt" or ".xml")
        {
            if (ext == ".xml")
                actions.Add(new("XML Pretty", "Format", FormatXmlPrettyAsync));
            actions.Add(new("Copy Text", "Clipboard", CopyFileTextAsync));
        }
        // Archives
        else if (ext == ".zip")
        {
            actions.Add(new("Extract Here", "Unzip", ExtractZipAsync));
        }

        // Video / Audio via ffmpeg if installed on PATH
        if (MediaExts.Contains(ext) && FindFfmpegPath() is string ffmpeg)
        {
            bool isAudio = AudioExts.Contains(ext);
            if (!isAudio && ext != ".mp4") actions.Add(new("MP4", "Video", p => RunFfmpegAsync(ffmpeg, p, ".mp4", "-c:v libx264 -c:a aac")));
            if (ext != ".mp3") actions.Add(new("MP3", "Audio", p => RunFfmpegAsync(ffmpeg, p, ".mp3", "-vn -c:a libmp3lame -q:a 2")));
            if (ext != ".wav") actions.Add(new("WAV", "Audio", p => RunFfmpegAsync(ffmpeg, p, ".wav", "-vn -c:a pcm_s16le")));
            if (!isAudio) actions.Add(new("GIF", "Clip", p => RunFfmpegAsync(ffmpeg, p, ".gif", "-vf fps=12,scale=480:-1:flags=lanczos")));
        }

        // Any file can be compressed to ZIP (unless already .zip)
        if (ext != ".zip")
            actions.Add(new("ZIP", "Compress", CompressToZipAsync));

        return actions;
    }

    private static string BuildOutputPath(string sourcePath, string suffix, string newExt)
    {
        string dir = System.IO.Path.GetDirectoryName(sourcePath) ?? Environment.CurrentDirectory;
        string name = System.IO.Path.GetFileNameWithoutExtension(sourcePath);
        string candidate = System.IO.Path.Combine(dir, $"{name}{suffix}{newExt}");
        if (string.Equals(candidate, sourcePath, StringComparison.OrdinalIgnoreCase))
            candidate = System.IO.Path.Combine(dir, $"{name}{suffix}_out{newExt}");
        return candidate;
    }

    private static async Task<string> ConvertImageAsync(string path, string targetExt)
    {
        BitmapSource src = await LoadBitmapSourceAsync(path);
        string outPath = BuildOutputPath(path, "_converted", targetExt);

        await Task.Run(() =>
        {
            if (targetExt == ".ico")
            {
                WriteIcoFromBitmap(src, outPath);
                return;
            }

            BitmapEncoder encoder = targetExt switch
            {
                ".png" => new PngBitmapEncoder(),
                ".jpg" => new JpegBitmapEncoder { QualityLevel = 92 },
                ".bmp" => new BmpBitmapEncoder(),
                _ => throw new NotSupportedException($"Unsupported format {targetExt}"),
            };

            BitmapSource frameSrc = targetExt is ".jpg" or ".bmp" ? FlattenAlphaToWhite(src) : src;
            encoder.Frames.Add(BitmapFrame.Create(frameSrc));
            using var fs = File.Create(outPath);
            encoder.Save(fs);
        });

        return $"Saved {System.IO.Path.GetFileName(outPath)}!";
    }

    private static async Task<BitmapSource> LoadBitmapSourceAsync(string path)
    {
        try
        {
            return await Task.Run(() =>
            {
                using var fs = File.OpenRead(path);
                var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                frame.Freeze();
                return (BitmapSource)frame;
            });
        }
        catch
        {
            // Fallback to WinRT WIC (handles WebP/HEIC codecs cleanly)
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var wic = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            using var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var enc = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ms);
            var pixelData = await wic.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                new Windows.Graphics.Imaging.BitmapTransform(),
                Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
            enc.SetPixelData(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                wic.PixelWidth,
                wic.PixelHeight,
                96,
                96,
                pixelData.DetachPixelData());
            await enc.FlushAsync();
            ms.Seek(0);

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(ms);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
    }

    private static BitmapSource FlattenAlphaToWhite(BitmapSource src)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, src.PixelWidth, src.PixelHeight));
            dc.DrawImage(src, new Rect(0, 0, src.PixelWidth, src.PixelHeight));
        }
        var rtb = new RenderTargetBitmap(src.PixelWidth, src.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void WriteIcoFromBitmap(BitmapSource src, string outPath)
    {
        int maxDim = Math.Max(src.PixelWidth, src.PixelHeight);
        BitmapSource resized = src;
        if (maxDim > 256)
        {
            double s = 256.0 / maxDim;
            resized = new TransformedBitmap(src, new ScaleTransform(s, s));
        }

        byte[] pngBytes;
        using (var ms = new MemoryStream())
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(resized));
            png.Save(ms);
            pngBytes = ms.ToArray();
        }

        byte w = resized.PixelWidth >= 256 ? (byte)0 : (byte)resized.PixelWidth;
        byte h = resized.PixelHeight >= 256 ? (byte)0 : (byte)resized.PixelHeight;

        using var fs = File.Create(outPath);
        using var bw = new BinaryWriter(fs);
        bw.Write((ushort)0);            // reserved
        bw.Write((ushort)1);            // type: icon
        bw.Write((ushort)1);            // image count
        bw.Write(w);                    // width
        bw.Write(h);                    // height
        bw.Write((byte)0);              // color palette
        bw.Write((byte)0);              // reserved
        bw.Write((ushort)1);            // color planes
        bw.Write((ushort)32);           // bits per pixel
        bw.Write((uint)pngBytes.Length);// bytes in resource
        bw.Write((uint)22);             // offset (6 + 16)
        bw.Write(pngBytes);
    }

    private static async Task<string> RenderPdfPagesAsync(string path, string targetExt)
    {
        string dir = System.IO.Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        string outDir = System.IO.Path.Combine(dir, $"{name}_pages");
        Directory.CreateDirectory(outDir);

        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        var doc = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
        if (doc.IsPasswordProtected)
            throw new InvalidOperationException("PDF is password protected.");

        uint count = doc.PageCount;
        for (uint i = 0; i < count; i++)
        {
            using var page = doc.GetPage(i);
            var options = new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = 1600 };
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, options);
            stream.Seek(0);

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(stream);
            bmp.EndInit();
            bmp.Freeze();

            string pageFile = System.IO.Path.Combine(outDir, $"page_{i + 1:D3}{targetExt}");
            BitmapEncoder enc = targetExt == ".jpg"
                ? new JpegBitmapEncoder { QualityLevel = 92 }
                : new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(pageFile);
            enc.Save(fs);
        }

        return $"Saved {count} page{(count == 1 ? "" : "s")} in {name}_pages\\!";
    }

    private static async Task<string> FormatJsonPrettyAsync(string path)
    {
        string raw = await File.ReadAllTextAsync(path);
        using var doc = JsonDocument.Parse(raw);
        string outText = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
        string outPath = BuildOutputPath(path, "_pretty", ".json");
        await File.WriteAllTextAsync(outPath, outText, Encoding.UTF8);
        return $"Saved {System.IO.Path.GetFileName(outPath)}!";
    }

    private static async Task<string> FormatJsonMinifyAsync(string path)
    {
        string raw = await File.ReadAllTextAsync(path);
        using var doc = JsonDocument.Parse(raw);
        string outText = JsonSerializer.Serialize(doc.RootElement);
        string outPath = BuildOutputPath(path, "_min", ".json");
        await File.WriteAllTextAsync(outPath, outText, Encoding.UTF8);
        return $"Saved {System.IO.Path.GetFileName(outPath)}!";
    }

    private static async Task<string> FormatXmlPrettyAsync(string path)
    {
        string raw = await File.ReadAllTextAsync(path);
        var xdoc = XDocument.Parse(raw);
        string outPath = BuildOutputPath(path, "_pretty", ".xml");
        await File.WriteAllTextAsync(outPath, xdoc.ToString(), Encoding.UTF8);
        return $"Saved {System.IO.Path.GetFileName(outPath)}!";
    }

    private static async Task<string> ConvertDelimitedAsync(string path, char srcSep, char dstSep, string dstExt)
    {
        string[] lines = await File.ReadAllLinesAsync(path);
        var sb = new StringBuilder();
        foreach (string line in lines)
        {
            var fields = ParseDelimitedLine(line, srcSep);
            for (int i = 0; i < fields.Count; i++)
            {
                if (i > 0) sb.Append(dstSep);
                string f = fields[i];
                if (dstSep == ',' && (f.Contains(',') || f.Contains('"') || f.Contains('\n')))
                    sb.Append('"').Append(f.Replace("\"", "\"\"")).Append('"');
                else if (dstSep == '\t')
                    sb.Append(f.Replace('\t', ' '));
                else
                    sb.Append(f);
            }
            sb.AppendLine();
        }
        string outPath = BuildOutputPath(path, "_converted", dstExt);
        await File.WriteAllTextAsync(outPath, sb.ToString(), Encoding.UTF8);
        return $"Saved {System.IO.Path.GetFileName(outPath)}!";
    }

    private static List<string> ParseDelimitedLine(string line, char sep)
    {
        var result = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else cur.Append(c);
            }
            else
            {
                if (c == '"') inQuotes = true;
                else if (c == sep) { result.Add(cur.ToString()); cur.Clear(); }
                else cur.Append(c);
            }
        }
        result.Add(cur.ToString());
        return result;
    }

    private static async Task<string> ConvertMarkdownToHtmlAsync(string path)
    {
        string md = await File.ReadAllTextAsync(path);
        string body = MarkdownToHtmlBody(md);
        string title = System.Net.WebUtility.HtmlEncode(System.IO.Path.GetFileNameWithoutExtension(path));
        string html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8" />
            <title>{{title}}</title>
            <style>
            body { font-family: -apple-system, Segoe UI, sans-serif; max-width: 780px; margin: 40px auto; padding: 0 20px; line-height: 1.65; color: #1d1d1f; }
            pre, code { font-family: Cascadia Mono, Consolas, monospace; background: #f3f4f6; border-radius: 6px; }
            pre { padding: 14px; overflow-x: auto; }
            code { padding: 2px 5px; }
            </style>
            </head>
            <body>
            {{body}}
            </body>
            </html>
            """;
        string outPath = BuildOutputPath(path, "_converted", ".html");
        await File.WriteAllTextAsync(outPath, html, Encoding.UTF8);
        return $"Saved {System.IO.Path.GetFileName(outPath)}!";
    }

    private static string MarkdownToHtmlBody(string md)
    {
        var sb = new StringBuilder();
        bool inCode = false;
        bool inList = false;

        foreach (string rawLine in md.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.TrimStart().StartsWith("```"))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.AppendLine(inCode ? "</code></pre>" : "<pre><code>");
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                sb.AppendLine(System.Net.WebUtility.HtmlEncode(rawLine));
                continue;
            }

            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                continue;
            }

            if (line.StartsWith("- ") || line.StartsWith("* "))
            {
                if (!inList) { sb.AppendLine("<ul>"); inList = true; }
                sb.Append("<li>").Append(InlineMd(line[2..])).AppendLine("</li>");
                continue;
            }

            if (inList) { sb.AppendLine("</ul>"); inList = false; }

            if (line.StartsWith("### ")) sb.Append("<h3>").Append(InlineMd(line[4..])).AppendLine("</h3>");
            else if (line.StartsWith("## ")) sb.Append("<h2>").Append(InlineMd(line[3..])).AppendLine("</h2>");
            else if (line.StartsWith("# ")) sb.Append("<h1>").Append(InlineMd(line[2..])).AppendLine("</h1>");
            else sb.Append("<p>").Append(InlineMd(line)).AppendLine("</p>");
        }

        if (inList) sb.AppendLine("</ul>");
        if (inCode) sb.AppendLine("</code></pre>");
        return sb.ToString();
    }

    private static string InlineMd(string text)
    {
        string s = System.Net.WebUtility.HtmlEncode(text);
        s = Regex.Replace(s, @"`([^`]+)`", "<code>$1</code>");
        s = Regex.Replace(s, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
        s = Regex.Replace(s, @"\*([^*]+)\*", "<em>$1</em>");
        s = Regex.Replace(s, @"\[([^\]]+)\]\(([^)]+)\)", "<a href=\"$2\">$1</a>");
        return s;
    }

    private static async Task<string> CopyFileTextAsync(string path)
    {
        string text = await File.ReadAllTextAsync(path);
        await Application.Current.Dispatcher.InvokeAsync(() => Clipboard.SetText(text));
        return "Copied to clipboard!";
    }

    private static async Task<string> ExtractZipAsync(string path)
    {
        string dir = System.IO.Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        string dest = System.IO.Path.Combine(dir, name);
        await Task.Run(() => ZipFile.ExtractToDirectory(path, dest, overwriteFiles: true));
        return $"Extracted to {name}\\!";
    }

    private static async Task<string> CompressToZipAsync(string path)
    {
        string dir = System.IO.Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        string zipPath = System.IO.Path.Combine(dir, $"{name}.zip");
        int n = 2;
        while (File.Exists(zipPath))
            zipPath = System.IO.Path.Combine(dir, $"{name}_{n++}.zip");

        await Task.Run(() =>
        {
            using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            archive.CreateEntryFromFile(path, System.IO.Path.GetFileName(path), CompressionLevel.Optimal);
        });
        return $"Saved {System.IO.Path.GetFileName(zipPath)}!";
    }

    private static string FindFfmpegPath()
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string full = System.IO.Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    private static async Task<string> RunFfmpegAsync(string ffmpeg, string path, string targetExt, string extraArgs)
    {
        string outPath = BuildOutputPath(path, "_converted", targetExt);
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-y -i \"{path}\" {extraArgs} \"{outPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException("ffmpeg conversion failed.");
        return $"Saved {System.IO.Path.GetFileName(outPath)}!";
    }
}

public sealed class RadialConverterWindow : Window
{
    private const double WheelSize = 360;
    private const double Center = WheelSize / 2;
    private const double InnerRadius = 60;
    private const double OuterRadius = 158;

    private readonly string _filePath;
    private readonly List<ConversionAction> _actions;
    private readonly TextBlock _centerTitle;
    private readonly TextBlock _centerSub;
    private bool _busy;

    public RadialConverterWindow(string filePath)
    {
        _filePath = filePath;
        _actions = FileConversionService.GetActionsForFile(filePath);
        if (_actions.Count > 8)
            _actions = _actions.Take(8).ToList();

        Title = "Radial Converter";
        Width = WheelSize;
        Height = WheelSize;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;

        PositionAtCursor();

        var root = new Grid { Width = WheelSize, Height = WheelSize };

        // Outer translucent acrylic-like disc
        var disc = new Ellipse
        {
            Width = 340,
            Height = 340,
            Fill = new SolidColorBrush(Color.FromArgb(0xE0, 0x16, 0x18, 0x22)),
            Stroke = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1,
            Effect = new DropShadowEffect
            {
                BlurRadius = 24,
                ShadowDepth = 6,
                Direction = 270,
                Opacity = 0.55,
                Color = Colors.Black,
            },
        };
        root.Children.Add(disc);

        // Radial wedges
        var wedgeCanvas = new Canvas { Width = WheelSize, Height = WheelSize };
        int count = _actions.Count;
        if (count > 0)
        {
            double stepDeg = 360.0 / count;
            double gapDeg = count == 1 ? 0 : Math.Min(4.0, stepDeg * 0.12);

            for (int i = 0; i < count; i++)
            {
                var action = _actions[i];
                double startDeg = -90.0 + i * stepDeg + gapDeg * 0.5;
                double endDeg = -90.0 + (i + 1) * stepDeg - gapDeg * 0.5;
                double midDeg = (startDeg + endDeg) * 0.5;

                var wedgeGroup = new Grid
                {
                    Width = WheelSize,
                    Height = WheelSize,
                    Cursor = Cursors.Hand,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1, 1),
                };

                var sectorPath = new System.Windows.Shapes.Path
                {
                    Data = BuildSectorGeometry(Center, Center, InnerRadius, OuterRadius, startDeg, endDeg),
                    Fill = new SolidColorBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF)),
                    Stroke = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)),
                    StrokeThickness = 1,
                };
                wedgeGroup.Children.Add(sectorPath);

                // Label positioned along the mid-angle
                double midRad = midDeg * Math.PI / 180.0;
                double labelR = (InnerRadius + OuterRadius) * 0.52;
                double lx = Center + labelR * Math.Cos(midRad);
                double ly = Center + labelR * Math.Sin(midRad);

                var labelStack = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                };
                labelStack.Children.Add(new TextBlock
                {
                    Text = action.Label,
                    FontSize = action.Label.Length > 8 ? 11 : 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    TextAlignment = TextAlignment.Center,
                });
                labelStack.Children.Add(new TextBlock
                {
                    Text = action.Subtitle,
                    FontSize = 9.5,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xA8, 0xFF, 0xFF, 0xFF)),
                    TextAlignment = TextAlignment.Center,
                });

                var labelHost = new Border
                {
                    Width = 84,
                    Height = 40,
                    IsHitTestVisible = false,
                    Child = labelStack,
                };
                Canvas.SetLeft(labelHost, lx - 42);
                Canvas.SetTop(labelHost, ly - 20);

                var scale = (ScaleTransform)wedgeGroup.RenderTransform;
                wedgeGroup.MouseEnter += (_, _) =>
                {
                    if (_busy) return;
                    sectorPath.Fill = new SolidColorBrush(Color.FromArgb(0xC8, 0x0A, 0x84, 0xFF));
                    sectorPath.Stroke = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
                    AnimateScale(scale, 1.045);
                };
                wedgeGroup.MouseLeave += (_, _) =>
                {
                    sectorPath.Fill = new SolidColorBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
                    sectorPath.Stroke = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
                    AnimateScale(scale, 1.0);
                };
                wedgeGroup.MouseLeftButtonUp += async (_, _) => await RunActionAsync(action);

                wedgeCanvas.Children.Add(wedgeGroup);
                wedgeCanvas.Children.Add(labelHost);
            }
        }
        root.Children.Add(wedgeCanvas);

        // Center file badge
        string extBadge = System.IO.Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrEmpty(extBadge)) extBadge = "FILE";
        string fileName = System.IO.Path.GetFileName(filePath);

        _centerTitle = new TextBlock
        {
            Text = extBadge,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _centerSub = new TextBlock
        {
            Text = fileName,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(0xBA, 0xFF, 0xFF, 0xFF)),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 28,
            Margin = new Thickness(8, 2, 8, 0),
        };

        var centerText = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        centerText.Children.Add(_centerTitle);
        centerText.Children.Add(_centerSub);

        var centerDisc = new Border
        {
            Width = 106,
            Height = 106,
            CornerRadius = new CornerRadius(53),
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x1D, 0x20, 0x2C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1.2),
            Child = centerText,
        };
        centerDisc.MouseRightButtonUp += (_, _) => { if (!_busy) Close(); };
        root.Children.Add(centerDisc);

        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_busy)
            {
                Close();
                e.Handled = true;
            }
        };
        Deactivated += (_, _) =>
        {
            if (!_busy)
            {
                try { Close(); } catch { }
            }
        };
        MouseRightButtonUp += (_, _) => { if (!_busy) Close(); };
    }

    private void PositionAtCursor()
    {
        Win32.GetCursorPos(out var pt);
        var screen = Forms.Screen.FromPoint(new Drawing.Point(pt.X, pt.Y));
        double scale = Win32.GetScaleForScreen(screen);
        var wa = screen.WorkingArea;

        double waL = wa.Left / scale;
        double waT = wa.Top / scale;
        double waR = wa.Right / scale;
        double waB = wa.Bottom / scale;

        double cx = pt.X / scale - WheelSize / 2;
        double cy = pt.Y / scale - WheelSize / 2;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Clamp(cx, waL + 8, Math.Max(waL + 8, waR - WheelSize - 8));
        Top = Math.Clamp(cy, waT + 8, Math.Max(waT + 8, waB - WheelSize - 8));
    }

    private async Task RunActionAsync(ConversionAction action)
    {
        if (_busy) return;
        _busy = true;
        _centerTitle.Text = "…";
        _centerSub.Text = "Converting…";

        try
        {
            string msg = await action.ExecuteAsync(_filePath);
            _centerTitle.Text = "✓";
            _centerSub.Text = msg;
        }
        catch (Exception ex)
        {
            _centerTitle.Text = "!";
            _centerSub.Text = ex.Message;
        }

        await Task.Delay(1100);
        try { Close(); } catch { }
    }

    private static void AnimateScale(ScaleTransform st, double target)
    {
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private static StreamGeometry BuildSectorGeometry(double cx, double cy, double rIn, double rOut, double startDeg, double endDeg)
    {
        double a0 = startDeg * Math.PI / 180.0;
        double a1 = endDeg * Math.PI / 180.0;
        bool largeArc = (endDeg - startDeg) > 180.0;

        var pOutStart = new Point(cx + rOut * Math.Cos(a0), cy + rOut * Math.Sin(a0));
        var pOutEnd = new Point(cx + rOut * Math.Cos(a1), cy + rOut * Math.Sin(a1));
        var pInEnd = new Point(cx + rIn * Math.Cos(a1), cy + rIn * Math.Sin(a1));
        var pInStart = new Point(cx + rIn * Math.Cos(a0), cy + rIn * Math.Sin(a0));

        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(pOutStart, true, true);
            ctx.ArcTo(pOutEnd, new Size(rOut, rOut), 0, largeArc, SweepDirection.Clockwise, true, false);
            ctx.LineTo(pInEnd, true, false);
            ctx.ArcTo(pInStart, new Size(rIn, rIn), 0, largeArc, SweepDirection.Counterclockwise, true, false);
        }
        g.Freeze();
        return g;
    }
}

// ============================================================================
// 2. ColorPickerOverlay
// ============================================================================

public static class ColorPickerOverlay
{
    private static ColorPickerWindow _active;

    public static void Pick()
    {
        if (_active != null && _active.IsLoaded)
        {
            _active.Activate();
            return;
        }

        _active = new ColorPickerWindow();
        _active.Closed += (_, _) => _active = null;
        _active.Show();
        _active.Activate();
        _active.Focus();
    }

    private sealed class ColorPickerWindow : Window
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern uint GetPixel(IntPtr hdc, int x, int y);

        private readonly Canvas _canvas = new();
        private readonly Border _loupeCard;
        private readonly Image _zoomImage;
        private readonly Border _swatch;
        private readonly TextBlock _hexLabel;
        private readonly TextBlock _rgbLabel;
        private readonly DispatcherTimer _sampleTimer;

        private string _currentHex = "#000000";

        public ColorPickerWindow()
        {
            Title = "Color Picker";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            Topmost = true;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;

            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;

            _zoomImage = new Image
            {
                Width = 105,
                Height = 105,
                Stretch = Stretch.Fill,
            };
            RenderOptions.SetBitmapScalingMode(_zoomImage, BitmapScalingMode.NearestNeighbor);

            var reticle = new Border
            {
                Width = 9,
                Height = 9,
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Effect = new DropShadowEffect { BlurRadius = 2, ShadowDepth = 0, Color = Colors.Black, Opacity = 0.9 },
            };

            var zoomFrame = new Border
            {
                Width = 105,
                Height = 105,
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Child = new Grid { Children = { _zoomImage, reticle } },
            };

            _swatch = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(6),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _hexLabel = new TextBlock
            {
                Text = "#000000",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
            };
            _rgbLabel = new TextBlock
            {
                Text = "rgb(0, 0, 0)",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
            };

            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textCol.Children.Add(_hexLabel);
            textCol.Children.Add(_rgbLabel);

            var infoRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 0),
            };
            infoRow.Children.Add(_swatch);
            infoRow.Children.Add(textCol);

            var hint = new TextBlock
            {
                Text = "Click copy · Esc cancel",
                FontSize = 9.5,
                Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
            };

            var loupeStack = new StackPanel();
            loupeStack.Children.Add(zoomFrame);
            loupeStack.Children.Add(infoRow);
            loupeStack.Children.Add(hint);

            _loupeCard = new Border
            {
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(10),
                Background = new SolidColorBrush(Color.FromArgb(0xEC, 0x16, 0x18, 0x20)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                Child = loupeStack,
                Effect = new DropShadowEffect
                {
                    BlurRadius = 18,
                    ShadowDepth = 4,
                    Direction = 270,
                    Opacity = 0.55,
                    Color = Colors.Black,
                },
            };
            _canvas.Children.Add(_loupeCard);
            Content = _canvas;

            MouseLeftButtonDown += (_, _) =>
            {
                try { Clipboard.SetText(_currentHex); } catch { }
                Close();
            };
            MouseRightButtonDown += (_, _) => Close();
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
            };

            _sampleTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(20),
            };
            _sampleTimer.Tick += (_, _) => UpdateSample();
            Loaded += (_, _) =>
            {
                UpdateSample();
                _sampleTimer.Start();
            };
            Closed += (_, _) => _sampleTimer.Stop();
        }

        private void UpdateSample()
        {
            if (!Win32.GetCursorPos(out var pt)) return;

            var screen = Forms.Screen.FromPoint(new Drawing.Point(pt.X, pt.Y));
            double scale = Win32.GetScaleForScreen(screen);

            // Position loupe relative to virtual screen window origin
            double curDipX = pt.X / scale - Left;
            double curDipY = pt.Y / scale - Top;
            double cardW = _loupeCard.ActualWidth > 0 ? _loupeCard.ActualWidth : 132;
            double cardH = _loupeCard.ActualHeight > 0 ? _loupeCard.ActualHeight : 178;

            double screenRightDip = screen.Bounds.Right / scale - Left;
            double screenBottomDip = screen.Bounds.Bottom / scale - Top;

            double lx = curDipX + 24;
            double ly = curDipY + 24;
            if (lx + cardW > screenRightDip - 8) lx = curDipX - cardW - 18;
            if (ly + cardH > screenBottomDip - 8) ly = curDipY - cardH - 18;

            Canvas.SetLeft(_loupeCard, lx);
            Canvas.SetTop(_loupeCard, ly);

            // Capture 15x15 physical pixel patch around cursor
            byte r = 0, g = 0, b = 0;
            bool gotBitmap = false;
            try
            {
                using var bmp = new Drawing.Bitmap(15, 15, Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var gfx = Drawing.Graphics.FromImage(bmp))
                {
                    gfx.CopyFromScreen(pt.X - 7, pt.Y - 7, 0, 0, new Drawing.Size(15, 15));
                }

                var px = bmp.GetPixel(7, 7);
                r = px.R;
                g = px.G;
                b = px.B;

                IntPtr hBmp = bmp.GetHbitmap();
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(
                        hBmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    _zoomImage.Source = src;
                    gotBitmap = true;
                }
                finally
                {
                    Win32.DeleteObject(hBmp);
                }
            }
            catch { }

            if (!gotBitmap)
            {
                IntPtr hdc = GetDC(IntPtr.Zero);
                if (hdc != IntPtr.Zero)
                {
                    try
                    {
                        uint cr = GetPixel(hdc, pt.X, pt.Y);
                        r = (byte)(cr & 0xFF);
                        g = (byte)((cr >> 8) & 0xFF);
                        b = (byte)((cr >> 16) & 0xFF);
                    }
                    finally { ReleaseDC(IntPtr.Zero, hdc); }
                }
            }

            _currentHex = $"#{r:X2}{g:X2}{b:X2}";
            _hexLabel.Text = _currentHex;
            _rgbLabel.Text = $"rgb({r}, {g}, {b})";
            _swatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        }
    }
}

// ============================================================================
// 3. WallpaperPickerWindow
// ============================================================================

public sealed class WallpaperPickerWindow : OverlayWindow
{
    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp",
    };

    private static WallpaperPickerWindow _instance;

    public static void ShowOrFocus()
    {
        if (_instance != null && _instance.IsLoaded)
        {
            _instance.Activate();
            _instance.Focus();
            return;
        }

        _instance = new WallpaperPickerWindow();
        _instance.Closed += (_, _) => _instance = null;
        _instance.Show();
        _instance.Activate();
        _instance.Focus();
    }

    private sealed class ThumbTile
    {
        public string Path;
        public Border Card;
        public Image Image;
    }

    private readonly List<ThumbTile> _tiles = new();
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _statusText;
    private readonly CancellationTokenSource _cts = new();
    private int _selectedIndex = -1;

    public WallpaperPickerWindow() : base(SurfaceKind.Popup, noActivate: false)
    {
        Title = "Wallpaper Picker";
        Width = 960;
        Height = 240;
        FallbackCornerRadius = 18;
        Focusable = true;

        var header = new Grid { Margin = new Thickness(18, 12, 18, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = "Wallpapers",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        _statusText = new TextBlock
        {
            Text = "Scanning folders…",
            FontSize = 12,
            Margin = new Thickness(12, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
        titleStack.Children.Add(titleBlock);
        titleStack.Children.Add(_statusText);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var randomBtn = MakeActionBtn("Random", isAccent: false);
        randomBtn.Click += (_, _) => ApplyRandom();

        var browseBtn = MakeActionBtn("Browse Folder…", isAccent: false);
        browseBtn.Click += (_, _) => BrowseFolder();

        var applyBtn = MakeActionBtn("Apply", isAccent: true);
        applyBtn.Click += (_, _) => ApplySelected();

        var closeBtn = MakeActionBtn("✕", isAccent: false);
        closeBtn.Padding = new Thickness(10, 5, 10, 6);
        closeBtn.Click += (_, _) => Close();

        actions.Children.Add(randomBtn);
        actions.Children.Add(browseBtn);
        actions.Children.Add(applyBtn);
        actions.Children.Add(closeBtn);

        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(actions, 1);
        header.Children.Add(titleStack);
        header.Children.Add(actions);

        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(14, 4, 14, 14),
            Content = _strip,
        };
        _scroll.PreviewMouseWheel += (_, e) =>
        {
            _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset - e.Delta * 0.85);
            e.Handled = true;
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(header, 0);
        Grid.SetRow(_scroll, 1);
        layout.Children.Add(header);
        layout.Children.Add(_scroll);

        Content = layout;

        PreviewKeyDown += OnKeyDown;
        Closed += (_, _) => _cts.Cancel();

        PositionNearBottom();
        _ = ScanAndLoadAsync(GetDefaultRoots());
    }

    private void PositionNearBottom()
    {
        Win32.GetCursorPos(out var pt);
        var screen = Forms.Screen.FromPoint(new Drawing.Point(pt.X, pt.Y));
        double scale = Win32.GetScaleForScreen(screen);
        var wa = screen.WorkingArea;

        double waW = wa.Width / scale;
        double actualW = Math.Min(Width, waW - 32);
        Width = actualW;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = wa.Left / scale + (waW - actualW) * 0.5;
        Top = wa.Bottom / scale - Height - 24;
    }

    private static IEnumerable<string> GetDefaultRoots()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        yield return @"C:\Windows\Web\Wallpaper";
        yield return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PearUI",
            "wallpapers");
    }

    private void BrowseFolder()
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Select a wallpaper folder",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK && Directory.Exists(dlg.SelectedPath))
        {
            _ = ScanAndLoadAsync(new[] { dlg.SelectedPath });
        }
    }

    private async Task ScanAndLoadAsync(IEnumerable<string> roots)
    {
        var token = _cts.Token;
        _statusText.Text = "Scanning…";

        var files = await Task.Run(() =>
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string root in roots)
            {
                if (token.IsCancellationRequested) break;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                CollectImages(root, 0, 3, found, seen, token);
                if (found.Count >= 60) break;
            }
            return found;
        }, token);

        if (token.IsCancellationRequested) return;

        _strip.Children.Clear();
        _tiles.Clear();
        _selectedIndex = -1;

        for (int i = 0; i < files.Count; i++)
        {
            int idx = i;
            string path = files[i];

            var img = new Image { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var caption = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(Color.FromArgb(0x88, 0x00, 0x00, 0x00)),
                Padding = new Thickness(7, 3, 7, 4),
                Child = new TextBlock
                {
                    Text = System.IO.Path.GetFileNameWithoutExtension(path),
                    FontSize = 10.5,
                    Foreground = Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };

            var inner = new Border
            {
                CornerRadius = new CornerRadius(9),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromArgb(0x28, 0x80, 0x80, 0x80)),
                Child = new Grid { Children = { img, caption } },
            };

            var card = new Border
            {
                Width = 176,
                Height = 132,
                CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(2.5),
                BorderBrush = Brushes.Transparent,
                Padding = new Thickness(2),
                Margin = new Thickness(4, 0, 4, 0),
                Cursor = Cursors.Hand,
                ToolTip = path,
                Child = inner,
            };

            card.MouseLeftButtonDown += (_, e) =>
            {
                SelectIndex(idx);
                if (e.ClickCount >= 2)
                    ApplySelected();
            };

            _tiles.Add(new ThumbTile { Path = path, Card = card, Image = img });
            _strip.Children.Add(card);
        }

        _statusText.Text = files.Count == 0 ? "No images found" : $"{files.Count} wallpapers";
        if (files.Count > 0) SelectIndex(0);

        await LoadThumbnailsAsync(token);
    }

    private static void CollectImages(string dir, int depth, int maxDepth, List<string> found, HashSet<string> seen, CancellationToken ct)
    {
        if (depth > maxDepth || found.Count >= 60 || ct.IsCancellationRequested) return;
        try
        {
            foreach (string f in Directory.EnumerateFiles(dir))
            {
                if (ct.IsCancellationRequested || found.Count >= 60) return;
                string ext = System.IO.Path.GetExtension(f);
                if (ImageExts.Contains(ext) && seen.Add(f))
                    found.Add(f);
            }

            if (depth < maxDepth)
            {
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    if (ct.IsCancellationRequested || found.Count >= 60) return;
                    string name = System.IO.Path.GetFileName(sub);
                    if (string.Equals(name, "thumbs", StringComparison.OrdinalIgnoreCase)) continue;
                    CollectImages(sub, depth + 1, maxDepth, found, seen, ct);
                }
            }
        }
        catch { }
    }

    private async Task LoadThumbnailsAsync(CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(4);
        var tasks = _tiles.Select(async tile =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (ct.IsCancellationRequested) return;
                var bmp = await Task.Run(() =>
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.DecodePixelWidth = 300;
                        bi.UriSource = new Uri(tile.Path);
                        bi.EndInit();
                        bi.Freeze();
                        return bi;
                    }
                    catch { return null; }
                }, ct);

                if (bmp != null && !ct.IsCancellationRequested)
                    await Dispatcher.InvokeAsync(() => tile.Image.Source = bmp);
            }
            catch (OperationCanceledException) { }
            finally { gate.Release(); }
        });

        try { await Task.WhenAll(tasks); } catch { }
    }

    private void SelectIndex(int index)
    {
        if (_tiles.Count == 0) return;
        index = Math.Clamp(index, 0, _tiles.Count - 1);

        if (_selectedIndex >= 0 && _selectedIndex < _tiles.Count)
            _tiles[_selectedIndex].Card.BorderBrush = Brushes.Transparent;

        _selectedIndex = index;
        var cur = _tiles[_selectedIndex];
        cur.Card.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");
        cur.Card.BringIntoView();
    }

    private void ApplySelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _tiles.Count) return;
        ApplyWallpaper(_tiles[_selectedIndex].Path);
    }

    private void ApplyRandom()
    {
        if (_tiles.Count == 0) return;
        int idx = Random.Shared.Next(_tiles.Count);
        SelectIndex(idx);
        ApplyWallpaper(_tiles[idx].Path);
    }

    private void ApplyWallpaper(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop");
            k?.SetValue("WallpaperStyle", "10", RegistryValueKind.String);
            k?.SetValue("TileWallpaper", "0", RegistryValueKind.String);
        }
        catch { }

        bool ok = SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, path, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
        _statusText.Text = ok ? $"Applied {System.IO.Path.GetFileName(path)}" : "Failed to apply wallpaper";
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Left:
                SelectIndex(_selectedIndex <= 0 ? 0 : _selectedIndex - 1);
                e.Handled = true;
                break;
            case Key.Right:
                SelectIndex(_selectedIndex < 0 ? 0 : _selectedIndex + 1);
                e.Handled = true;
                break;
            case Key.Enter:
                ApplySelected();
                e.Handled = true;
                break;
        }
    }

    private static Button MakeActionBtn(string text, bool isAccent)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(12, 5, 12, 6),
            Margin = new Thickness(6, 0, 0, 0),
            FontSize = 12.5,
            Cursor = Cursors.Hand,
            Focusable = false,
        };
        btn.SetResourceReference(StyleProperty, isAccent ? "AccentButton" : "FlatButton");
        return btn;
    }
}
