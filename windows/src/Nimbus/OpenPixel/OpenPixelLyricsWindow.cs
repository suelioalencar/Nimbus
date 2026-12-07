using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Nimbus.Native;
using Forms = System.Windows.Forms;

namespace Nimbus.OpenPixel;

/// <summary>
/// Fullscreen BetterLyrics experience with animated album-color background, responsive
/// landscape/portrait layout, interactive progress scrub, transport controls, and smooth-scrolling
/// synced lyrics.
/// </summary>
public sealed class OpenPixelLyricsWindow : Window
{
    private static OpenPixelLyricsWindow _instance;

    public static void ShowOrFocus()
    {
        if (_instance != null && _instance.IsLoaded)
        {
            if (_instance.WindowState == WindowState.Minimized)
                _instance.WindowState = WindowState.Normal;
            _instance.Activate();
            _instance.Focus();
            return;
        }

        _instance = new OpenPixelLyricsWindow();
        _instance.Closed += (_, _) => _instance = null;
        _instance.Show();
        _instance.Activate();
        _instance.Focus();
    }

    private readonly DispatcherTimer _tickTimer;
    private readonly Forms.Screen[] _screens;
    private int _screenIndex;

    private RichMediaState _state = new();
    private IReadOnlyList<LyricLine> _lyrics = Array.Empty<LyricLine>();
    private string _currentTrackKey = "";
    private bool _lyricsLoading;
    private CancellationTokenSource _lyricsCts;
    private DateTime _lastPollUtc = DateTime.MinValue;
    private DateTime _lastFrameUtc = DateTime.UtcNow;
    private bool _polling;
    private double _interpolatedSec;
    private bool _loopSeeking;

    // Smooth lyrics scroll state
    private int _activeLyricIndex = -1;
    private double _currentScrollOffset;
    private double _targetScrollOffset;
    private DateTime _manualScrollUntilUtc = DateTime.MinValue;

    // Interactive progress scrub
    private bool _isDraggingProgress;
    private double _dragRatio;

    // Animated background glows
    private readonly Ellipse _glowPrimary;
    private readonly Ellipse _glowSecondary;
    private readonly TranslateTransform _glowPrimaryShift = new();
    private readonly TranslateTransform _glowSecondaryShift = new();
    private readonly RadialGradientBrush _glowPrimaryBrush;
    private readonly RadialGradientBrush _glowSecondaryBrush;
    private Color _curPrimary = Color.FromRgb(0x28, 0x4B, 0x9E);
    private Color _curSecondary = Color.FromRgb(0x6D, 0x28, 0xD9);
    private Color _targetPrimary = Color.FromRgb(0x28, 0x4B, 0x9E);
    private Color _targetSecondary = Color.FromRgb(0x6D, 0x28, 0xD9);
    private double _animPhase;

    // Layout elements
    private readonly Grid _contentHost = new();
    private readonly StackPanel _leftPanel;
    private readonly Border _artCard;
    private readonly Image _artImage;
    private readonly TextBlock _artPlaceholder;
    private readonly TextBlock _titleText;
    private readonly TextBlock _artistText;
    private readonly Border _sourceBadge;
    private readonly TextBlock _sourceText;
    private readonly Grid _progressHitArea;
    private readonly Border _progressFill;
    private readonly Ellipse _progressThumb;
    private readonly TextBlock _elapsedText;
    private readonly TextBlock _remainingText;
    private readonly Path _playPausePath;
    private readonly Border _loopButton;
    private readonly Path _loopPath;

    private readonly Grid _rightPanel;
    private readonly ScrollViewer _lyricsScroll;
    private readonly StackPanel _lyricsStack;
    private readonly Border _topPad;
    private readonly Border _bottomPad;
    private readonly TextBlock _lyricsStatusText;
    private readonly List<LyricRow> _lyricRows = new();

    private readonly Button _displayBtn;
    private bool? _lastIsLandscape;

    private sealed class LyricRow
    {
        public Border Container;
        public TextBlock Label;
        public double TimestampSec;
    }

    public OpenPixelLyricsWindow()
    {
        Title = "OpenPixel Lyrics";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x0C, 0x12));
        Foreground = Brushes.White;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Focusable = true;

        _screens = Forms.Screen.AllScreens;
        if (_screens.Length == 0)
            _screens = new[] { Forms.Screen.PrimaryScreen };

        Win32.GetCursorPos(out var pt);
        var curScreen = Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
        _screenIndex = Math.Max(0, Array.FindIndex(_screens, s => s.DeviceName == curScreen.DeviceName));

        var root = new Grid { ClipToBounds = true };

        // Fluid gradient backdrop with drifting color orbs + readability scrim
        _glowPrimaryBrush = MakeOrbBrush(_curPrimary, 0.72);
        _glowSecondaryBrush = MakeOrbBrush(_curSecondary, 0.60);

        _glowPrimary = new Ellipse
        {
            Width = 980,
            Height = 980,
            Fill = _glowPrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(-220, -220, 0, 0),
            RenderTransform = _glowPrimaryShift,
            IsHitTestVisible = false,
        };
        _glowSecondary = new Ellipse
        {
            Width = 1040,
            Height = 1040,
            Fill = _glowSecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -240, -260),
            RenderTransform = _glowSecondaryShift,
            IsHitTestVisible = false,
        };
        var scrim = new Border
        {
            Background = new LinearGradientBrush(
                Color.FromArgb(0x96, 0x07, 0x09, 0x10),
                Color.FromArgb(0xBA, 0x05, 0x06, 0x0B),
                90),
            IsHitTestVisible = false,
        };

        root.Children.Add(_glowPrimary);
        root.Children.Add(_glowSecondary);
        root.Children.Add(scrim);

        // Left / Top Media Panel
        _artImage = new Image { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_artImage, BitmapScalingMode.HighQuality);

        _artPlaceholder = new TextBlock
        {
            Text = "♫",
            FontSize = 68,
            Foreground = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var artGrid = new Grid();
        artGrid.Children.Add(_artPlaceholder);
        artGrid.Children.Add(_artImage);

        _artCard = new Border
        {
            Width = 260,
            Height = 260,
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Border
            {
                CornerRadius = new CornerRadius(20),
                ClipToBounds = true,
                Child = artGrid,
            },
            Effect = new DropShadowEffect
            {
                BlurRadius = 38,
                ShadowDepth = 12,
                Direction = 270,
                Opacity = 0.55,
                Color = Colors.Black,
            },
        };

        _titleText = new TextBlock
        {
            Text = "Not Playing",
            FontSize = 24,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 22, 0, 4),
        };
        _artistText = new TextBlock
        {
            Text = "Play music in any media app",
            FontSize = 15.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        _sourceText = new TextBlock
        {
            Text = "MEDIA",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
        };
        _sourceBadge = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 3, 10, 4),
            Margin = new Thickness(0, 10, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _sourceText,
        };

        // Draggable Progress Bar
        _progressFill = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 0,
        };
        _progressThumb = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(-6, 0, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var progressTrack = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _progressHitArea = new Grid
        {
            Height = 24,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 18, 0, 0),
        };
        _progressHitArea.Children.Add(progressTrack);
        _progressHitArea.Children.Add(_progressFill);
        _progressHitArea.Children.Add(_progressThumb);
        _progressHitArea.MouseEnter += (_, _) => _progressThumb.Visibility = Visibility.Visible;
        _progressHitArea.MouseLeave += (_, _) => { if (!_isDraggingProgress) _progressThumb.Visibility = Visibility.Collapsed; };
        _progressHitArea.MouseLeftButtonDown += OnProgressDown;
        _progressHitArea.MouseMove += OnProgressMove;
        _progressHitArea.MouseLeftButtonUp += OnProgressUp;
        _progressHitArea.SizeChanged += (_, _) => UpdateProgressVisual();

        _elapsedText = new TextBlock
        {
            Text = "0:00",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _remainingText = new TextBlock
        {
            Text = "-0:00",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var timeRow = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        timeRow.Children.Add(_elapsedText);
        timeRow.Children.Add(_remainingText);

        // Vector Transport Controls (Prev, Play/Pause, Next, Loop)
        var prevBtn = MakeIconButton(
            "M6 5h2v14H6V5zm3.5 7L19 18V6l-9.5 6z",
            22,
            46,
            false,
            async () => await OpenPixelMediaService.Instance.PreviousAsync(),
            out _);

        var playBtn = MakeIconButton(
            "M8 5v14l11-7z",
            26,
            60,
            true,
            async () => await OpenPixelMediaService.Instance.PlayPauseAsync(),
            out _playPausePath);

        var nextBtn = MakeIconButton(
            "M16 5h2v14h-2V5zM5 18l9.5-6L5 6v12z",
            22,
            46,
            false,
            async () => await OpenPixelMediaService.Instance.NextAsync(),
            out _);

        _loopButton = MakeIconButton(
            "M7 7h10v3l4-4-4-4v3H5v6h2V7zm10 10H7v-3l-4 4 4 4v-3h12v-6h-2v4z",
            18,
            42,
            false,
            () =>
            {
                OpenPixelMediaService.Instance.LoopEnabled = !OpenPixelMediaService.Instance.LoopEnabled;
                UpdateLoopVisual();
                return Task.CompletedTask;
            },
            out _loopPath);
        _loopButton.Tag = "loop";
        _loopButton.ToolTip = "Loop current track";
        _loopButton.MouseLeave += (_, _) => UpdateLoopVisual();
        UpdateLoopVisual();

        var transportRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 0),
        };
        transportRow.Children.Add(prevBtn);
        transportRow.Children.Add(playBtn);
        transportRow.Children.Add(nextBtn);
        transportRow.Children.Add(_loopButton);

        _leftPanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 380,
            Margin = new Thickness(36, 24, 24, 24),
        };
        _leftPanel.Children.Add(_artCard);
        _leftPanel.Children.Add(_titleText);
        _leftPanel.Children.Add(_artistText);
        _leftPanel.Children.Add(_sourceBadge);
        _leftPanel.Children.Add(_progressHitArea);
        _leftPanel.Children.Add(timeRow);
        _leftPanel.Children.Add(transportRow);

        // Right / Bottom Lyrics Panel
        _topPad = new Border { Height = 260 };
        _bottomPad = new Border { Height = 260 };
        _lyricsStatusText = new TextBlock
        {
            Text = "Waiting for playback…",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Left,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16, 40, 16, 20),
        };
        _lyricsStack = new StackPanel();
        _lyricsStack.Children.Add(_topPad);
        _lyricsStack.Children.Add(_lyricsStatusText);
        _lyricsStack.Children.Add(_bottomPad);

        _lyricsScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            PanningMode = PanningMode.VerticalOnly,
            Content = _lyricsStack,
            Margin = new Thickness(12, 32, 36, 32),
        };
        _lyricsScroll.PreviewMouseWheel += (_, e) =>
        {
            _manualScrollUntilUtc = DateTime.UtcNow.AddSeconds(3.2);
            double next = Math.Clamp(_lyricsScroll.VerticalOffset - e.Delta * 0.75, 0, _lyricsScroll.ScrollableHeight);
            _currentScrollOffset = next;
            _targetScrollOffset = next;
            _lyricsScroll.ScrollToVerticalOffset(next);
            e.Handled = true;
        };
        _lyricsScroll.SizeChanged += (_, _) =>
        {
            double pad = Math.Max(120, _lyricsScroll.ViewportHeight * 0.42);
            _topPad.Height = pad;
            _bottomPad.Height = pad;
            RecalculateLyricScrollTarget(snapImmediately: false);
        };

        _rightPanel = new Grid();
        _rightPanel.Children.Add(_lyricsScroll);

        root.Children.Add(_contentHost);

        // Top-right controls: Display switcher (when multi-monitor) + Close (Esc)
        var topBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 20, 24, 0),
        };

        _displayBtn = MakePillChromeButton($"Display {_screenIndex + 1}/{_screens.Length}");
        _displayBtn.Visibility = _screens.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        _displayBtn.Margin = new Thickness(0, 0, 10, 0);
        _displayBtn.Click += (_, _) =>
        {
            if (_screens.Length <= 1) return;
            _screenIndex = (_screenIndex + 1) % _screens.Length;
            _displayBtn.Content = $"Display {_screenIndex + 1}/{_screens.Length}";
            ApplyMonitorBounds();
        };

        var closeBtn = MakePillChromeButton("Close (Esc)");
        closeBtn.Click += (_, _) => Close();

        topBar.Children.Add(_displayBtn);
        topBar.Children.Add(closeBtn);
        root.Children.Add(topBar);

        Content = root;

        SizeChanged += (_, _) => UpdateResponsiveLayout();
        PreviewKeyDown += OnKeyDown;
        Closed += (_, _) =>
        {
            _tickTimer?.Stop();
            try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
        };

        _tickTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _tickTimer.Tick += OnTick;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyMonitorBounds();
        UpdateResponsiveLayout();
        _tickTimer.Start();
        _ = PollStateAsync();
    }

    private void ApplyMonitorBounds()
    {
        var screen = _screens[Math.Clamp(_screenIndex, 0, _screens.Length - 1)];
        double scale = Win32.GetScaleForScreen(screen);
        var b = screen.Bounds;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = b.Left / scale;
        Top = b.Top / scale;
        Width = b.Width / scale;
        Height = b.Height / scale;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, b.Left, b.Top, b.Width, b.Height, Win32.SWP_SHOWWINDOW);
        }
    }

    private void UpdateResponsiveLayout()
    {
        bool landscape = ActualWidth >= ActualHeight || ActualHeight <= 0;
        if (_lastIsLandscape == landscape && _contentHost.Children.Count > 0) return;
        _lastIsLandscape = landscape;

        _contentHost.Children.Clear();
        _contentHost.RowDefinitions.Clear();
        _contentHost.ColumnDefinitions.Clear();

        if (landscape)
        {
            _contentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.4, GridUnitType.Star) });
            _contentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.6, GridUnitType.Star) });
            Grid.SetColumn(_leftPanel, 0);
            Grid.SetRow(_leftPanel, 0);
            Grid.SetColumn(_rightPanel, 1);
            Grid.SetRow(_rightPanel, 0);

            _artCard.Width = 260;
            _artCard.Height = 260;
            _titleText.FontSize = 24;
            _artistText.FontSize = 15.5;
            _leftPanel.Margin = new Thickness(38, 24, 20, 24);
            _lyricsScroll.Margin = new Thickness(12, 56, 42, 36);
        }
        else
        {
            _contentHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _contentHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_leftPanel, 0);
            Grid.SetRow(_leftPanel, 0);
            Grid.SetColumn(_rightPanel, 0);
            Grid.SetRow(_rightPanel, 1);

            _artCard.Width = 148;
            _artCard.Height = 148;
            _titleText.FontSize = 20;
            _artistText.FontSize = 14;
            _leftPanel.Margin = new Thickness(24, 52, 24, 8);
            _lyricsScroll.Margin = new Thickness(24, 8, 24, 24);
        }

        _contentHost.Children.Add(_leftPanel);
        _contentHost.Children.Add(_rightPanel);

        foreach (var row in _lyricRows)
            row.Label.TextAlignment = landscape ? TextAlignment.Left : TextAlignment.Center;
        _lyricsStatusText.HorizontalAlignment = landscape ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        _lyricsStatusText.TextAlignment = landscape ? TextAlignment.Left : TextAlignment.Center;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Space:
                _ = TogglePlayPauseAsync();
                e.Handled = true;
                break;
            case Key.Left:
                _ = SeekRelativeAsync(-5);
                e.Handled = true;
                break;
            case Key.Right:
                _ = SeekRelativeAsync(5);
                e.Handled = true;
                break;
        }
    }

    private async Task TogglePlayPauseAsync()
    {
        await OpenPixelMediaService.Instance.PlayPauseAsync();
        await PollStateAsync();
    }

    private async Task SeekRelativeAsync(double deltaSec)
    {
        if (!_state.HasSession || !_state.CanSeek) return;
        double dur = _state.Duration.TotalSeconds;
        double target = Math.Max(0, _interpolatedSec + deltaSec);
        if (dur > 0) target = Math.Min(dur, target);
        _interpolatedSec = target;
        UpdateProgressVisual();
        await OpenPixelMediaService.Instance.SeekAsync(TimeSpan.FromSeconds(target));
    }

    private void OnTick(object sender, EventArgs e)
    {
        var nowUtc = DateTime.UtcNow;
        double dt = Math.Clamp((nowUtc - _lastFrameUtc).TotalSeconds, 0, 0.25);
        _lastFrameUtc = nowUtc;

        // Drift animated gradient orbs
        _animPhase += dt * 0.42;
        _glowPrimaryShift.X = Math.Sin(_animPhase) * 90;
        _glowPrimaryShift.Y = Math.Cos(_animPhase * 0.78) * 65;
        _glowSecondaryShift.X = Math.Cos(_animPhase * 0.65) * 95;
        _glowSecondaryShift.Y = Math.Sin(_animPhase * 0.85) * 75;

        // Smooth color transition
        if (_curPrimary != _targetPrimary || _curSecondary != _targetSecondary)
        {
            _curPrimary = LerpColor(_curPrimary, _targetPrimary, 0.08);
            _curSecondary = LerpColor(_curSecondary, _targetSecondary, 0.08);
            UpdateOrbBrush(_glowPrimaryBrush, _curPrimary, 0.72);
            UpdateOrbBrush(_glowSecondaryBrush, _curSecondary, 0.60);
        }

        // Interpolate playback position
        if (_state.HasSession && _state.IsPlaying && !_isDraggingProgress)
        {
            _interpolatedSec += dt;
            double dur = _state.Duration.TotalSeconds;
            if (dur > 0 && _interpolatedSec >= dur)
                _interpolatedSec = dur;

            if (OpenPixelMediaService.Instance.LoopEnabled && !_loopSeeking && _state.CanSeek && dur > 2.5 && _interpolatedSec >= dur - 0.65)
            {
                _loopSeeking = true;
                _interpolatedSec = 0;
                _ = LoopSeekZeroAsync();
            }
        }

        UpdateProgressVisual();
        UpdateActiveLyric();

        // Smooth scroll lyrics toward active line
        if (nowUtc >= _manualScrollUntilUtc && Math.Abs(_currentScrollOffset - _targetScrollOffset) > 0.35)
        {
            _currentScrollOffset += (_targetScrollOffset - _currentScrollOffset) * 0.18;
            _lyricsScroll.ScrollToVerticalOffset(_currentScrollOffset);
        }

        if ((nowUtc - _lastPollUtc).TotalSeconds >= 2.0)
            _ = PollStateAsync();
    }

    private async Task LoopSeekZeroAsync()
    {
        try { await OpenPixelMediaService.Instance.SeekAsync(TimeSpan.Zero); }
        catch { }
        finally { _loopSeeking = false; }
    }

    private async Task PollStateAsync()
    {
        if (_polling) return;
        _polling = true;
        _lastPollUtc = DateTime.UtcNow;
        try
        {
            var next = await OpenPixelMediaService.Instance.GetStateAsync();
            if (next != null) ApplyState(next);
        }
        catch { }
        finally { _polling = false; }
    }

    private void ApplyState(RichMediaState next)
    {
        bool trackChanged = !string.Equals(next.TrackKey, _currentTrackKey, StringComparison.Ordinal);
        _state = next;

        if (!next.HasSession)
        {
            _currentTrackKey = "";
            _titleText.Text = "Not Playing";
            _artistText.Text = "Play music in any media app";
            _sourceBadge.Visibility = Visibility.Collapsed;
            _artImage.Source = null;
            _artPlaceholder.Visibility = Visibility.Visible;
            _interpolatedSec = 0;
            _targetPrimary = Color.FromRgb(0x28, 0x4B, 0x9E);
            _targetSecondary = Color.FromRgb(0x6D, 0x28, 0xD9);
            SetLyricsList(Array.Empty<LyricLine>(), "Nothing is currently playing.");
            UpdatePlayPauseIcon(false);
            UpdateProgressVisual();
            return;
        }

        _titleText.Text = string.IsNullOrWhiteSpace(next.Title) ? "Unknown Track" : next.Title;
        _artistText.Text = string.IsNullOrWhiteSpace(next.Artist)
            ? (string.IsNullOrWhiteSpace(next.Album) ? "Unknown Artist" : next.Album)
            : (string.IsNullOrWhiteSpace(next.Album) ? next.Artist : $"{next.Artist} — {next.Album}");

        if (!string.IsNullOrWhiteSpace(next.SourceAppName))
        {
            _sourceText.Text = next.SourceAppName.ToUpperInvariant();
            _sourceBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _sourceBadge.Visibility = Visibility.Collapsed;
        }

        if (next.AlbumArt != null)
        {
            _artImage.Source = next.AlbumArt;
            _artPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            _artImage.Source = null;
            _artPlaceholder.Visibility = Visibility.Visible;
        }

        _targetPrimary = NormalizeGlowColor(next.DominantColor, Color.FromRgb(0x28, 0x4B, 0x9E));
        _targetSecondary = NormalizeGlowColor(next.SecondaryColor, Color.FromRgb(0x6D, 0x28, 0xD9));

        UpdatePlayPauseIcon(next.IsPlaying);
        UpdateLoopVisual();

        if (!_isDraggingProgress)
        {
            double posSec = next.Position.TotalSeconds;
            if (next.IsPlaying)
            {
                DateTimeOffset updated = next.TimelineUpdatedAt;
                if (updated != default)
                {
                    double age = (DateTimeOffset.Now - updated).TotalSeconds;
                    if (age > 0 && age < 300) posSec += age;
                }
            }
            double dur = next.Duration.TotalSeconds;
            if (dur > 0) posSec = Math.Clamp(posSec, 0, dur);
            else posSec = Math.Max(0, posSec);

            if (trackChanged || Math.Abs(posSec - _interpolatedSec) > 1.2 || !next.IsPlaying)
                _interpolatedSec = posSec;
        }

        if (trackChanged)
        {
            _currentTrackKey = next.TrackKey ?? "";
            _ = FetchLyricsForTrackAsync(next);
        }

        UpdateProgressVisual();
    }

    private async Task FetchLyricsForTrackAsync(RichMediaState track)
    {
        try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;

        _lyricsLoading = true;
        SetLyricsList(Array.Empty<LyricLine>(), "Searching synced lyrics…");

        try
        {
            var lines = await OpenPixelMediaService.Instance.GetLyricsAsync(track, ct);
            if (ct.IsCancellationRequested) return;
            _lyricsLoading = false;

            if (lines == null || lines.Count == 0)
                SetLyricsList(Array.Empty<LyricLine>(), "No synced lyrics found for this track.");
            else
                SetLyricsList(lines, null);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested)
            {
                _lyricsLoading = false;
                SetLyricsList(Array.Empty<LyricLine>(), "Could not load lyrics.");
            }
        }
    }

    private void SetLyricsList(IReadOnlyList<LyricLine> lines, string statusMessage)
    {
        _lyrics = lines ?? Array.Empty<LyricLine>();
        _lyricRows.Clear();
        _activeLyricIndex = -1;

        _lyricsStack.Children.Clear();
        _lyricsStack.Children.Add(_topPad);

        if (_lyrics.Count == 0)
        {
            _lyricsStatusText.Text = statusMessage ?? (_lyricsLoading ? "Searching synced lyrics…" : "No synced lyrics.");
            _lyricsStatusText.Visibility = Visibility.Visible;
            _lyricsStack.Children.Add(_lyricsStatusText);
        }
        else
        {
            _lyricsStatusText.Visibility = Visibility.Collapsed;
            bool landscape = _lastIsLandscape ?? true;
            foreach (var line in _lyrics)
            {
                var tb = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(line.Text) ? "•••" : line.Text,
                    FontSize = 21,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    Opacity = 0.32,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = landscape ? TextAlignment.Left : TextAlignment.Center,
                };
                double ts = line.TimestampSec;
                var border = new Border
                {
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(14, 10, 14, 10),
                    Margin = new Thickness(0, 4, 0, 4),
                    Background = Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    Child = tb,
                };
                border.MouseEnter += (_, _) =>
                {
                    border.Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
                };
                border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
                border.MouseLeftButtonUp += async (_, _) =>
                {
                    _interpolatedSec = ts;
                    _manualScrollUntilUtc = DateTime.MinValue;
                    UpdateProgressVisual();
                    UpdateActiveLyric();
                    if (_state.CanSeek)
                        await OpenPixelMediaService.Instance.SeekAsync(TimeSpan.FromSeconds(ts));
                };

                _lyricRows.Add(new LyricRow { Container = border, Label = tb, TimestampSec = ts });
                _lyricsStack.Children.Add(border);
            }
        }

        _lyricsStack.Children.Add(_bottomPad);
        UpdateActiveLyric(snapImmediately: true);
    }

    private void UpdateActiveLyric(bool snapImmediately = false)
    {
        if (_lyrics.Count == 0 || _lyricRows.Count == 0) return;

        int idx = OpenPixelMediaService.GetActiveLyricIndex(_lyrics, _interpolatedSec);
        if (idx == _activeLyricIndex && !snapImmediately) return;
        _activeLyricIndex = idx;

        for (int i = 0; i < _lyricRows.Count; i++)
        {
            var tb = _lyricRows[i].Label;
            int dist = idx < 0 ? 99 : Math.Abs(i - idx);
            if (i == idx)
            {
                tb.FontSize = 28;
                tb.FontWeight = FontWeights.Bold;
                tb.Opacity = 1.0;
            }
            else if (dist == 1)
            {
                tb.FontSize = 21;
                tb.FontWeight = FontWeights.SemiBold;
                tb.Opacity = 0.54;
            }
            else if (dist == 2)
            {
                tb.FontSize = 20;
                tb.FontWeight = FontWeights.Medium;
                tb.Opacity = 0.34;
            }
            else
            {
                tb.FontSize = 19.5;
                tb.FontWeight = FontWeights.Medium;
                tb.Opacity = 0.22;
            }
        }

        RecalculateLyricScrollTarget(snapImmediately);
    }

    private void RecalculateLyricScrollTarget(bool snapImmediately)
    {
        if (_activeLyricIndex < 0 || _activeLyricIndex >= _lyricRows.Count) return;
        var row = _lyricRows[_activeLyricIndex].Container;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_lyricsScroll.ViewportHeight <= 0) return;
            try
            {
                var pt = row.TransformToAncestor(_lyricsStack).Transform(new Point(0, 0));
                double centerY = pt.Y + row.ActualHeight * 0.5;
                double target = centerY - _lyricsScroll.ViewportHeight * 0.44;
                _targetScrollOffset = Math.Clamp(target, 0, _lyricsScroll.ScrollableHeight);
                if (snapImmediately)
                {
                    _currentScrollOffset = _targetScrollOffset;
                    _lyricsScroll.ScrollToVerticalOffset(_currentScrollOffset);
                }
            }
            catch { }
        }));
    }

    private void OnProgressDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.HasSession || _state.Duration <= TimeSpan.Zero || !_state.CanSeek) return;
        _isDraggingProgress = true;
        _progressHitArea.CaptureMouse();
        UpdateDragFromMouse(e.GetPosition(_progressHitArea).X);
    }

    private void OnProgressMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingProgress) return;
        UpdateDragFromMouse(e.GetPosition(_progressHitArea).X);
    }

    private async void OnProgressUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingProgress) return;
        _isDraggingProgress = false;
        _progressHitArea.ReleaseMouseCapture();
        UpdateDragFromMouse(e.GetPosition(_progressHitArea).X);
        double targetSec = _dragRatio * _state.Duration.TotalSeconds;
        _interpolatedSec = targetSec;
        UpdateProgressVisual();
        await OpenPixelMediaService.Instance.SeekAsync(TimeSpan.FromSeconds(targetSec));
    }

    private void UpdateDragFromMouse(double x)
    {
        double w = Math.Max(1, _progressHitArea.ActualWidth);
        _dragRatio = Math.Clamp(x / w, 0, 1);
        _interpolatedSec = _dragRatio * _state.Duration.TotalSeconds;
        UpdateProgressVisual();
    }

    private void UpdateProgressVisual()
    {
        double w = _progressHitArea.ActualWidth;
        double dur = _state.Duration.TotalSeconds;
        double ratio = _isDraggingProgress
            ? _dragRatio
            : (dur > 0 ? Math.Clamp(_interpolatedSec / dur, 0, 1) : 0);

        if (w > 0)
        {
            double fillW = w * ratio;
            _progressFill.Width = fillW;
            _progressThumb.Margin = new Thickness(Math.Clamp(fillW - 6, 0, Math.Max(0, w - 12)), 0, 0, 0);
        }

        double shownPos = Math.Max(0, _interpolatedSec);
        _elapsedText.Text = FormatTime(shownPos);
        double rem = dur > 0 ? Math.Max(0, dur - shownPos) : 0;
        _remainingText.Text = "-" + FormatTime(rem);
    }

    private void UpdatePlayPauseIcon(bool isPlaying)
    {
        _playPausePath.Data = Geometry.Parse(isPlaying
            ? "M6 5h4v14H6V5zm8 0h4v14h-4V5z"
            : "M8 5v14l11-7z");
    }

    private void UpdateLoopVisual()
    {
        bool loop = OpenPixelMediaService.Instance.LoopEnabled;
        _loopButton.Background = new SolidColorBrush(loop
            ? Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)
            : Colors.Transparent);
        _loopPath.Opacity = loop ? 1.0 : 0.65;
    }

    private static string FormatTime(double sec)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private static Border MakeIconButton(string pathData, double iconSize, double boxSize, bool primary, Func<Task> onClick, out Path iconPath)
    {
        var path = new Path
        {
            Data = Geometry.Parse(pathData),
            Fill = primary ? Brushes.Black : Brushes.White,
            Width = iconSize,
            Height = iconSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconPath = path;

        var normalBg = primary
            ? new SolidColorBrush(Colors.White)
            : new SolidColorBrush(Colors.Transparent);
        var hoverBg = primary
            ? new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xEE))
            : new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));

        var btn = new Border
        {
            Width = boxSize,
            Height = boxSize,
            CornerRadius = new CornerRadius(boxSize / 2),
            Background = normalBg,
            Margin = new Thickness(8, 0, 8, 0),
            Cursor = Cursors.Hand,
            Child = path,
        };
        btn.MouseEnter += (_, _) => btn.Background = hoverBg;
        btn.MouseLeave += (_, _) =>
        {
            if (btn.Tag as string != "loop")
                btn.Background = normalBg;
        };
        btn.MouseLeftButtonUp += async (_, _) =>
        {
            try { await onClick(); } catch { }
        };
        return btn;
    }

    private static Button MakePillChromeButton(string text)
    {
        var btn = new Button
        {
            Content = text,
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Padding = new Thickness(14, 7, 14, 7),
            Cursor = Cursors.Hand,
            Focusable = false,
        };

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bd";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(14));
        bd.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)));
        bd.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)));
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF)), "Bd"));
        tpl.Triggers.Add(hover);

        btn.Template = tpl;
        return btn;
    }

    private static RadialGradientBrush MakeOrbBrush(Color c, double peakAlpha)
    {
        var b = new RadialGradientBrush();
        UpdateOrbBrush(b, c, peakAlpha);
        return b;
    }

    private static void UpdateOrbBrush(RadialGradientBrush brush, Color c, double peakAlpha)
    {
        byte a1 = (byte)Math.Clamp(peakAlpha * 255, 0, 255);
        byte a2 = (byte)Math.Clamp(peakAlpha * 110, 0, 255);
        brush.GradientStops.Clear();
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(a1, c.R, c.G, c.B), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(a2, c.R, c.G, c.B), 0.45));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
    }

    private static Color NormalizeGlowColor(Color c, Color fallback)
    {
        if (c.A < 10) return fallback;
        int sum = c.R + c.G + c.B;
        if (sum < 45) return fallback;
        return c;
    }

    private static Color LerpColor(Color a, Color b, double t)
    {
        byte r = (byte)Math.Clamp(a.R + (b.R - a.R) * t, 0, 255);
        byte g = (byte)Math.Clamp(a.G + (b.G - a.G) * t, 0, 255);
        byte bl = (byte)Math.Clamp(a.B + (b.B - a.B) * t, 0, 255);
        return Color.FromRgb(r, g, bl);
    }
}
