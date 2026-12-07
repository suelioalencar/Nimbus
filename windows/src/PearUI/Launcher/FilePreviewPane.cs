using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using PearUI.Core;
using PearUI.Native;
using Forms = System.Windows.Forms;

namespace PearUI.Launcher;

/// <summary>
/// Rich inline preview panel for files and folders shown beside search results in the Launcher.
/// Supports images, video/audio with transport + fullscreen, PDF pages, Office docs, ZIP archives, text/code, and Shell thumbnails.
/// </summary>
public sealed class FilePreviewPane : Border
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".gif", ".bmp", ".ico", ".tif", ".tiff", ".webp", ".heic", ".avif" };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".mkv", ".webm", ".mpg", ".mpeg" };

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".m4a", ".wma", ".aac", ".flac" };

    private static readonly HashSet<string> OfficeExts = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".xlsx", ".pptx", ".odt" };

    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".log", ".json", ".jsonc", ".xml", ".csv", ".tsv", ".yaml", ".yml",
        ".toml", ".ini", ".cfg", ".conf", ".cs", ".js", ".mjs", ".ts", ".tsx", ".jsx", ".py", ".java",
        ".kt", ".c", ".cpp", ".h", ".hpp", ".cc", ".rs", ".go", ".swift", ".php", ".rb", ".lua",
        ".ps1", ".psm1", ".sh", ".bash", ".zsh", ".bat", ".cmd", ".sql", ".html", ".htm", ".css", ".scss",
        ".xaml", ".svg", ".csproj", ".sln", ".gitignore", ".env", ".properties", ".gradle", ".vue", ".dart",
        ".tex", ".reg", ".inf"
    };

    public event Action<string> OpenRequested;
    public event Action<string> RevealRequested;
    public event Action FullscreenChanged;

    public bool IsMediaActive => _media != null;
    public bool IsFullscreenOpen => _fullscreenWindow != null;

    private readonly Image _headerIcon;
    private readonly TextBlock _headerName;
    private readonly TextBlock _headerDir;
    private readonly TextBlock _headerMeta;
    private readonly Grid _bodyHost;
    private readonly TextBlock _copyLabel;
    private readonly TextBlock _pathLabel;

    private string _currentPath;
    private CancellationTokenSource _cts;
    private int _loadGeneration;

    // Media state
    private MediaElement _media;
    private bool _mediaPlaying;
    private bool _mediaMuted;
    private bool _isSeeking;
    private Slider _seekSlider;
    private TextBlock _timeLabel;
    private TextBlock _playPauseGlyph;
    private TextBlock _muteGlyph;
    private readonly DispatcherTimer _mediaTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Window _fullscreenWindow;
    private MediaElement _fullscreenMedia;

    public FilePreviewPane()
    {
        Background = Brushes.Transparent;
        Padding = new Thickness(12, 10, 12, 10);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 1. Header
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _headerIcon = new Image
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(0, 2, 10, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        RenderOptions.SetBitmapScalingMode(_headerIcon, BitmapScalingMode.HighQuality);

        var headerText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _headerName = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _headerName.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        _headerDir = new TextBlock
        {
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0),
        };
        _headerDir.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        _headerMeta = new TextBlock
        {
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0),
        };
        _headerMeta.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        headerText.Children.Add(_headerName);
        headerText.Children.Add(_headerDir);
        headerText.Children.Add(_headerMeta);

        Grid.SetColumn(_headerIcon, 0);
        Grid.SetColumn(headerText, 1);
        header.Children.Add(_headerIcon);
        header.Children.Add(headerText);

        var topSep = MakeSeparator(new Thickness(0, 0, 0, 8));

        // 2. Preview Body
        _bodyHost = new Grid { ClipToBounds = true };

        var bottomSep = MakeSeparator(new Thickness(0, 8, 0, 8));

        // 3. Action Footer
        var footer = new StackPanel { Orientation = Orientation.Horizontal };
        footer.Children.Add(MakeActionButton("\uE8A7", "Open", out _, () =>
        {
            if (!string.IsNullOrEmpty(_currentPath)) OpenRequested?.Invoke(_currentPath);
        }));
        footer.Children.Add(MakeActionButton("\uE838", "Folder", out _, () =>
        {
            if (!string.IsNullOrEmpty(_currentPath)) RevealRequested?.Invoke(_currentPath);
        }));
        footer.Children.Add(MakeActionButton("\uE8C8", "Copy", out _copyLabel, CopyFileToClipboard));
        footer.Children.Add(MakeActionButton("\uE71B", "Path", out _pathLabel, CopyPathToClipboard));

        Grid.SetRow(header, 0);
        Grid.SetRow(topSep, 1);
        Grid.SetRow(_bodyHost, 2);
        Grid.SetRow(bottomSep, 3);
        Grid.SetRow(footer, 4);

        root.Children.Add(header);
        root.Children.Add(topSep);
        root.Children.Add(_bodyHost);
        root.Children.Add(bottomSep);
        root.Children.Add(footer);
        Child = root;

        _mediaTimer.Tick += MediaTimer_Tick;
    }

    public void ShowFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Clear();
            return;
        }
        if (string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase) && _bodyHost.Children.Count > 0)
            return;

        CancelAndDisposeMedia();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        int gen = ++_loadGeneration;
        _currentPath = path;

        UpdateHeader(path);
        _bodyHost.Children.Clear();
        _bodyHost.Children.Add(MakeStatusMessage("Loading preview…"));

        bool isDir = Directory.Exists(path);
        bool isFile = !isDir && File.Exists(path);
        if (!isDir && !isFile)
        {
            _bodyHost.Children.Clear();
            _bodyHost.Children.Add(MakeStatusMessage("Item not found on disk."));
            return;
        }

        if (isDir)
        {
            _ = LoadFolderAsync(path, gen, ct);
            return;
        }

        string ext = Path.GetExtension(path);
        if (ImageExts.Contains(ext))
        {
            _ = LoadImageAsync(path, gen, ct);
        }
        else if (VideoExts.Contains(ext) || AudioExts.Contains(ext))
        {
            LoadMedia(path, AudioExts.Contains(ext), gen);
        }
        else if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            _ = LoadPdfAsync(path, gen, ct);
        }
        else if (OfficeExts.Contains(ext))
        {
            _ = LoadOfficeAsync(path, ext, gen, ct);
        }
        else if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
        {
            _ = LoadZipAsync(path, gen, ct);
        }
        else if (TextExts.Contains(ext))
        {
            _ = LoadTextAsync(path, ext, gen, ct);
        }
        else
        {
            _ = LoadFallbackAsync(path, gen, ct);
        }
    }

    public void Clear()
    {
        _loadGeneration++;
        _currentPath = null;
        CancelAndDisposeMedia();
        _headerIcon.Source = null;
        _headerName.Text = "";
        _headerDir.Text = "";
        _headerMeta.Text = "";
        _bodyHost.Children.Clear();
    }

    public void ToggleMediaPlayPause()
    {
        if (_fullscreenMedia != null)
        {
            if (_mediaPlaying) { _fullscreenMedia.Pause(); _mediaPlaying = false; }
            else { _fullscreenMedia.Play(); _mediaPlaying = true; }
            UpdatePlayPauseIcon();
            return;
        }
        if (_media == null) return;
        if (_mediaPlaying)
        {
            _media.Pause();
            _mediaPlaying = false;
        }
        else
        {
            _media.Play();
            _mediaPlaying = true;
        }
        UpdatePlayPauseIcon();
    }

    public void NudgeMedia(double seconds)
    {
        var target = _fullscreenMedia ?? _media;
        if (target == null) return;
        var next = target.Position + TimeSpan.FromSeconds(seconds);
        if (next < TimeSpan.Zero) next = TimeSpan.Zero;
        if (target.NaturalDuration.HasTimeSpan && next > target.NaturalDuration.TimeSpan)
            next = target.NaturalDuration.TimeSpan;
        target.Position = next;
        UpdateMediaClock();
    }

    private void CancelAndDisposeMedia()
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;

        CloseFullscreenWindow(resumeInline: false);
        _mediaTimer.Stop();
        if (_media != null)
        {
            try
            {
                _media.Stop();
                _media.Close();
                _media.Source = null;
            }
            catch { }
            _media = null;
        }
        _mediaPlaying = false;
        _isSeeking = false;
        _seekSlider = null;
        _timeLabel = null;
        _playPauseGlyph = null;
        _muteGlyph = null;
    }

    private void UpdateHeader(string path)
    {
        string trimmed = path.TrimEnd('\\', '/');
        string name = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(name)) name = path;
        string parent = Path.GetDirectoryName(trimmed) ?? "";

        _headerName.Text = name;
        _headerDir.Text = TruncateMiddle(parent, 48);
        _headerIcon.Source = null;

        int gen = _loadGeneration;
        ShellIcons.GetAsync(path, ShellIcons.PixelsFor(24)).ContinueWith(t =>
        {
            if (gen != _loadGeneration) return;
            if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                _headerIcon.Source = t.Result;
        }, TaskScheduler.FromCurrentSynchronizationContext());

        try
        {
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                _headerMeta.Text = $"Folder  •  Modified {di.LastWriteTime:yyyy-MM-dd HH:mm}";
            }
            else if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                string extLabel = fi.Extension.Length > 1 ? fi.Extension[1..].ToUpperInvariant() : "File";
                _headerMeta.Text = $"{FormatSize(fi.Length)}  •  {fi.LastWriteTime:yyyy-MM-dd HH:mm}  •  {extLabel}";
            }
            else
            {
                _headerMeta.Text = "";
            }
        }
        catch
        {
            _headerMeta.Text = "";
        }
    }

    // ---------- Folder preview ----------
    private async Task LoadFolderAsync(string path, int gen, CancellationToken ct)
    {
        try
        {
            var data = await Task.Run(() =>
            {
                var dir = new DirectoryInfo(path);
                var items = dir.EnumerateFileSystemInfos()
                    .Where(f => !f.Attributes.HasFlag(FileAttributes.System))
                    .OrderByDescending(f => f is DirectoryInfo)
                    .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Take(151)
                    .ToList();

                bool truncated = items.Count > 150;
                if (truncated) items.RemoveAt(150);

                var rows = new List<(string Name, bool IsDir, string Detail, string FullPath)>(items.Count);
                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    bool isSubDir = item is DirectoryInfo;
                    string detail = isSubDir ? "Folder" : SafeFileSize(item as FileInfo);
                    rows.Add((item.Name, isSubDir, detail, item.FullName));
                }
                return (rows, truncated);
            }, ct);

            if (ct.IsCancellationRequested || gen != _loadGeneration) return;

            _bodyHost.Children.Clear();
            if (data.rows.Count == 0)
            {
                _bodyHost.Children.Add(MakeStatusMessage("This folder is empty."));
                return;
            }

            var list = new StackPanel();
            var summary = new TextBlock
            {
                Text = data.truncated ? "Showing first 150 items" : $"{data.rows.Count} item{(data.rows.Count == 1 ? "" : "s")}",
                FontSize = 11,
                Margin = new Thickness(4, 0, 4, 6),
            };
            summary.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
            list.Children.Add(summary);

            foreach (var row in data.rows)
            {
                list.Children.Add(MakeEntryRow(row.IsDir ? "\uE8B7" : "\uE8A5", row.Name, row.Detail, row.FullPath));
            }

            _bodyHost.Children.Add(new ScrollViewer
            {
                Content = list,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (gen == _loadGeneration)
            {
                _bodyHost.Children.Clear();
                _bodyHost.Children.Add(MakeStatusMessage("Unable to read folder contents."));
            }
        }
    }

    // ---------- Image preview ----------
    private async Task LoadImageAsync(string path, int gen, CancellationToken ct)
    {
        try
        {
            var result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                int origW = 0, origH = 0;
                try
                {
                    using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var dec = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (dec.Frames.Count > 0)
                    {
                        origW = dec.Frames[0].PixelWidth;
                        origH = dec.Frames[0].PixelHeight;
                    }
                }
                catch { }

                ct.ThrowIfCancellationRequested();
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 1200;
                bmp.StreamSource = fs;
                bmp.EndInit();
                bmp.Freeze();
                if (origW == 0) { origW = bmp.PixelWidth; origH = bmp.PixelHeight; }
                return (bmp, origW, origH);
            }, ct);

            if (ct.IsCancellationRequested || gen != _loadGeneration) return;

            var grid = new Grid();
            var img = new Image
            {
                Source = result.bmp,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            grid.Children.Add(img);

            if (result.origW > 0 && result.origH > 0)
            {
                var badge = MakeBadge($"{result.origW} × {result.origH}");
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.VerticalAlignment = VerticalAlignment.Bottom;
                badge.Margin = new Thickness(0, 0, 6, 6);
                grid.Children.Add(badge);
            }

            _bodyHost.Children.Clear();
            _bodyHost.Children.Add(grid);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && gen == _loadGeneration)
                await LoadFallbackAsync(path, gen, ct);
        }
    }

    // ---------- Video & Audio preview ----------
    private void LoadMedia(string path, bool isAudio, int gen)
    {
        var container = new Grid();
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var stage = new Border
        {
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Background = isAudio ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(0xB0, 0x0A, 0x0A, 0x0C)),
            Cursor = Cursors.Hand,
        };
        if (isAudio) stage.SetResourceReference(Border.BackgroundProperty, "Brush.Field");

        var stageGrid = new Grid();
        if (isAudio)
        {
            var audioGlyph = new TextBlock
            {
                Text = "\uE8D6",
                FontSize = 54,
                Opacity = 0.55,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            audioGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
            audioGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            stageGrid.Children.Add(audioGlyph);
        }

        _media = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Manual,
            Stretch = Stretch.Uniform,
            Volume = 0.85,
            IsMuted = _mediaMuted,
        };

        _media.MediaOpened += (_, _) =>
        {
            if (gen != _loadGeneration || _media == null) return;
            if (_media.NaturalDuration.HasTimeSpan && _seekSlider != null)
                _seekSlider.Maximum = Math.Max(1, _media.NaturalDuration.TimeSpan.TotalSeconds);
            UpdateMediaClock();
            _mediaTimer.Start();
        };

        _media.MediaEnded += (_, _) =>
        {
            if (gen != _loadGeneration || _media == null) return;
            _media.Stop();
            _mediaPlaying = false;
            UpdatePlayPauseIcon();
            UpdateMediaClock();
        };

        _media.MediaFailed += (_, _) =>
        {
            if (gen != _loadGeneration) return;
            CancelAndDisposeMedia();
            _ = LoadFallbackAsync(path, gen, _cts?.Token ?? CancellationToken.None);
        };

        stageGrid.Children.Add(_media);
        stage.Child = stageGrid;

        stage.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount >= 2 && !isAudio)
            {
                OpenFullscreenWindow(path);
                e.Handled = true;
            }
            else if (e.ClickCount == 1)
            {
                ToggleMediaPlayPause();
                e.Handled = true;
            }
        };

        // Transport bar
        var transport = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 8, 0, 0),
        };
        transport.SetResourceReference(Border.BackgroundProperty, "Brush.Field");

        var bar = new Grid();
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var playBtn = MakeTransportButton("\uE769", "Play / Pause", out _playPauseGlyph, ToggleMediaPlayPause);
        _seekSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 8, 0),
        };
        _seekSlider.SetResourceReference(FrameworkElement.StyleProperty, "ThinSlider");
        _seekSlider.PreviewMouseLeftButtonDown += (_, _) => _isSeeking = true;
        _seekSlider.PreviewMouseLeftButtonUp += (_, _) =>
        {
            _isSeeking = false;
            if (_media != null)
            {
                _media.Position = TimeSpan.FromSeconds(_seekSlider.Value);
                UpdateMediaClock();
            }
        };
        _seekSlider.ValueChanged += (_, e) =>
        {
            if (_isSeeking && _media != null && Mouse.LeftButton == MouseButtonState.Pressed)
                _media.Position = TimeSpan.FromSeconds(e.NewValue);
        };

        _timeLabel = new TextBlock
        {
            Text = "00:00 / 00:00",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        _timeLabel.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var muteBtn = MakeTransportButton(_mediaMuted ? "\uE74F" : "\uE767", "Mute / Unmute", out _muteGlyph, () =>
        {
            _mediaMuted = !_mediaMuted;
            if (_media != null) _media.IsMuted = _mediaMuted;
            if (_fullscreenMedia != null) _fullscreenMedia.IsMuted = _mediaMuted;
            if (_muteGlyph != null) _muteGlyph.Text = _mediaMuted ? "\uE74F" : "\uE767";
        });

        var fsBtn = MakeTransportButton("\uE740", "Fullscreen", out _, () => OpenFullscreenWindow(path));
        fsBtn.Visibility = isAudio ? Visibility.Collapsed : Visibility.Visible;

        Grid.SetColumn(playBtn, 0);
        Grid.SetColumn(_seekSlider, 1);
        Grid.SetColumn(_timeLabel, 2);
        Grid.SetColumn(muteBtn, 3);
        Grid.SetColumn(fsBtn, 4);
        bar.Children.Add(playBtn);
        bar.Children.Add(_seekSlider);
        bar.Children.Add(_timeLabel);
        bar.Children.Add(muteBtn);
        bar.Children.Add(fsBtn);
        transport.Child = bar;

        Grid.SetRow(stage, 0);
        Grid.SetRow(transport, 1);
        container.Children.Add(stage);
        container.Children.Add(transport);

        _bodyHost.Children.Clear();
        _bodyHost.Children.Add(container);

        try
        {
            _media.Source = new Uri(path);
            _media.Play();
            _mediaPlaying = true;
            UpdatePlayPauseIcon();
            _mediaTimer.Start();
        }
        catch
        {
            CancelAndDisposeMedia();
            _ = LoadFallbackAsync(path, gen, _cts?.Token ?? CancellationToken.None);
        }
    }

    private void MediaTimer_Tick(object sender, EventArgs e)
    {
        if (_media == null)
        {
            _mediaTimer.Stop();
            return;
        }
        UpdateMediaClock();
    }

    private void UpdateMediaClock()
    {
        if (_media == null || _timeLabel == null) return;
        var pos = _media.Position;
        var dur = _media.NaturalDuration.HasTimeSpan ? _media.NaturalDuration.TimeSpan : TimeSpan.Zero;
        if (_seekSlider != null && !_isSeeking)
        {
            if (dur > TimeSpan.Zero) _seekSlider.Maximum = dur.TotalSeconds;
            _seekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, Math.Max(0.1, _seekSlider.Maximum));
        }
        _timeLabel.Text = $"{FormatTime(pos)} / {FormatTime(dur)}";
    }

    private void UpdatePlayPauseIcon()
    {
        if (_playPauseGlyph != null)
            _playPauseGlyph.Text = _mediaPlaying ? "\uE769" : "\uE768";
    }

    private void OpenFullscreenWindow(string path)
    {
        if (_fullscreenWindow != null || _media == null) return;

        TimeSpan startPos = _media.Position;
        bool wasPlaying = _mediaPlaying;
        _media.Pause();

        var owner = Window.GetWindow(this);
        var screen = owner != null
            ? Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(owner).Handle)
            : Forms.Screen.PrimaryScreen;
        double scale = Win32.GetScaleForScreen(screen);
        var b = screen.Bounds;

        var fsMedia = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Manual,
            Stretch = Stretch.Uniform,
            Volume = 0.85,
            IsMuted = _mediaMuted,
        };
        _fullscreenMedia = fsMedia;

        var hint = new TextBlock
        {
            Text = "Esc, F11 or double-click to exit fullscreen",
            Foreground = new SolidColorBrush(Color.FromArgb(0xBB, 0xFF, 0xFF, 0xFF)),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 24),
            IsHitTestVisible = false,
        };

        var grid = new Grid { Background = Brushes.Black, Cursor = Cursors.Hand };
        grid.Children.Add(fsMedia);
        grid.Children.Add(hint);

        var win = new Window
        {
            Title = Path.GetFileName(path),
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowInTaskbar = false,
            Background = Brushes.Black,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = b.Left / scale,
            Top = b.Top / scale,
            Width = b.Width / scale,
            Height = b.Height / scale,
            Content = grid,
        };
        _fullscreenWindow = win;

        fsMedia.MediaOpened += (_, _) =>
        {
            if (startPos > TimeSpan.Zero) fsMedia.Position = startPos;
            if (wasPlaying) fsMedia.Play();
            else fsMedia.Pause();
        };

        grid.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount >= 2)
            {
                CloseFullscreenWindow(resumeInline: true);
                e.Handled = true;
            }
            else if (e.ClickCount == 1)
            {
                ToggleMediaPlayPause();
                e.Handled = true;
            }
        };

        win.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.F11)
            {
                CloseFullscreenWindow(resumeInline: true);
                e.Handled = true;
            }
            else if (e.Key == Key.Space)
            {
                ToggleMediaPlayPause();
                e.Handled = true;
            }
            else if (e.Key == Key.Left)
            {
                NudgeMedia(-5);
                e.Handled = true;
            }
            else if (e.Key == Key.Right)
            {
                NudgeMedia(5);
                e.Handled = true;
            }
        };

        win.Closed += (_, _) =>
        {
            if (_fullscreenWindow == win) CloseFullscreenWindow(resumeInline: true);
        };

        FullscreenChanged?.Invoke();
        fsMedia.Source = new Uri(path);
        fsMedia.Play();
        _mediaPlaying = wasPlaying;
        win.Show();
        win.Activate();
    }

    private void CloseFullscreenWindow(bool resumeInline)
    {
        var win = _fullscreenWindow;
        var fsMedia = _fullscreenMedia;
        if (win == null) return;

        _fullscreenWindow = null;
        _fullscreenMedia = null;

        TimeSpan pos = TimeSpan.Zero;
        if (fsMedia != null)
        {
            try
            {
                pos = fsMedia.Position;
                fsMedia.Stop();
                fsMedia.Close();
                fsMedia.Source = null;
            }
            catch { }
        }

        try { win.Close(); } catch { }

        if (resumeInline && _media != null)
        {
            try
            {
                if (pos > TimeSpan.Zero) _media.Position = pos;
                if (_mediaPlaying) _media.Play();
                UpdatePlayPauseIcon();
                UpdateMediaClock();
            }
            catch { }
        }
        FullscreenChanged?.Invoke();
    }

    // ---------- PDF preview ----------
    private async Task LoadPdfAsync(string path, int gen, CancellationToken ct)
    {
        try
        {
            var pagesPanel = new StackPanel { Margin = new Thickness(4, 2, 4, 6) };
            var status = MakeStatusMessage("Rendering PDF…");
            pagesPanel.Children.Add(status);

            var scroll = new ScrollViewer
            {
                Content = pagesPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };

            _bodyHost.Children.Clear();
            _bodyHost.Children.Add(scroll);

            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            if (ct.IsCancellationRequested || gen != _loadGeneration) return;

            var doc = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
            if (ct.IsCancellationRequested || gen != _loadGeneration) return;

            if (doc.IsPasswordProtected)
            {
                pagesPanel.Children.Clear();
                pagesPanel.Children.Add(MakeStatusMessage("This PDF is password protected."));
                return;
            }

            int total = (int)doc.PageCount;
            int count = Math.Min(total, 12);

            pagesPanel.Children.Clear();
            var countInfo = new TextBlock
            {
                Text = total > count ? $"Showing {count} of {total} pages" : $"{total} page{(total == 1 ? "" : "s")}",
                FontSize = 11,
                Margin = new Thickness(2, 0, 2, 8),
            };
            countInfo.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
            pagesPanel.Children.Add(countInfo);

            for (int i = 0; i < count; i++)
            {
                if (ct.IsCancellationRequested || gen != _loadGeneration) return;
                using var page = doc.GetPage((uint)i);
                var options = new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = 720 };
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream, options);
                if (ct.IsCancellationRequested || gen != _loadGeneration) return;
                stream.Seek(0);

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = WindowsRuntimeStreamExtensions.AsStreamForRead(stream);
                bmp.EndInit();
                bmp.Freeze();

                var image = new Image { Source = bmp, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                var sheet = new Border
                {
                    Child = image,
                    Background = Brushes.White,
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(0, 0, 0, 10),
                };
                pagesPanel.Children.Add(sheet);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && gen == _loadGeneration)
                await LoadFallbackAsync(path, gen, ct);
        }
    }

    // ---------- Office preview ----------
    private async Task LoadOfficeAsync(string path, string ext, int gen, CancellationToken ct)
    {
        try
        {
            string text = await Task.Run(() => ExtractOfficeText(path, ext, ct), ct);
            if (ct.IsCancellationRequested || gen != _loadGeneration) return;
            if (string.IsNullOrWhiteSpace(text))
            {
                await LoadFallbackAsync(path, gen, ct);
                return;
            }
            ShowTextBox(text);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && gen == _loadGeneration)
                await LoadFallbackAsync(path, gen, ct);
        }
    }

    private static string ExtractOfficeText(string path, string ext, CancellationToken ct)
    {
        const int MaxChars = 120 * 1024;
        var sb = new StringBuilder(4096);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase))
        {
            var entry = zip.GetEntry("word/document.xml");
            if (entry == null) return "";
            using var s = entry.Open();
            var doc = XDocument.Load(s);
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            foreach (var p in doc.Descendants(w + "p"))
            {
                ct.ThrowIfCancellationRequested();
                var line = new StringBuilder();
                foreach (var node in p.Descendants())
                {
                    if (node.Name == w + "t") line.Append(node.Value);
                    else if (node.Name == w + "tab") line.Append('\t');
                    else if (node.Name == w + "br") line.Append('\n');
                }
                sb.AppendLine(line.ToString());
                if (sb.Length >= MaxChars) break;
            }
        }
        else if (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase))
        {
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            var slides = zip.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => ExtractTrailingNumber(e.FullName));

            int idx = 1;
            foreach (var slide in slides)
            {
                ct.ThrowIfCancellationRequested();
                sb.AppendLine($"--- Slide {idx++} ---");
                using var s = slide.Open();
                var doc = XDocument.Load(s);
                foreach (var p in doc.Descendants(a + "p"))
                {
                    string para = string.Concat(p.Descendants(a + "t").Select(t => t.Value));
                    if (!string.IsNullOrWhiteSpace(para)) sb.AppendLine(para);
                }
                sb.AppendLine();
                if (sb.Length >= MaxChars) break;
            }
        }
        else if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            var shared = new List<string>();
            var sstEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (sstEntry != null)
            {
                using var s = sstEntry.Open();
                var sstDoc = XDocument.Load(s);
                XNamespace ss = sstDoc.Root?.Name.Namespace ?? "";
                foreach (var si in sstDoc.Descendants(ss + "si"))
                    shared.Add(string.Concat(si.Descendants(ss + "t").Select(t => t.Value)));
            }

            var sheets = zip.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => ExtractTrailingNumber(e.FullName));

            int sheetNum = 1;
            foreach (var sheet in sheets)
            {
                ct.ThrowIfCancellationRequested();
                sb.AppendLine($"--- Sheet {sheetNum++} ---");
                using var s = sheet.Open();
                var doc = XDocument.Load(s);
                XNamespace ns = doc.Root?.Name.Namespace ?? "";
                foreach (var row in doc.Descendants(ns + "row"))
                {
                    ct.ThrowIfCancellationRequested();
                    var cells = new List<string>();
                    foreach (var c in row.Elements(ns + "c"))
                    {
                        string tAttr = (string)c.Attribute("t");
                        string val = "";
                        if (tAttr == "s" && int.TryParse(c.Element(ns + "v")?.Value, out int siIdx) && siIdx >= 0 && siIdx < shared.Count)
                            val = shared[siIdx];
                        else if (tAttr == "inlineStr")
                            val = string.Concat(c.Descendants(ns + "t").Select(x => x.Value));
                        else
                            val = c.Element(ns + "v")?.Value ?? "";
                        cells.Add(val);
                    }
                    if (cells.Any(x => !string.IsNullOrEmpty(x)))
                        sb.AppendLine(string.Join("\t", cells));
                    if (sb.Length >= MaxChars) break;
                }
                sb.AppendLine();
                if (sb.Length >= MaxChars) break;
            }
        }
        else if (ext.Equals(".odt", StringComparison.OrdinalIgnoreCase))
        {
            var entry = zip.GetEntry("content.xml");
            if (entry == null) return "";
            using var s = entry.Open();
            var doc = XDocument.Load(s);
            XNamespace textNs = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
            foreach (var el in doc.Descendants().Where(e => e.Name == textNs + "p" || e.Name == textNs + "h"))
            {
                ct.ThrowIfCancellationRequested();
                sb.AppendLine(el.Value);
                if (sb.Length >= MaxChars) break;
            }
        }

        if (sb.Length > MaxChars)
            return sb.ToString(0, MaxChars) + "\n\n… (preview capped at 120 KB)";
        return sb.ToString().TrimEnd();
    }

    private static int ExtractTrailingNumber(string s)
    {
        var m = Regex.Match(s, @"(\d+)\.xml$", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : int.MaxValue;
    }

    // ---------- ZIP preview ----------
    private async Task LoadZipAsync(string path, int gen, CancellationToken ct)
    {
        try
        {
            var data = await Task.Run(() =>
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                int total = zip.Entries.Count;
                long totalBytes = 0;
                var rows = new List<(string Name, bool IsDir, string Detail)>(Math.Min(total, 200));
                int count = 0;
                foreach (var e in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    totalBytes += e.Length;
                    if (count < 200)
                    {
                        bool isDir = e.FullName.EndsWith('/') || e.FullName.EndsWith('\\');
                        rows.Add((e.FullName, isDir, isDir ? "Folder" : FormatSize(e.Length)));
                        count++;
                    }
                }
                return (rows, total, totalBytes);
            }, ct);

            if (ct.IsCancellationRequested || gen != _loadGeneration) return;

            _bodyHost.Children.Clear();
            if (data.rows.Count == 0)
            {
                _bodyHost.Children.Add(MakeStatusMessage("Empty ZIP archive."));
                return;
            }

            var list = new StackPanel();
            string headerMsg = data.total > 200
                ? $"Showing 200 of {data.total} entries ({FormatSize(data.totalBytes)} uncompressed)"
                : $"{data.total} entr{(data.total == 1 ? "y" : "ies")} ({FormatSize(data.totalBytes)} uncompressed)";
            var summary = new TextBlock { Text = headerMsg, FontSize = 11, Margin = new Thickness(4, 0, 4, 6) };
            summary.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
            list.Children.Add(summary);

            foreach (var row in data.rows)
                list.Children.Add(MakeEntryRow(row.IsDir ? "\uE8B7" : "\uE8A5", row.Name, row.Detail, null));

            _bodyHost.Children.Add(new ScrollViewer
            {
                Content = list,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && gen == _loadGeneration)
                await LoadFallbackAsync(path, gen, ct);
        }
    }

    // ---------- Text / Code / JSON preview ----------
    private async Task LoadTextAsync(string path, string ext, int gen, CancellationToken ct)
    {
        try
        {
            string text = await Task.Run(() =>
            {
                const int MaxBytes = 200 * 1024;
                byte[] buffer = new byte[MaxBytes];
                int read;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    read = fs.Read(buffer, 0, buffer.Length);

                ct.ThrowIfCancellationRequested();
                if (Array.IndexOf(buffer, (byte)0, 0, Math.Min(read, 4096)) >= 0) return null; // binary

                using var reader = new StreamReader(new MemoryStream(buffer, 0, read), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string raw = reader.ReadToEnd();
                bool truncated = read == MaxBytes;

                if (!truncated && ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(raw);
                        raw = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
                    }
                    catch { }
                }

                if (truncated) raw += "\n\n… (preview shows the first 200 KB)";
                return raw;
            }, ct);

            if (ct.IsCancellationRequested || gen != _loadGeneration) return;
            if (text == null)
            {
                await LoadFallbackAsync(path, gen, ct);
                return;
            }
            ShowTextBox(text);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && gen == _loadGeneration)
                await LoadFallbackAsync(path, gen, ct);
        }
    }

    private void ShowTextBox(string text)
    {
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(4, 2, 6, 4),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = true,
            IsTabStop = false,
        };
        box.SetResourceReference(Control.ForegroundProperty, "Brush.Text");

        _bodyHost.Children.Clear();
        _bodyHost.Children.Add(box);
    }

    // ---------- Universal fallback ----------
    private async Task LoadFallbackAsync(string path, int gen, CancellationToken ct)
    {
        try
        {
            var thumb = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return ShellIcons.GetThumbnail(path, 512) ?? ShellIcons.Get(path, 128);
            }, ct);

            if (ct.IsCancellationRequested || gen != _loadGeneration) return;

            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(12),
            };

            if (thumb != null)
            {
                var img = new Image
                {
                    Source = thumb,
                    MaxWidth = 220,
                    MaxHeight = 220,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 14),
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                stack.Children.Add(img);
            }

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                MaxWidth = 320,
            };
            card.SetResourceReference(Border.BackgroundProperty, "Brush.Field");

            var details = new StackPanel();
            if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                AddDetailLine(details, "Type", fi.Extension.Length > 1 ? fi.Extension[1..].ToUpperInvariant() + " file" : "File");
                AddDetailLine(details, "Size", FormatSize(fi.Length));
                AddDetailLine(details, "Modified", fi.LastWriteTime.ToString("g"));
            }
            AddDetailLine(details, "Location", path);
            card.Child = details;
            stack.Children.Add(card);

            _bodyHost.Children.Clear();
            _bodyHost.Children.Add(stack);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (gen == _loadGeneration)
            {
                _bodyHost.Children.Clear();
                _bodyHost.Children.Add(MakeStatusMessage("No preview available."));
            }
        }
    }

    // ---------- UI Helpers ----------
    private Border MakeEntryRow(string glyph, string name, string detail, string targetPath)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = 13,
            Width = 20,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var title = new TextBlock
        {
            Text = name,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var meta = new TextBlock
        {
            Text = detail,
            FontSize = 11,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(title, 1);
        Grid.SetColumn(meta, 2);
        grid.Children.Add(icon);
        grid.Children.Add(title);
        grid.Children.Add(meta);

        var row = new Border
        {
            Child = grid,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 4, 6, 4),
            Background = Brushes.Transparent,
        };

        if (!string.IsNullOrEmpty(targetPath))
        {
            row.Cursor = Cursors.Hand;
            row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) =>
            {
                if (e.ClickCount >= 2) OpenRequested?.Invoke(targetPath);
            };
        }
        return row;
    }

    private Button MakeActionButton(string glyph, string label, out TextBlock labelBlock, Action onClick)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        labelBlock = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };

        sp.Children.Add(icon);
        sp.Children.Add(labelBlock);

        var btn = new Button
        {
            Content = sp,
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 26,
            Margin = new Thickness(0, 0, 6, 0),
            Focusable = false,
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button MakeTransportButton(string glyph, string tooltip, out TextBlock glyphBlock, Action onClick)
    {
        glyphBlock = new TextBlock
        {
            Text = glyph,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        glyphBlock.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        glyphBlock.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var btn = new Button
        {
            Content = glyphBlock,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            MinHeight = 26,
            Background = Brushes.Transparent,
            ToolTip = tooltip,
            Focusable = false,
            Cursor = Cursors.Hand,
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "BarButton");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border MakeSeparator(Thickness margin)
    {
        var sep = new Border { Height = 1, Margin = margin };
        sep.SetResourceReference(Border.BackgroundProperty, "Brush.Separator");
        return sep;
    }

    private static Border MakeBadge(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = Brushes.White,
        };
        return new Border
        {
            Child = tb,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 3, 7, 3),
            Background = new SolidColorBrush(Color.FromArgb(0xB8, 0x10, 0x10, 0x14)),
        };
    }

    private static TextBlock MakeStatusMessage(string msg)
    {
        var tb = new TextBlock
        {
            Text = msg,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(16),
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
        return tb;
    }

    private static void AddDetailLine(StackPanel panel, string key, string val)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var k = new TextBlock { Text = key, FontSize = 11.5 };
        k.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
        var v = new TextBlock { Text = val, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        v.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        Grid.SetColumn(v, 1);
        row.Children.Add(k);
        row.Children.Add(v);
        panel.Children.Add(row);
    }

    private void CopyFileToClipboard()
    {
        if (string.IsNullOrEmpty(_currentPath)) return;
        try
        {
            var col = new StringCollection { _currentPath };
            Clipboard.SetFileDropList(col);
            FlashButtonLabel(_copyLabel, "Copy");
        }
        catch { }
    }

    private void CopyPathToClipboard()
    {
        if (string.IsNullOrEmpty(_currentPath)) return;
        try
        {
            Clipboard.SetText($"\"{_currentPath}\"");
            FlashButtonLabel(_pathLabel, "Path");
        }
        catch { }
    }

    private async void FlashButtonLabel(TextBlock label, string original)
    {
        label.Text = "Copied!";
        await Task.Delay(1100);
        if (label.Text == "Copied!") label.Text = original;
    }

    private static string SafeFileSize(FileInfo fi)
    {
        try { return fi != null ? FormatSize(fi.Length) : ""; }
        catch { return ""; }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.#} {units[u]}";
    }

    private static string FormatTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    private static string TruncateMiddle(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= maxLen || maxLen < 5) return s;
        int head = (maxLen - 1) / 2;
        int tail = maxLen - 1 - head;
        return s[..head] + "…" + s[^tail..];
    }
}
