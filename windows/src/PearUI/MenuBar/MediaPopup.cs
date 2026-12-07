using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using PearUI.Core;
using PearUI.Native;
using PearUI.OpenPixel;
using PearUI.Shell;
using PearUI.Themes;

namespace PearUI.MenuBar;

/// <summary>
/// OpenPixel Hub popup: sleek notch-inspired 7-tab command center featuring
/// Music + Synced Lyrics, Per-App Audio Mixer, Inline Terminal, Local AI + Token Monitor,
/// GitHub Contributions, Focus Timer + System Stats + Reminders, and Desktop Tools.
/// </summary>
public sealed class MediaPopup : BarPopup
{
    private enum HubTab
    {
        Music,
        Mixer,
        Terminal,
        AI,
        GitHub,
        Focus,
        Shelf,
        Tools
    }

    private static readonly (HubTab Tab, string Title, string Glyph)[] TabDefs =
    {
        (HubTab.Music, "Music", "\uE8D6"),
        (HubTab.Mixer, "Mixer", "\uE9E9"),
        (HubTab.Terminal, "Terminal", "\uE756"),
        (HubTab.AI, "AI", "\uE99A"),
        (HubTab.GitHub, "GitHub", "\uE943"),
        (HubTab.Focus, "Focus", "\uE916"),
        (HubTab.Shelf, "File Hub (Prateleira)", "\uE8B7"),
        (HubTab.Tools, "Tools", "\uE90F"),
    };

    private static readonly string[] ProgressStyles = { "Wave", "Pixels", "SongShape", "Simple" };

    // Shared inline terminal state so CWD, output, and history persist across popup openings
    private static readonly InlineTerminalService SharedTerminal = new();
    private static readonly StringBuilder SharedTerminalOutput = new();
    private static readonly List<string> SharedTerminalHistory = new();

    // OpenPixel Notch Palette
    private static readonly Brush ShellBg = FrozenBrush(0xF2, 0x0A, 0x0A, 0x0D);
    private static readonly Brush ShellBorder = FrozenBrush(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Brush CardBg = FrozenBrush(0xFF, 0x16, 0x16, 0x18);
    private static readonly Brush CardHoverBg = FrozenBrush(0xFF, 0x1E, 0x1E, 0x22);
    private static readonly Brush SurfaceBg = FrozenBrush(0xFF, 0x15, 0x15, 0x17);
    private static readonly Brush CardBorder = FrozenBrush(0x1E, 0xFF, 0xFF, 0xFF);
    private static readonly Brush InputBorder = FrozenBrush(0x22, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PillBg = FrozenBrush(0x18, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PillHoverBg = FrozenBrush(0x2A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush CircleBtnBg = FrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush CircleBtnHoverBg = FrozenBrush(0x2E, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DarkPillFg = FrozenBrush(0xFF, 0x11, 0x11, 0x13);
    private static readonly Brush AccentBlue = FrozenBrush(0xFF, 0x0A, 0x84, 0xFF);
    private static readonly Brush BrightBlue = FrozenBrush(0xFF, 0x56, 0xA8, 0xFF);
    private static readonly Brush GreenDotBrush = FrozenBrush(0xFF, 0x22, 0xC5, 0x5E);
    private static readonly Brush TextPrimary = Brushes.White;
    private static readonly Brush TextSecondary = FrozenBrush(0xB8, 0xFF, 0xFF, 0xFF);
    private static readonly Brush TextMuted = FrozenBrush(0x78, 0xFF, 0xFF, 0xFF);
    private static readonly Brush TextSubtle = FrozenBrush(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Brush TextTime = FrozenBrush(0xA8, 0xFF, 0xFF, 0xFF);
    private static readonly Brush TrackLineBrush = FrozenBrush(0x33, 0xFF, 0xFF, 0xFF);
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Segoe UI");

    private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<HubTab, (Border Hit, TextBlock Icon, Ellipse Dot)> _tabItems = new();
    private readonly Dictionary<HubTab, UIElement> _tabViews = new();
    private readonly Grid _tabHost = new();
    private HubTab _activeTab = HubTab.Music;

    // Cancellation tokens for async background tasks
    private CancellationTokenSource _lyricsCts;
    private CancellationTokenSource _terminalCts;
    private CancellationTokenSource _aiCts;
    private CancellationTokenSource _githubCts;

    // ---- Shell & Full-bleed Album Backdrop ----
    private readonly Border _shellBorder;
    private Grid _backdropLayer;
    private Image _backdropArtImage;
    private Border _backdropColorGrad;

    // ---- Tab 1: Music ----
    private Image _artImage;
    private TextBlock _artPlaceholder;
    private Border _sourceAppBadge;
    private Image _sourceAppIcon;
    private TextBlock _titleText;
    private TextBlock _artistText;
    private Border _prevBtn;
    private Border _playBtn;
    private Border _nextBtn;
    private TextBlock _playGlyph;
    private Grid _progressHost;
    private Canvas _progressCanvas;
    private TextBlock _elapsedText;
    private TextBlock _remainingText;
    private Border _masterMuteBtn;
    private TextBlock _masterMuteGlyph;
    private ThinTrackSlider _musicVolSlider;
    private bool _updatingMusicVol;
    private Border _loopPill;
    private TextBlock _loopLabel;
    private Border _styleCycleBtn;
    private Border _paletteToggle;
    private Border _lyricsToggle;
    private Border _lyricsHost;
    private ScrollViewer _lyricsScroll;
    private StackPanel _lyricsStack;
    private readonly List<(Border Row, TextBlock Text, double TimestampSec)> _lyricRows = new();
    private int _activeLyricIndex = -1;
    private bool _inlineLyricsExpanded;
    private bool _lyricsLoading;

    private RichMediaState _mediaState = new();
    private string _currentTrackKey = "";
    private IReadOnlyList<LyricLine> _lyrics = Array.Empty<LyricLine>();
    private double[] _songShapeHeights = CreateSongShape("");
    private TimeSpan _interpolatedPos;
    private TimeSpan _duration;
    private DateTime _posStamp = DateTime.UtcNow;
    private bool _isPlaying;
    private bool _canSeek;
    private bool _isDraggingProgress;
    private double _wavePhase;
    private int _pollCounter;
    private bool _pollingMedia;

    // ---- Tab 2: Mixer ----
    private ThinTrackSlider _mixerMasterSlider;
    private Border _mixerMuteBtn;
    private TextBlock _mixerMuteGlyph;
    private TextBlock _mixerVolPct;
    private StackPanel _brightnessPanel;
    private ThinTrackSlider _brightnessSlider;
    private TextBlock _brightnessPct;
    private Border _darkModeChip;
    private Border _dndChip;
    private Border _easySnapChip;
    private Border _radialChip;
    private StackPanel _appMixerList;
    private bool _updatingMixerControls;
    private bool _brightnessLoaded;

    // ---- Tab 3: Terminal ----
    private TextBlock _termCwdText;
    private Border _termCwdPill;
    private TextBox _termOutputBox;
    private TextBox _termInputBox;
    private Border _termRunBtn;
    private TextBlock _termRunLabel;
    private int _termHistoryIndex = -1;
    private bool _termBusy;

    // ---- Tab 4: AI ----
    private WrapPanel _aiToolsBar;
    private TextBlock _aiTodayTokens;
    private TextBlock _aiWeekTokens;
    private TextBlock _aiModelsText;
    private TextBox _aiPromptBox;
    private Border _aiAskBtn;
    private TextBlock _aiAskLabel;
    private TextBox _aiResponseBox;
    private string _preferredAiTool;
    private bool _aiLoaded;
    private bool _aiBusy;

    // ---- Tab 5: GitHub ----
    private readonly GitHubContribService _githubService = new();
    private TextBlock _ghUserYearText;
    private Border _ghUserEditRow;
    private TextBox _ghUserBox;
    private TextBlock _ghYearText;
    private Border _ghNextYearBtn;
    private TextBlock _ghStatTotal;
    private TextBlock _ghStatTotalLabel;
    private TextBlock _ghStatToday;
    private TextBlock _ghStatStreak;
    private TextBlock _ghStatLongest;
    private TextBlock _ghStatusText;
    private Canvas _ghGraphCanvas;
    private string _ghUsername = "";
    private int _ghYear = DateTime.Now.Year;
    private bool _ghLoaded;

    // ---- Tab 6: Focus ----
    private TextBlock _pomodoroReadout;
    private Border _pomodoroStartBtn;
    private TextBlock _pomodoroStartText;
    private TextBlock _cpuText;
    private Border _cpuBarFill;
    private TextBlock _ramText;
    private Border _ramBarFill;
    private TextBlock _ramOptimizeStatus;
    private UniformGrid _wellnessRows;
    private int _wellnessTestIndex;
    private static readonly string[] WellnessTestIds = { "water", "posture", "eyes", "stretch" };
    private TextBox _reminderInput;
    private StackPanel _remindersList;

    // ---- Tab 7: Shelf (File Hub) ----
    private Border _shelfCard;
    private TextBlock _shelfCountText;
    private Border _shelfDragAllBtn;
    private Border _shelfClearBtn;
    private StackPanel _shelfList;
    private TextBlock _shelfEmptyHint;
    private bool _draggingShelfOut;

    // ---- Tab 8: Tools ----
    private Border _easySnapTrack;
    private Border _easySnapThumb;
    private readonly Dictionary<string, (Border Pill, TextBlock Label)> _easySnapPresetPills = new();

    public MediaPopup(string initialTab = null) : base(500)
    {
        FallbackCornerRadius = 22;
        WrapContent = false;

        _ghUsername = GitHubContribService.DetectDefaultUsername();

        BuildBackdropLayer();
        var tabBar = BuildTabBar();

        _tabViews[HubTab.Music] = BuildMusicTab();
        _tabViews[HubTab.Mixer] = BuildMixerTab();
        _tabViews[HubTab.Terminal] = BuildTerminalTab();
        _tabViews[HubTab.AI] = BuildAiTab();
        _tabViews[HubTab.GitHub] = BuildGitHubTab();
        _tabViews[HubTab.Focus] = BuildFocusTab();
        _tabViews[HubTab.Shelf] = BuildShelfTab();
        _tabViews[HubTab.Tools] = BuildToolsTab();

        foreach (var (tab, view) in _tabViews)
        {
            view.Visibility = tab == _activeTab ? Visibility.Visible : Visibility.Collapsed;
            _tabHost.Children.Add(view);
        }

        var foregroundStack = new StackPanel();
        foregroundStack.Children.Add(tabBar);
        foregroundStack.Children.Add(_tabHost);

        var shellGrid = new Grid();
        shellGrid.Children.Add(_backdropLayer);
        shellGrid.Children.Add(foregroundStack);

        _shellBorder = new Border
        {
            CornerRadius = new CornerRadius(22),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            BorderBrush = ShellBorder,
            Background = ShellBg,
            Child = shellGrid,
        };

        Content = _shellBorder;

        UpdateTabStyles();

        _tickTimer.Tick += OnTick;
        Closed += OnPopupClosed;
        ApplyMediaState(new RichMediaState { HasSession = false });

        if (!string.IsNullOrWhiteSpace(initialTab) &&
            Enum.TryParse<HubTab>(initialTab.Trim(), ignoreCase: true, out var requestedTab))
        {
            SwitchTab(requestedTab);
        }
    }

    public void ShowCenteredUnderIsland(System.Windows.Forms.Screen screen, double islandBottomDip)
    {
        screen ??= System.Windows.Forms.Screen.PrimaryScreen;
        if (screen == null) return;
        double s = Win32.GetScaleForScreen(screen);
        if (s <= 0) s = 1.0;
        int centerX = screen.Bounds.Left + screen.Bounds.Width / 2;
        int topY = (int)Math.Round((islandBottomDip + 6) * s);
        ShowAt(centerX, topY, centered: true);
    }

    protected override Color GlassTint => Color.FromArgb(0x20, 0x0A, 0x0A, 0x0D);

    protected override void ApplyGlass()
    {
        base.ApplyGlass();
        Backdrop.SetCorners(Handle, round: true, border: null);
    }

    protected override async void OnShown()
    {
        SystemStatus.MediaChanged += OnMediaChanged;
        FocusTimerService.Instance.Tick += OnFocusTick;
        IslandShelfService.Instance.Changed += OnShelfServiceChanged;
        OnFocusTick();
        if (_activeTab == HubTab.Focus)
        {
            UpdateSystemStats();
            RefreshWellnessCard();
            RefreshRemindersList();
        }
        else if (_activeTab == HubTab.Shelf)
        {
            RefreshShelfTab();
        }
        _tickTimer.Start();
        await PollMediaAsync();
        RefreshMasterAudio();
    }

    private void OnPopupClosed(object sender, EventArgs e)
    {
        _tickTimer.Stop();
        SystemStatus.MediaChanged -= OnMediaChanged;
        FocusTimerService.Instance.Tick -= OnFocusTick;
        IslandShelfService.Instance.Changed -= OnShelfServiceChanged;
        CancelToken(ref _lyricsCts);
        CancelToken(ref _terminalCts);
        CancelToken(ref _aiCts);
        CancelToken(ref _githubCts);
    }

    private void OnMediaChanged() => Dispatcher.BeginInvoke(async () =>
    {
        if (!_isDraggingProgress && (IsLoaded || IsVisible))
            await PollMediaAsync();
    });

    // =========================================================================
    // Full-Bleed Dynamic Album Backdrop (behind Tab Bar + Music Tab)
    // =========================================================================

    private void BuildBackdropLayer()
    {
        _backdropArtImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0.55,
            Margin = new Thickness(-28),
            IsHitTestVisible = false,
            Effect = new BlurEffect { Radius = 36, KernelType = KernelType.Gaussian },
        };
        RenderOptions.SetBitmapScalingMode(_backdropArtImage, BitmapScalingMode.LowQuality);

        var ribs = new UniformGrid { Rows = 1, Columns = 6, IsHitTestVisible = false };
        for (int i = 0; i < 6; i++)
        {
            ribs.Children.Add(new Border
            {
                Background = i % 2 == 0
                    ? FrozenBrush(0x0D, 0xFF, 0xFF, 0xFF)
                    : FrozenBrush(0x0A, 0x00, 0x00, 0x00),
            });
        }

        _backdropColorGrad = new Border { IsHitTestVisible = false };

        var vignette = new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush(
                Color.FromArgb(0x44, 0x00, 0x00, 0x00),
                Color.FromArgb(0xA8, 0x06, 0x06, 0x08),
                90),
        };

        _backdropLayer = new Grid { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        _backdropLayer.Children.Add(_backdropArtImage);
        _backdropLayer.Children.Add(ribs);
        _backdropLayer.Children.Add(_backdropColorGrad);
        _backdropLayer.Children.Add(vignette);
    }

    private void UpdateBackdropLayer()
    {
        bool show = _activeTab == HubTab.Music &&
                    SettingsStore.Current.OpenPixelAlbumBackdrop &&
                    _mediaState.HasSession;

        if (show)
        {
            _backdropArtImage.Source = _mediaState.AlbumArt;
            var dom = _mediaState.DominantColor;
            var sec = _mediaState.SecondaryColor;
            _backdropColorGrad.Background = new LinearGradientBrush(
                Color.FromArgb(0x80, dom.R, dom.G, dom.B),
                Color.FromArgb(0xC7, sec.R, sec.G, sec.B),
                35);
            _backdropLayer.Visibility = Visibility.Visible;
        }
        else
        {
            _backdropArtImage.Source = null;
            _backdropLayer.Visibility = Visibility.Collapsed;
        }
    }

    // =========================================================================
    // Top Tab Bar (Pure 14px Segoe Fluent Icons + 3.5px Active Dot)
    // =========================================================================

    private StackPanel BuildTabBar()
    {
        var strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 6),
        };

        foreach (var (tab, title, glyph) in TabDefs)
        {
            var icon = new TextBlock
            {
                Text = glyph,
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = TextMuted,
            };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

            var dot = new Ellipse
            {
                Width = 3.5,
                Height = 3.5,
                Fill = TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0),
                Opacity = 0,
            };

            var inner = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            inner.Children.Add(icon);
            inner.Children.Add(dot);

            var hit = new Border
            {
                Width = 28,
                Height = 26,
                Margin = new Thickness(4, 0, 4, 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = title,
                Child = inner,
            };

            var captured = tab;
            hit.MouseEnter += (_, _) =>
            {
                if (_activeTab != captured)
                    icon.Foreground = FrozenBrush(0xCC, 0xFF, 0xFF, 0xFF);
            };
            hit.MouseLeave += (_, _) =>
            {
                if (_activeTab != captured)
                    icon.Foreground = TextMuted;
            };
            hit.MouseLeftButtonUp += (_, _) => SwitchTab(captured);

            _tabItems[tab] = (hit, icon, dot);
            strip.Children.Add(hit);
        }

        strip.PreviewMouseWheel += (_, e) =>
        {
            int idx = Array.FindIndex(TabDefs, t => t.Tab == _activeTab);
            int delta = e.Delta > 0 ? -1 : 1;
            int next = (idx + delta + TabDefs.Length) % TabDefs.Length;
            SwitchTab(TabDefs[next].Tab);
            e.Handled = true;
        };

        return strip;
    }

    private void SwitchTab(HubTab tab)
    {
        if (_activeTab == tab) return;
        _activeTab = tab;

        foreach (var (t, view) in _tabViews)
            view.Visibility = t == tab ? Visibility.Visible : Visibility.Collapsed;

        UpdateTabStyles();
        UpdateBackdropLayer();

        Width = tab is HubTab.Terminal or HubTab.GitHub ? 600 : 500;
        AdjustPopupBounds();

        switch (tab)
        {
            case HubTab.Music:
                RefreshMasterAudio();
                _ = PollMediaAsync();
                break;
            case HubTab.Mixer:
                RefreshMixerTab();
                break;
            case HubTab.Terminal:
                UpdateTerminalCwd();
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _termInputBox.Focus());
                break;
            case HubTab.AI:
                if (!_aiLoaded) _ = LoadAiTabAsync();
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _aiPromptBox.Focus());
                break;
            case HubTab.GitHub:
                if (!_ghLoaded) _ = LoadGitHubAsync();
                break;
            case HubTab.Focus:
                OnFocusTick();
                UpdateSystemStats();
                RefreshRemindersList();
                break;
            case HubTab.Tools:
                RefreshToolsTab();
                break;
        }
    }

    private void UpdateTabStyles()
    {
        foreach (var (tab, (_, icon, dot)) in _tabItems)
        {
            bool active = tab == _activeTab;
            icon.Foreground = active ? TextPrimary : TextMuted;
            dot.Opacity = active ? 1.0 : 0.0;
        }
    }

    private void AdjustPopupBounds()
    {
        if (Content is not UIElement root) return;
        root.Measure(new Size(Width, double.PositiveInfinity));
        double h = Math.Ceiling(root.DesiredSize.Height);
        if (h > 0) Height = h;

        if (!IsLoaded || Handle == IntPtr.Zero) return;
        double scale = Win32.GetScaleForWindow(Handle);
        if (scale <= 0) scale = 1.0;

        var centerPx = new System.Drawing.Point(
            (int)Math.Round((Left + Width * 0.5) * scale),
            (int)Math.Round((Top + Height * 0.5) * scale));
        var wa = System.Windows.Forms.Screen.FromPoint(centerPx).WorkingArea;
        double waL = wa.Left / scale, waR = wa.Right / scale, waT = wa.Top / scale, waB = wa.Bottom / scale;

        if (Left + Width > waR - 8) Left = Math.Max(waL + 8, waR - Width - 8);
        if (Left < waL + 8) Left = waL + 8;
        if (Top + Height > waB - 4) Top = Math.Max(waT + 4, waB - Height - 4);
    }

    // =========================================================================
    // Tab 1: Music (OpenPixel Notch Player + Inline Synced Lyrics)
    // =========================================================================

    private UIElement BuildMusicTab()
    {
        // Main Horizontal Row: 64x64 cover + Title/Artist + Bare Transport Controls
        _artPlaceholder = new TextBlock
        {
            Text = "\uE8D6",
            FontSize = 24,
            Foreground = TextMuted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _artPlaceholder.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _artImage = new Image { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_artImage, BitmapScalingMode.HighQuality);

        var artClip = new Border
        {
            Width = 64,
            Height = 64,
            CornerRadius = new CornerRadius(11),
            ClipToBounds = true,
            Background = FrozenBrush(0x16, 0xFF, 0xFF, 0xFF),
            Child = new Grid { Children = { _artPlaceholder, _artImage } },
        };

        _sourceAppIcon = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_sourceAppIcon, BitmapScalingMode.HighQuality);
        _sourceAppBadge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(2.5),
            Background = FrozenBrush(0xE0, 0x14, 0x14, 0x16),
            BorderBrush = FrozenBrush(0x40, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -4, -4),
            Visibility = Visibility.Collapsed,
            Child = _sourceAppIcon,
        };

        var artHost = new Grid
        {
            Width = 64,
            Height = 64,
            VerticalAlignment = VerticalAlignment.Center,
        };
        artHost.Children.Add(artClip);
        artHost.Children.Add(_sourceAppBadge);

        _titleText = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _artistText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = TextSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var metaStack = new StackPanel
        {
            Margin = new Thickness(14, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        metaStack.Children.Add(_titleText);
        metaStack.Children.Add(_artistText);

        _prevBtn = MakeBareTransportBtn("\uE892", 16, null, async () =>
        {
            await OpenPixelMediaService.Instance.PreviousAsync();
            await Task.Delay(150);
            await PollMediaAsync();
        });
        _playBtn = MakeBareTransportBtn("\uE768", 22, tb => _playGlyph = tb, async () =>
        {
            await OpenPixelMediaService.Instance.PlayPauseAsync();
            await Task.Delay(120);
            await PollMediaAsync();
        });
        _nextBtn = MakeBareTransportBtn("\uE893", 16, null, async () =>
        {
            await OpenPixelMediaService.Instance.NextAsync();
            await Task.Delay(150);
            await PollMediaAsync();
        });

        var transportRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        transportRow.Children.Add(_prevBtn);
        transportRow.Children.Add(_playBtn);
        transportRow.Children.Add(_nextBtn);

        var mainRow = new Grid { Margin = new Thickness(18, 6, 18, 12) };
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainRow.Children.Add(artHost);
        Grid.SetColumn(metaStack, 1);
        mainRow.Children.Add(metaStack);
        Grid.SetColumn(transportRow, 2);
        mainRow.Children.Add(transportRow);

        // Sleek Progress Bar (Height = 18)
        _progressCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        _progressHost = new Grid
        {
            Height = 18,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Margin = new Thickness(18, 0, 18, 6),
        };
        _progressHost.Children.Add(_progressCanvas);
        _progressHost.SizeChanged += (_, _) => RedrawProgressVisual();
        _progressHost.MouseLeftButtonDown += (_, e) =>
        {
            if (!_canSeek || _duration <= TimeSpan.Zero) return;
            _isDraggingProgress = true;
            _progressHost.CaptureMouse();
            SeekPreview(e);
        };
        _progressHost.MouseMove += (_, e) => { if (_isDraggingProgress) SeekPreview(e); };
        _progressHost.MouseLeftButtonUp += async (_, e) =>
        {
            if (!_isDraggingProgress) return;
            _isDraggingProgress = false;
            _progressHost.ReleaseMouseCapture();
            SeekPreview(e);
            await OpenPixelMediaService.Instance.SeekAsync(_interpolatedPos);
        };

        // Compact Bottom Controls Row (3-column Grid: Auto | * | Auto)
        _elapsedText = new TextBlock
        {
            FontSize = 11,
            FontFamily = MonoFont,
            Foreground = TextTime,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _remainingText = new TextBlock
        {
            FontSize = 11,
            FontFamily = MonoFont,
            Foreground = TextTime,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _masterMuteGlyph = new TextBlock
        {
            Text = "\uE767",
            FontSize = 13,
            Foreground = FrozenBrush(0xCC, 0xFF, 0xFF, 0xFF),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _masterMuteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _masterMuteBtn = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = "Mute / Unmute",
            Child = _masterMuteGlyph,
        };
        _masterMuteBtn.MouseEnter += (_, _) => _masterMuteBtn.Background = PillBg;
        _masterMuteBtn.MouseLeave += (_, _) => _masterMuteBtn.Background = Brushes.Transparent;
        _masterMuteBtn.MouseLeftButtonUp += (_, _) =>
        {
            AudioVolume.SetMute(!AudioVolume.GetMute());
            RefreshMasterAudio();
        };

        _musicVolSlider = new ThinTrackSlider(width: 72, height: 16, trackHeight: 3, showThumb: false);
        _musicVolSlider.Root.Margin = new Thickness(2, 0, 8, 0);
        _musicVolSlider.Root.ToolTip = "Master Volume";
        _musicVolSlider.ValueChanged += val =>
        {
            if (_updatingMusicVol) return;
            AudioVolume.SetVolume((float)(val / 100.0));
            RefreshMasterAudio(skipSlider: true);
        };

        _loopLabel = new TextBlock
        {
            Text = "\u21BB Loop",
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _loopPill = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(0, 0, 6, 0),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = CircleBtnBg,
            Cursor = Cursors.Hand,
            ToolTip = "Toggle Auto-Loop",
            Child = _loopLabel,
        };
        _loopPill.MouseEnter += (_, _) =>
        {
            if (!OpenPixelMediaService.Instance.LoopEnabled)
                _loopPill.Background = CircleBtnHoverBg;
        };
        _loopPill.MouseLeave += (_, _) => UpdateMusicToggleButtons();
        _loopPill.MouseLeftButtonUp += (_, _) =>
        {
            OpenPixelMediaService.Instance.LoopEnabled = !OpenPixelMediaService.Instance.LoopEnabled;
            UpdateMusicToggleButtons();
        };

        string curStyle = NormalizeProgressStyle(SettingsStore.Current.OpenPixelProgressStyle);
        _styleCycleBtn = MakeMusicCircleBtn("\uE9D9", $"Progress style: {curStyle}", CycleProgressStyle);
        _styleCycleBtn.Margin = new Thickness(0, 0, 5, 0);

        _paletteToggle = MakeMusicCircleBtn("\uE790", "Album Color Backdrop", () =>
        {
            SettingsStore.Current.OpenPixelAlbumBackdrop = !SettingsStore.Current.OpenPixelAlbumBackdrop;
            SettingsStore.Save();
            UpdateBackdropLayer();
            UpdateMusicToggleButtons();
            RedrawProgressVisual();
        });
        _paletteToggle.Margin = new Thickness(0, 0, 5, 0);

        _lyricsToggle = MakeMusicCircleBtn("\uE8C1", "Inline Synced Lyrics", () =>
        {
            _inlineLyricsExpanded = !_inlineLyricsExpanded;
            _lyricsHost.Visibility = _inlineLyricsExpanded ? Visibility.Visible : Visibility.Collapsed;
            UpdateMusicToggleButtons();
            if (_inlineLyricsExpanded && _mediaState.HasSession && _lyrics.Count == 0 && !_lyricsLoading)
                _ = FetchInlineLyricsAsync(_mediaState);
            AdjustPopupBounds();
            if (_inlineLyricsExpanded)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => CenterActiveLyric(animate: false));
        });
        _lyricsToggle.Margin = new Thickness(0, 0, 5, 0);

        var fsBtn = MakeMusicCircleBtn("\uE740", "Fullscreen BetterLyrics", () =>
        {
            CloseMenu();
            OpenPixelLyricsWindow.ShowOrFocus();
        });

        var centerControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        centerControls.Children.Add(_masterMuteBtn);
        centerControls.Children.Add(_musicVolSlider.Root);
        centerControls.Children.Add(_loopPill);
        centerControls.Children.Add(_styleCycleBtn);
        centerControls.Children.Add(_paletteToggle);
        centerControls.Children.Add(_lyricsToggle);
        centerControls.Children.Add(fsBtn);

        var bottomRow = new Grid { Margin = new Thickness(18, 0, 18, 14) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottomRow.Children.Add(_elapsedText);
        Grid.SetColumn(centerControls, 1);
        bottomRow.Children.Add(centerControls);
        Grid.SetColumn(_remainingText, 2);
        bottomRow.Children.Add(_remainingText);

        // Inline Synced Lyrics (directly over album backdrop — NO inner box or border)
        _lyricsStack = new StackPanel { Margin = new Thickness(0, 32, 0, 32) };
        _lyricsScroll = new ScrollViewer
        {
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = Brushes.Transparent,
            Content = _lyricsStack,
        };
        _lyricsHost = new Border
        {
            Margin = new Thickness(18, 2, 18, 16),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
            Child = _lyricsScroll,
        };

        var root = new StackPanel();
        root.Children.Add(mainRow);
        root.Children.Add(_progressHost);
        root.Children.Add(bottomRow);
        root.Children.Add(_lyricsHost);

        UpdateMusicToggleButtons();
        return root;
    }

    private static Border MakeBareTransportBtn(string glyph, double fontSize, Action<TextBlock> captureGlyph, Func<Task> onClick)
    {
        var tb = new TextBlock
        {
            Text = glyph,
            FontSize = fontSize,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        captureGlyph?.Invoke(tb);

        var scale = new ScaleTransform(1, 1);
        tb.RenderTransform = scale;
        tb.RenderTransformOrigin = new Point(0.5, 0.5);

        var hit = new Border
        {
            Width = 34,
            Height = 34,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Opacity = 0.9,
            Child = tb,
        };
        hit.MouseEnter += (_, _) =>
        {
            hit.Opacity = 1.0;
            scale.ScaleX = 1.08;
            scale.ScaleY = 1.08;
        };
        hit.MouseLeave += (_, _) =>
        {
            hit.Opacity = 0.9;
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
        };
        hit.MouseLeftButtonDown += (_, _) =>
        {
            scale.ScaleX = 0.92;
            scale.ScaleY = 0.92;
        };
        hit.MouseLeftButtonUp += async (_, _) =>
        {
            scale.ScaleX = 1.08;
            scale.ScaleY = 1.08;
            try { await onClick(); } catch { }
        };
        return hit;
    }

    private static Border MakeMusicCircleBtn(string glyph, string tooltip, Action onClick)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = 11.5,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        var btn = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = CircleBtnBg,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = icon,
        };
        btn.MouseEnter += (_, _) =>
        {
            if (!Equals(btn.Background, AccentBlue))
                btn.Background = CircleBtnHoverBg;
        };
        btn.MouseLeave += (_, _) =>
        {
            if (!Equals(btn.Background, AccentBlue))
                btn.Background = CircleBtnBg;
        };
        btn.MouseLeftButtonUp += (_, _) => onClick();
        return btn;
    }

    private async Task PollMediaAsync()
    {
        if (_pollingMedia) return;
        _pollingMedia = true;
        try
        {
            var state = await OpenPixelMediaService.Instance.GetStateAsync();
            if (IsLoaded || IsVisible) ApplyMediaState(state);
        }
        catch { }
        finally { _pollingMedia = false; }
    }

    private void ApplyMediaState(RichMediaState state)
    {
        state ??= new RichMediaState { HasSession = false };
        bool trackChanged = !string.Equals(state.TrackKey, _currentTrackKey, StringComparison.Ordinal);
        _mediaState = state;

        if (!state.HasSession)
        {
            _currentTrackKey = "";
            _titleText.Text = "Not Playing";
            _artistText.Text = "Open a media app to play music";
            _artistText.Visibility = Visibility.Visible;
            _artImage.Source = null;
            _artPlaceholder.Visibility = Visibility.Visible;
            _sourceAppBadge.Visibility = Visibility.Collapsed;
            _isPlaying = false;
            _canSeek = false;
            _playGlyph.Text = "\uE768";
            _interpolatedPos = TimeSpan.Zero;
            _duration = TimeSpan.Zero;
            _songShapeHeights = CreateSongShape("");
            SetInlineLyrics(Array.Empty<LyricLine>(), "Nothing is currently playing.");
        }
        else
        {
            _titleText.Text = string.IsNullOrWhiteSpace(state.Title) ? "Unknown Track" : state.Title;
            _artistText.Text = state.Artist ?? "";
            _artistText.Visibility = string.IsNullOrWhiteSpace(_artistText.Text) ? Visibility.Collapsed : Visibility.Visible;

            _artImage.Source = state.AlbumArt;
            _artPlaceholder.Visibility = state.AlbumArt == null ? Visibility.Visible : Visibility.Collapsed;

            if (state.SourceAppIcon != null)
            {
                _sourceAppIcon.Source = state.SourceAppIcon;
                _sourceAppBadge.Visibility = Visibility.Visible;
            }
            else
            {
                _sourceAppBadge.Visibility = Visibility.Collapsed;
            }

            _isPlaying = state.IsPlaying;
            _canSeek = state.CanSeek;
            _playGlyph.Text = _isPlaying ? "\uE769" : "\uE768";
            _duration = state.Duration;

            if (!_isDraggingProgress)
            {
                TimeSpan live = state.Position;
                if (_isPlaying && state.TimelineUpdatedAt > DateTimeOffset.MinValue)
                {
                    var age = DateTimeOffset.UtcNow - state.TimelineUpdatedAt;
                    if (age > TimeSpan.Zero && age < TimeSpan.FromHours(6))
                        live += age;
                }
                if (_duration > TimeSpan.Zero && live > _duration) live = _duration;
                if (live < TimeSpan.Zero) live = TimeSpan.Zero;
                _interpolatedPos = live;
                _posStamp = DateTime.UtcNow;
            }

            if (trackChanged)
            {
                _currentTrackKey = state.TrackKey ?? "";
                _songShapeHeights = CreateSongShape(_currentTrackKey);
                _lyrics = Array.Empty<LyricLine>();
                _ = FetchInlineLyricsAsync(state);
            }
        }

        UpdateBackdropLayer();
        UpdateMusicToggleButtons();
        UpdateTimeLabels();
        RedrawProgressVisual();
        UpdateActiveInlineLyric();
    }

    private void UpdateMusicToggleButtons()
    {
        bool loop = OpenPixelMediaService.Instance.LoopEnabled;
        _loopPill.Background = loop ? FrozenBrush(0x40, 0xFF, 0xFF, 0xFF) : CircleBtnBg;
        _loopPill.BorderBrush = loop ? TextPrimary : Brushes.Transparent;
        _loopLabel.Foreground = TextPrimary;

        _paletteToggle.Background = SettingsStore.Current.OpenPixelAlbumBackdrop ? AccentBlue : CircleBtnBg;
        _lyricsToggle.Background = _inlineLyricsExpanded ? AccentBlue : CircleBtnBg;
    }

    private void CycleProgressStyle()
    {
        string cur = NormalizeProgressStyle(SettingsStore.Current.OpenPixelProgressStyle);
        int idx = Array.IndexOf(ProgressStyles, cur);
        string next = ProgressStyles[(idx + 1) % ProgressStyles.Length];
        SettingsStore.Current.OpenPixelProgressStyle = next;
        SettingsStore.Save();
        _styleCycleBtn.ToolTip = $"Progress style: {next}";
        RedrawProgressVisual();
    }

    private static string NormalizeProgressStyle(string style)
    {
        foreach (var s in ProgressStyles)
            if (string.Equals(s, style, StringComparison.OrdinalIgnoreCase))
                return s;
        return "Wave";
    }

    private void SeekPreview(MouseEventArgs e)
    {
        double w = _progressHost.ActualWidth;
        if (w <= 0) return;
        double f = Math.Clamp(e.GetPosition(_progressHost).X / w, 0, 1);
        _interpolatedPos = TimeSpan.FromTicks((long)(_duration.Ticks * f));
        _posStamp = DateTime.UtcNow;
        UpdateTimeLabels();
        RedrawProgressVisual();
        UpdateActiveInlineLyric();
    }

    private void UpdateTimeLabels()
    {
        _elapsedText.Text = FormatTime(_interpolatedPos);
        if (_duration > TimeSpan.Zero)
        {
            var rem = _duration - _interpolatedPos;
            if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
            _remainingText.Text = "-" + FormatTime(rem);
        }
        else
        {
            _remainingText.Text = "0:00";
        }
    }

    private void RedrawProgressVisual()
    {
        _progressCanvas.Children.Clear();
        double w = _progressHost.ActualWidth;
        if (w <= 4) return;
        const double h = 18.0;
        const double cy = h / 2.0;

        double f = _duration > TimeSpan.Zero ? Math.Clamp(_interpolatedPos.TotalSeconds / _duration.TotalSeconds, 0, 1) : 0;
        double px = w * f;

        Brush playedBrush = BrightBlue;
        Brush unplayedBrush = TrackLineBrush;

        string style = NormalizeProgressStyle(SettingsStore.Current.OpenPixelProgressStyle);
        _styleCycleBtn.ToolTip = $"Progress style: {style}";

        switch (style)
        {
            case "Wave":
            {
                if (px < w)
                {
                    var unplayed = new Line
                    {
                        X1 = px, Y1 = cy, X2 = w, Y2 = cy,
                        Stroke = unplayedBrush,
                        StrokeThickness = 2.5,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                    };
                    _progressCanvas.Children.Add(unplayed);
                }

                if (px > 1)
                {
                    var poly = new Polyline
                    {
                        Stroke = playedBrush,
                        StrokeThickness = 2.5,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        StrokeLineJoin = PenLineJoin.Round,
                    };
                    double amp = _isPlaying ? 3.2 : 1.4;
                    for (double x = 0; x <= px; x += 2.5)
                    {
                        double y = cy + Math.Sin(x * 0.14 - _wavePhase) * amp;
                        poly.Points.Add(new Point(x, y));
                    }
                    double endY = cy + Math.Sin(px * 0.14 - _wavePhase) * amp;
                    poly.Points.Add(new Point(px, endY));
                    _progressCanvas.Children.Add(poly);
                }

                AddPlayheadPill(px, w, cy);
                break;
            }
            case "Pixels":
            {
                int count = Math.Clamp((int)(w / 8.0), 14, 56);
                double slot = w / count;
                double boxSize = Math.Min(4.5, slot * 0.62);
                for (int i = 0; i < count; i++)
                {
                    double cx = (i + 0.5) * slot;
                    bool filled = cx <= px && _duration > TimeSpan.Zero;
                    var rect = new Rectangle
                    {
                        Width = boxSize,
                        Height = boxSize,
                        RadiusX = 1.4,
                        RadiusY = 1.4,
                        Fill = filled ? playedBrush : unplayedBrush,
                    };
                    Canvas.SetLeft(rect, cx - boxSize * 0.5);
                    Canvas.SetTop(rect, cy - boxSize * 0.5);
                    _progressCanvas.Children.Add(rect);
                }
                AddPlayheadPill(px, w, cy);
                break;
            }
            case "SongShape":
            {
                int count = _songShapeHeights.Length; // 48 thin vertical bars
                double slot = w / count;
                double barW = Math.Max(2.0, slot * 0.52);
                for (int i = 0; i < count; i++)
                {
                    double cx = (i + 0.5) * slot;
                    double bh = Math.Max(3.0, _songShapeHeights[i] * 14.0);
                    bool filled = cx <= px && _duration > TimeSpan.Zero;
                    var bar = new Rectangle
                    {
                        Width = barW,
                        Height = bh,
                        RadiusX = barW * 0.5,
                        RadiusY = barW * 0.5,
                        Fill = filled ? playedBrush : unplayedBrush,
                    };
                    Canvas.SetLeft(bar, cx - barW * 0.5);
                    Canvas.SetTop(bar, cy - bh * 0.5);
                    _progressCanvas.Children.Add(bar);
                }
                AddPlayheadPill(px, w, cy);
                break;
            }
            default: // Simple
            {
                var bg = new Rectangle
                {
                    Width = w,
                    Height = 3,
                    RadiusX = 1.5,
                    RadiusY = 1.5,
                    Fill = unplayedBrush,
                };
                Canvas.SetLeft(bg, 0);
                Canvas.SetTop(bg, cy - 1.5);
                _progressCanvas.Children.Add(bg);

                if (px > 0)
                {
                    var fg = new Rectangle
                    {
                        Width = px,
                        Height = 3,
                        RadiusX = 1.5,
                        RadiusY = 1.5,
                        Fill = playedBrush,
                    };
                    Canvas.SetLeft(fg, 0);
                    Canvas.SetTop(fg, cy - 1.5);
                    _progressCanvas.Children.Add(fg);
                }

                AddPlayheadPill(px, w, cy);
                break;
            }
        }
    }

    private void AddPlayheadPill(double px, double totalWidth, double cy)
    {
        var pill = new Rectangle
        {
            Width = 3,
            Height = 13,
            RadiusX = 1.5,
            RadiusY = 1.5,
            Fill = TextPrimary,
        };
        Canvas.SetLeft(pill, Math.Clamp(px - 1.5, 0, Math.Max(0, totalWidth - 3)));
        Canvas.SetTop(pill, cy - 6.5);
        _progressCanvas.Children.Add(pill);
    }

    private static double[] CreateSongShape(string key)
    {
        const int count = 48;
        var arr = new double[count];
        uint h = 2166136261u;
        foreach (char c in key ?? "")
            h = (h ^ c) * 16777619u;
        if (h == 0) h = 0x9E3779B9u;

        for (int i = 0; i < count; i++)
        {
            h ^= h << 13;
            h ^= h >> 17;
            h ^= h << 5;
            double v = 0.22 + (h & 0xFF) / 255.0 * 0.78;
            double env = 0.68 + 0.32 * Math.Sin((double)i / (count - 1) * Math.PI);
            arr[i] = Math.Clamp(v * env, 0.20, 1.0);
        }
        return arr;
    }

    private async Task FetchInlineLyricsAsync(RichMediaState track)
    {
        CancelToken(ref _lyricsCts);
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;

        _lyricsLoading = true;
        SetInlineLyrics(Array.Empty<LyricLine>(), "Loading synced lyrics…");

        try
        {
            var lines = await OpenPixelMediaService.Instance.GetLyricsAsync(track, ct);
            if (ct.IsCancellationRequested) return;
            _lyricsLoading = false;
            if (lines == null || lines.Count == 0)
                SetInlineLyrics(Array.Empty<LyricLine>(), "No synced lyrics found.");
            else
                SetInlineLyrics(lines, null);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested)
            {
                _lyricsLoading = false;
                SetInlineLyrics(Array.Empty<LyricLine>(), "Could not load lyrics.");
            }
        }
    }

    private void SetInlineLyrics(IReadOnlyList<LyricLine> lines, string emptyMsg)
    {
        _lyrics = lines ?? Array.Empty<LyricLine>();
        _lyricRows.Clear();
        _lyricsStack.Children.Clear();
        _activeLyricIndex = -1;

        if (_lyrics.Count == 0)
        {
            var tb = new TextBlock
            {
                Text = emptyMsg ?? "No lyrics available.",
                FontSize = 12.5,
                Foreground = TextSubtle,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 10, 0, 10),
            };
            _lyricsStack.Children.Add(tb);
            return;
        }

        foreach (var line in _lyrics)
        {
            var captured = line;
            var tb = new TextBlock
            {
                Text = line.Text,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Foreground = TextSubtle,
            };
            var row = new Border
            {
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 1, 0, 1),
                Background = Brushes.Transparent,
                Cursor = line.TimestampSec >= 0 ? Cursors.Hand : Cursors.Arrow,
                Child = tb,
            };
            int rowIndex = _lyricRows.Count;
            if (line.TimestampSec >= 0)
            {
                row.MouseEnter += (_, _) =>
                {
                    if (rowIndex != _activeLyricIndex)
                        tb.Foreground = FrozenBrush(0xCC, 0xFF, 0xFF, 0xFF);
                };
                row.MouseLeave += (_, _) =>
                {
                    if (rowIndex != _activeLyricIndex)
                        tb.Foreground = TextSubtle;
                };
                row.MouseLeftButtonUp += async (_, _) =>
                {
                    var target = TimeSpan.FromSeconds(captured.TimestampSec);
                    _interpolatedPos = target;
                    _posStamp = DateTime.UtcNow;
                    UpdateTimeLabels();
                    RedrawProgressVisual();
                    UpdateActiveInlineLyric();
                    await OpenPixelMediaService.Instance.SeekAsync(target);
                };
            }
            _lyricRows.Add((row, tb, line.TimestampSec));
            _lyricsStack.Children.Add(row);
        }

        UpdateActiveInlineLyric(forceScroll: true);
    }

    private void UpdateActiveInlineLyric(bool forceScroll = false)
    {
        if (_lyricRows.Count == 0) return;
        int nextIdx = OpenPixelMediaService.GetActiveLyricIndex(_lyrics, _interpolatedPos.TotalSeconds);
        if (nextIdx == _activeLyricIndex && !forceScroll) return;

        if (_activeLyricIndex >= 0 && _activeLyricIndex < _lyricRows.Count)
        {
            var prev = _lyricRows[_activeLyricIndex].Text;
            prev.FontSize = 12.5;
            prev.FontWeight = FontWeights.Normal;
            prev.Foreground = TextSubtle;
        }

        _activeLyricIndex = nextIdx;
        if (_activeLyricIndex >= 0 && _activeLyricIndex < _lyricRows.Count)
        {
            var cur = _lyricRows[_activeLyricIndex];
            cur.Text.FontSize = 15;
            cur.Text.FontWeight = FontWeights.Bold;
            cur.Text.Foreground = TextPrimary;
            if (_inlineLyricsExpanded)
                CenterActiveLyric(animate: true);
        }
    }

    private void CenterActiveLyric(bool animate)
    {
        if (_activeLyricIndex < 0 || _activeLyricIndex >= _lyricRows.Count) return;
        if (!_inlineLyricsExpanded || _lyricsScroll.ViewportHeight <= 0) return;

        var row = _lyricRows[_activeLyricIndex].Row;
        if (!row.IsMeasureValid) _lyricsScroll.UpdateLayout();

        try
        {
            var pt = row.TransformToAncestor(_lyricsStack).Transform(new Point(0, 0));
            double target = pt.Y + row.ActualHeight * 0.5 - _lyricsScroll.ViewportHeight * 0.5 + _lyricsStack.Margin.Top;
            target = Math.Clamp(target, 0, _lyricsScroll.ScrollableHeight);
            _lyricsScroll.ScrollToVerticalOffset(target);
        }
        catch
        {
            row.BringIntoView();
        }
    }

    // =========================================================================
    // 250ms Shared Tick (Media Interpolation, Wave Phase, AutoLoop, System Stats)
    // =========================================================================

    private void OnTick(object sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _posStamp).TotalSeconds, 0, 1.0);
        _posStamp = now;

        if (_isPlaying && !_isDraggingProgress)
        {
            _interpolatedPos += TimeSpan.FromSeconds(dt);
            if (_duration > TimeSpan.Zero && _interpolatedPos > _duration)
                _interpolatedPos = _duration;

            _wavePhase += 0.55;
            if (_activeTab == HubTab.Music)
            {
                UpdateTimeLabels();
                if (string.Equals(NormalizeProgressStyle(SettingsStore.Current.OpenPixelProgressStyle), "Wave", StringComparison.Ordinal) ||
                    _duration > TimeSpan.Zero)
                    RedrawProgressVisual();
                UpdateActiveInlineLyric();
            }

            if (_mediaState.HasSession)
                _ = OpenPixelMediaService.Instance.CheckAutoLoopAsync(_mediaState);
        }

        _pollCounter++;
        if (_pollCounter % 8 == 0 && !_isDraggingProgress && _activeTab == HubTab.Music)
            _ = PollMediaAsync();

        if (_pollCounter % 4 == 0 && _activeTab == HubTab.Focus)
            UpdateSystemStats();
    }

    // =========================================================================
    // Tab 2: Mixer (Master Controls + Quick Toggles + Per-App Audio Mixer)
    // =========================================================================

    private UIElement BuildMixerTab()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 6, 18, 16) };

        // Master Controls Card
        _mixerMuteGlyph = new TextBlock
        {
            Text = "\uE767",
            FontSize = 13,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _mixerMuteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _mixerMuteBtn = MakeDarkCircleButton(_mixerMuteGlyph, 26, "Mute / Unmute", () =>
        {
            AudioVolume.SetMute(!AudioVolume.GetMute());
            RefreshMasterAudio();
        });

        _mixerMasterSlider = new ThinTrackSlider(width: double.NaN, height: 18, trackHeight: 4, showThumb: true);
        _mixerMasterSlider.Root.Margin = new Thickness(10, 0, 10, 0);
        _mixerMasterSlider.ValueChanged += val =>
        {
            if (_updatingMixerControls) return;
            AudioVolume.SetVolume((float)(val / 100.0));
            RefreshMasterAudio(skipSlider: true);
        };

        _mixerVolPct = new TextBlock
        {
            Text = "0%",
            Width = 38,
            FontSize = 11.5,
            FontFamily = MonoFont,
            Foreground = TextSecondary,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var volRow = new Grid();
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.Children.Add(_mixerMuteBtn);
        Grid.SetColumn(_mixerMasterSlider.Root, 1);
        volRow.Children.Add(_mixerMasterSlider.Root);
        Grid.SetColumn(_mixerVolPct, 2);
        volRow.Children.Add(_mixerVolPct);

        // Brightness row (collapsed if unsupported)
        var sunIcon = new TextBlock
        {
            Text = "\uE706",
            FontSize = 13,
            Width = 26,
            Foreground = TextSecondary,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sunIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _brightnessSlider = new ThinTrackSlider(width: double.NaN, height: 18, trackHeight: 4, showThumb: true);
        _brightnessSlider.Root.Margin = new Thickness(10, 0, 10, 0);
        _brightnessSlider.ValueChanged += val =>
        {
            if (_updatingMixerControls) return;
            int iv = (int)Math.Round(val);
            _brightnessPct.Text = iv + "%";
            _ = Task.Run(() => SystemStatus.SetBrightness(iv));
        };

        _brightnessPct = new TextBlock
        {
            Text = "100%",
            Width = 38,
            FontSize = 11.5,
            FontFamily = MonoFont,
            Foreground = TextSecondary,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var brightRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.Children.Add(sunIcon);
        Grid.SetColumn(_brightnessSlider.Root, 1);
        brightRow.Children.Add(_brightnessSlider.Root);
        Grid.SetColumn(_brightnessPct, 2);
        brightRow.Children.Add(_brightnessPct);

        _brightnessPanel = new StackPanel { Visibility = Visibility.Collapsed };
        _brightnessPanel.Children.Add(brightRow);

        var masterCardStack = new StackPanel();
        masterCardStack.Children.Add(SectionHeader("Master Controls"));
        masterCardStack.Children.Add(volRow);
        masterCardStack.Children.Add(_brightnessPanel);
        stack.Children.Add(DarkCard(masterCardStack, new Thickness(0, 0, 0, 10)));

        // Quick Toggles grid
        var togglesGrid = new UniformGrid { Columns = 2 };
        _darkModeChip = MakeQuickToggleChip("\uE708", "Dark Mode", () =>
        {
            SystemStatus.SetSystemDark(!SystemStatus.IsSystemDark());
            ThemeManager.Apply();
            RefreshQuickToggleChips();
        });
        _dndChip = MakeQuickToggleChip("\uE7ED", "Do Not Disturb", () =>
        {
            SystemStatus.SetDoNotDisturb(!SystemStatus.GetDoNotDisturb());
            RefreshQuickToggleChips();
        });
        _easySnapChip = MakeQuickToggleChip("\uE746", "Easy Snap", () =>
        {
            SettingsStore.Current.OpenPixelEasySnapEnabled = !SettingsStore.Current.OpenPixelEasySnapEnabled;
            SettingsStore.Save();
            RefreshQuickToggleChips();
        });
        _radialChip = MakeQuickToggleChip("\uE7AD", "Radial Win+Shift+Q", () =>
        {
            SettingsStore.Current.OpenPixelRadialConverterEnabled = !SettingsStore.Current.OpenPixelRadialConverterEnabled;
            SettingsStore.Save();
            RefreshQuickToggleChips();
        });

        togglesGrid.Children.Add(_darkModeChip);
        togglesGrid.Children.Add(_dndChip);
        togglesGrid.Children.Add(_easySnapChip);
        togglesGrid.Children.Add(_radialChip);
        stack.Children.Add(DarkCard(togglesGrid, new Thickness(0, 0, 0, 10), padding: new Thickness(9)));

        // Per-App Audio Mixer
        var refreshIcon = new TextBlock
        {
            Text = "\uE72C",
            FontSize = 11.5,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        refreshIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var refreshBtn = MakeDarkCircleButton(refreshIcon, 24, "Refresh App Sessions", RebuildAppMixerList);
        refreshBtn.HorizontalAlignment = HorizontalAlignment.Right;

        var mixerHeader = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        mixerHeader.Children.Add(SectionHeader("Per-App Volume Mixer", marginBottom: 0));
        mixerHeader.Children.Add(refreshBtn);

        _appMixerList = new StackPanel();
        var mixerScroll = new ScrollViewer
        {
            MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _appMixerList,
        };

        var mixerCardStack = new StackPanel();
        mixerCardStack.Children.Add(mixerHeader);
        mixerCardStack.Children.Add(mixerScroll);
        stack.Children.Add(DarkCard(mixerCardStack));

        return stack;
    }

    private Border MakeQuickToggleChip(string glyph, string label, Action onClick)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(text);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(3),
            Cursor = Cursors.Hand,
            Tag = (icon, text, false),
            Child = row,
        };
        chip.MouseEnter += (_, _) =>
        {
            var (_, _, active) = ((TextBlock, TextBlock, bool))chip.Tag;
            if (!active) chip.Background = PillHoverBg;
        };
        chip.MouseLeave += (_, _) =>
        {
            var (_, _, active) = ((TextBlock, TextBlock, bool))chip.Tag;
            if (!active) chip.Background = PillBg;
        };
        chip.MouseLeftButtonUp += (_, _) => onClick();
        return chip;
    }

    private void RefreshMixerTab()
    {
        RefreshMasterAudio();
        RefreshQuickToggleChips();
        RebuildAppMixerList();

        if (!_brightnessLoaded)
        {
            _brightnessLoaded = true;
            _ = Task.Run(() => SystemStatus.GetBrightness()).ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result.HasValue)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        _updatingMixerControls = true;
                        _brightnessPanel.Visibility = Visibility.Visible;
                        _brightnessSlider.Value = t.Result.Value;
                        _brightnessPct.Text = t.Result.Value + "%";
                        _updatingMixerControls = false;
                        AdjustPopupBounds();
                    });
                }
            });
        }
    }

    private void RefreshMasterAudio(bool skipSlider = false)
    {
        var (vol, mute) = AudioVolume.GetVolumeAndMute();
        bool hasDevice = vol >= 0;
        double pct = hasDevice ? Math.Round(vol * 100) : 0;
        string glyph = mute || pct <= 0.5 ? "\uE74F" : "\uE767";

        _masterMuteGlyph.Text = glyph;
        _mixerMuteGlyph.Text = glyph;
        _mixerVolPct.Text = mute ? "Mute" : $"{(int)pct}%";

        if (!skipSlider)
        {
            _updatingMusicVol = true;
            _musicVolSlider.IsEnabled = hasDevice;
            _musicVolSlider.Value = pct;
            _updatingMusicVol = false;

            _updatingMixerControls = true;
            _mixerMasterSlider.IsEnabled = hasDevice;
            _mixerMasterSlider.Value = pct;
            _updatingMixerControls = false;
        }
    }

    private void RefreshQuickToggleChips()
    {
        SetChipActive(_darkModeChip, SystemStatus.IsSystemDark());
        SetChipActive(_dndChip, SystemStatus.GetDoNotDisturb());
        SetChipActive(_easySnapChip, SettingsStore.Current.OpenPixelEasySnapEnabled);
        SetChipActive(_radialChip, SettingsStore.Current.OpenPixelRadialConverterEnabled);
    }

    private static void SetChipActive(Border chip, bool active)
    {
        var (icon, text, _) = ((TextBlock, TextBlock, bool))chip.Tag;
        chip.Tag = (icon, text, active);
        if (active)
        {
            chip.Background = Brushes.White;
            icon.Foreground = DarkPillFg;
            text.Foreground = DarkPillFg;
            text.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            chip.Background = PillBg;
            icon.Foreground = TextPrimary;
            text.Foreground = TextSecondary;
            text.FontWeight = FontWeights.Medium;
        }
    }

    private void RebuildAppMixerList()
    {
        _appMixerList.Children.Clear();
        var sessions = OpenPixelMediaService.Instance.GetAppAudioSessions();
        if (sessions.Count == 0)
        {
            _appMixerList.Children.Add(new TextBlock
            {
                Text = "No active app audio sessions.",
                FontSize = 12,
                Foreground = TextSubtle,
            });
            AdjustPopupBounds();
            return;
        }

        foreach (var session in sessions)
        {
            var s = session;
            UIElement iconEl;
            if (s.Icon != null)
            {
                var img = new Image
                {
                    Source = s.Icon,
                    Width = 18,
                    Height = 18,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconEl = img;
            }
            else
            {
                var fallback = new TextBlock
                {
                    Text = "\uE7F6",
                    FontSize = 14,
                    Width = 18,
                    Foreground = TextSecondary,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                fallback.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
                iconEl = fallback;
            }

            var nameText = new TextBlock
            {
                Text = s.DisplayName,
                FontSize = 12,
                Width = 110,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = s.DisplayName,
            };

            bool isMuted = s.IsMuted;
            var muteGlyph = new TextBlock
            {
                Text = isMuted ? "\uE74F" : "\uE767",
                FontSize = 11.5,
                Foreground = isMuted ? TextMuted : TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            muteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

            var slider = new ThinTrackSlider(width: double.NaN, height: 16, trackHeight: 3.5, showThumb: true)
            {
                Value = isMuted ? 0 : Math.Round(s.Volume * 100),
            };

            bool suppress = false;
            var muteBtn = MakeDarkCircleButton(muteGlyph, 24, "Toggle App Mute", () =>
            {
                OpenPixelMediaService.Instance.ToggleAppMute(s.ProcessName);
                isMuted = !isMuted;
                muteGlyph.Text = isMuted ? "\uE74F" : "\uE767";
                muteGlyph.Foreground = isMuted ? TextMuted : TextPrimary;
                suppress = true;
                slider.Value = isMuted ? 0 : Math.Round(s.Volume * 100);
                suppress = false;
            });
            muteBtn.Margin = new Thickness(0, 0, 10, 0);

            slider.ValueChanged += val =>
            {
                if (suppress) return;
                float vol = (float)(val / 100.0);
                OpenPixelMediaService.Instance.SetAppVolume(s.ProcessName, vol);
                if (vol > 0 && isMuted)
                {
                    isMuted = false;
                    muteGlyph.Text = "\uE767";
                    muteGlyph.Foreground = TextPrimary;
                }
            };

            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(iconEl);
            Grid.SetColumn(nameText, 1);
            row.Children.Add(nameText);
            Grid.SetColumn(muteBtn, 2);
            row.Children.Add(muteBtn);
            Grid.SetColumn(slider.Root, 3);
            row.Children.Add(slider.Root);

            _appMixerList.Children.Add(row);
        }
        AdjustPopupBounds();
    }

    // =========================================================================
    // Tab 3: Terminal (OpenPixel Inline Terminal)
    // =========================================================================

    private UIElement BuildTerminalTab()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 8, 18, 16) };

        // Top Bar: green dot + "Terminal" + CWD pill + white "PS" pill + dark "Folder" & "Clear" pills
        var greenDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = GreenDotBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var termTitle = new TextBlock
        {
            Text = "Terminal",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };

        _termCwdText = new TextBlock
        {
            Text = SharedTerminal.CurrentDirectory,
            FontFamily = MonoFont,
            FontSize = 11,
            Foreground = TextTime,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _termCwdPill = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = FrozenBrush(0xFF, 0x18, 0x18, 0x1B),
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 3, 8, 3),
            MaxWidth = 230,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = SharedTerminal.CurrentDirectory,
            Child = _termCwdText,
        };

        var leftBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftBar.Children.Add(greenDot);
        leftBar.Children.Add(termTitle);
        leftBar.Children.Add(_termCwdPill);

        var psPill = MakePillButton("PS", activeWhite: true, tooltip: "Open external PowerShell Terminal", onClick: () =>
        {
            CloseMenu();
            Launch.Terminal(directory: SharedTerminal.CurrentDirectory);
        });
        var folderPill = MakePillButton("Folder", activeWhite: false, tooltip: "Open current directory in Explorer", onClick: () =>
        {
            CloseMenu();
            Launch.Open(SharedTerminal.CurrentDirectory);
        });
        folderPill.Margin = new Thickness(5, 0, 0, 0);

        var clearPill = MakePillButton("Clear", activeWhite: false, tooltip: "Clear terminal output", onClick: () =>
        {
            SharedTerminalOutput.Clear();
            _termOutputBox.Text = "";
        });
        clearPill.Margin = new Thickness(5, 0, 0, 0);

        var rightBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightBar.Children.Add(psPill);
        rightBar.Children.Add(folderPill);
        rightBar.Children.Add(clearPill);

        var topBar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.Children.Add(leftBar);
        Grid.SetColumn(rightBar, 1);
        topBar.Children.Add(rightBar);

        // Output area: #151517 rounded container (CornerRadius = 12, border 1px #1EFFFFFF, Height = 200)
        _termOutputBox = MakeBorderlessTextBox("", isReadOnly: true, monospace: true, foreground: FrozenBrush(0xFF, 0xE5, 0xE5, 0xEA));
        _termOutputBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _termOutputBox.TextWrapping = TextWrapping.Wrap;
        _termOutputBox.Text = SharedTerminalOutput.ToString();
        if (_termOutputBox.Text.Length > 0)
            _termOutputBox.ScrollToEnd();

        var outputContainer = new Border
        {
            Height = 200,
            CornerRadius = new CornerRadius(12),
            Background = SurfaceBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Child = _termOutputBox,
        };

        // Bottom input bar: #151517 rounded pill (CornerRadius = 10, border 1px #22FFFFFF)
        var promptGlyph = new TextBlock
        {
            Text = ">",
            FontFamily = MonoFont,
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = GreenDotBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 8, 0),
        };

        _termInputBox = MakeBorderlessTextBox("Enter PowerShell command…", isReadOnly: false, monospace: true);
        _termInputBox.VerticalAlignment = VerticalAlignment.Center;
        _termInputBox.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await RunTerminalCommandAsync();
            }
            else if (e.Key == Key.Up && SharedTerminalHistory.Count > 0)
            {
                e.Handled = true;
                _termHistoryIndex = _termHistoryIndex < 0 ? SharedTerminalHistory.Count - 1 : Math.Max(0, _termHistoryIndex - 1);
                _termInputBox.Text = SharedTerminalHistory[_termHistoryIndex];
                _termInputBox.CaretIndex = _termInputBox.Text.Length;
            }
            else if (e.Key == Key.Down && SharedTerminalHistory.Count > 0)
            {
                e.Handled = true;
                if (_termHistoryIndex < 0) return;
                _termHistoryIndex++;
                if (_termHistoryIndex >= SharedTerminalHistory.Count)
                {
                    _termHistoryIndex = -1;
                    _termInputBox.Text = "";
                }
                else
                {
                    _termInputBox.Text = SharedTerminalHistory[_termHistoryIndex];
                    _termInputBox.CaretIndex = _termInputBox.Text.Length;
                }
            }
        };

        _termRunLabel = new TextBlock
        {
            Text = "Run",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _termRunBtn = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(8, 0, 0, 0),
            Background = PillBg,
            Cursor = Cursors.Hand,
            Child = _termRunLabel,
        };
        _termRunBtn.MouseEnter += (_, _) => { if (!_termBusy) _termRunBtn.Background = PillHoverBg; };
        _termRunBtn.MouseLeave += (_, _) => _termRunBtn.Background = PillBg;
        _termRunBtn.MouseLeftButtonUp += async (_, _) => await RunTerminalCommandAsync();

        var inputGrid = new Grid();
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.Children.Add(promptGlyph);
        Grid.SetColumn(_termInputBox, 1);
        inputGrid.Children.Add(_termInputBox);
        Grid.SetColumn(_termRunBtn, 2);
        inputGrid.Children.Add(_termRunBtn);

        var inputPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = SurfaceBg,
            BorderBrush = InputBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 6, 5),
            Margin = new Thickness(0, 10, 0, 0),
            Child = inputGrid,
        };

        var hintText = new TextBlock
        {
            Text = "Enter runs · Esc leaves · Up/Down history",
            FontSize = 10.5,
            Foreground = TextSubtle,
            Margin = new Thickness(2, 6, 0, 0),
        };

        stack.Children.Add(topBar);
        stack.Children.Add(outputContainer);
        stack.Children.Add(inputPill);
        stack.Children.Add(hintText);
        return stack;
    }

    private void UpdateTerminalCwd()
    {
        _termCwdText.Text = SharedTerminal.CurrentDirectory;
        _termCwdPill.ToolTip = SharedTerminal.CurrentDirectory;
    }

    private async Task RunTerminalCommandAsync()
    {
        if (_termBusy) return;
        string cmd = _termInputBox.Text.Trim();
        if (string.IsNullOrEmpty(cmd)) return;

        _termInputBox.Text = "";
        _termHistoryIndex = -1;
        if (SharedTerminalHistory.Count == 0 || !string.Equals(SharedTerminalHistory[^1], cmd, StringComparison.Ordinal))
            SharedTerminalHistory.Add(cmd);

        if (string.Equals(cmd, "cls", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cmd, "clear", StringComparison.OrdinalIgnoreCase))
        {
            SharedTerminalOutput.Clear();
            _termOutputBox.Text = "";
            return;
        }

        AppendTerminalLine($"> {cmd}");
        _termBusy = true;
        _termRunBtn.Opacity = 0.5;
        CancelToken(ref _terminalCts);
        _terminalCts = new CancellationTokenSource();

        try
        {
            var (output, _) = await SharedTerminal.RunCommandAsync(cmd, _terminalCts.Token);
            if (!string.IsNullOrWhiteSpace(output))
                AppendTerminalLine(output);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppendTerminalLine(ex.Message);
        }
        finally
        {
            _termBusy = false;
            _termRunBtn.Opacity = 1.0;
            UpdateTerminalCwd();
        }
    }

    private void AppendTerminalLine(string text)
    {
        if (SharedTerminalOutput.Length > 0) SharedTerminalOutput.AppendLine();
        SharedTerminalOutput.Append(text);
        if (SharedTerminalOutput.Length > 24000)
            SharedTerminalOutput.Remove(0, SharedTerminalOutput.Length - 20000);
        _termOutputBox.Text = SharedTerminalOutput.ToString();
        _termOutputBox.ScrollToEnd();
    }

    // =========================================================================
    // Tab 4: AI (Local AI Assistant & Token Monitor)
    // =========================================================================

    private UIElement BuildAiTab()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 6, 18, 16) };

        _aiToolsBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _aiToolsBar.Children.Add(new TextBlock
        {
            Text = "Detecting local AI engines…",
            FontSize = 11.5,
            Foreground = TextSubtle,
        });
        stack.Children.Add(_aiToolsBar);

        // Token monitor card
        _aiTodayTokens = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = TextPrimary };
        _aiWeekTokens = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = TextPrimary };
        _aiModelsText = new TextBlock
        {
            Text = "Scanning local CLI sessions…",
            FontSize = 11,
            Foreground = TextSubtle,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 8, 0, 0),
        };

        var todayCol = new StackPanel();
        todayCol.Children.Add(SubLabel("Today Tokens"));
        todayCol.Children.Add(_aiTodayTokens);

        var weekCol = new StackPanel();
        weekCol.Children.Add(SubLabel("7 Days Tokens"));
        weekCol.Children.Add(_aiWeekTokens);

        var statsCols = new UniformGrid { Columns = 2 };
        statsCols.Children.Add(todayCol);
        statsCols.Children.Add(weekCol);

        var tokenStack = new StackPanel();
        tokenStack.Children.Add(SectionHeader("Token Monitor"));
        tokenStack.Children.Add(statsCols);
        tokenStack.Children.Add(_aiModelsText);
        stack.Children.Add(DarkCard(tokenStack, new Thickness(0, 0, 0, 10)));

        // Inline AI Chat
        _aiPromptBox = MakeBorderlessTextBox("Ask local AI…", isReadOnly: false, monospace: false);
        _aiPromptBox.VerticalAlignment = VerticalAlignment.Center;
        _aiPromptBox.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await AskAiAsync();
            }
        };

        _aiAskLabel = new TextBlock
        {
            Text = "Ask",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkPillFg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _aiAskBtn = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(8, 0, 0, 0),
            Background = Brushes.White,
            Cursor = Cursors.Hand,
            Child = _aiAskLabel,
        };
        _aiAskBtn.MouseEnter += (_, _) => { if (!_aiBusy) _aiAskBtn.Opacity = 0.88; };
        _aiAskBtn.MouseLeave += (_, _) => { if (!_aiBusy) _aiAskBtn.Opacity = 1.0; };
        _aiAskBtn.MouseLeftButtonUp += async (_, _) => await AskAiAsync();

        var askGrid = new Grid();
        askGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        askGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        askGrid.Children.Add(_aiPromptBox);
        Grid.SetColumn(_aiAskBtn, 1);
        askGrid.Children.Add(_aiAskBtn);

        var askPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = SurfaceBg,
            BorderBrush = InputBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 6, 5),
            Margin = new Thickness(0, 0, 0, 8),
            Child = askGrid,
        };

        _aiResponseBox = MakeBorderlessTextBox("", isReadOnly: true, monospace: false, foreground: FrozenBrush(0xFF, 0xE5, 0xE5, 0xEA));
        _aiResponseBox.TextWrapping = TextWrapping.Wrap;
        _aiResponseBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

        var responseContainer = new Border
        {
            Height = 140,
            CornerRadius = new CornerRadius(10),
            Background = SurfaceBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Child = _aiResponseBox,
        };

        var chatStack = new StackPanel();
        chatStack.Children.Add(SectionHeader("Inline AI Chat"));
        chatStack.Children.Add(askPill);
        chatStack.Children.Add(responseContainer);
        stack.Children.Add(DarkCard(chatStack));

        return stack;
    }

    private async Task LoadAiTabAsync()
    {
        _aiLoaded = true;
        var ai = new LocalAiService();
        var toolsTask = ai.DetectToolsAsync();
        var tokensTask = ai.ScanLocalTokenUsageAsync();

        try
        {
            var tools = await toolsTask;
            if (IsLoaded || IsVisible)
            {
                _aiToolsBar.Children.Clear();
                foreach (var tool in tools)
                {
                    var t = tool;
                    var dot = new Ellipse
                    {
                        Width = 7,
                        Height = 7,
                        Fill = t.Available ? GreenDotBrush : FrozenBrush(0x55, 0x8E, 0x8E, 0x93),
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var lbl = new TextBlock
                    {
                        Text = t.Name,
                        FontSize = 11.5,
                        Foreground = TextPrimary,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var row = new StackPanel { Orientation = Orientation.Horizontal };
                    row.Children.Add(dot);
                    row.Children.Add(lbl);

                    string shortKey = t.Name.Split(' ')[0].ToLowerInvariant();
                    var pill = new Border
                    {
                        CornerRadius = new CornerRadius(12),
                        Padding = new Thickness(10, 4, 10, 4),
                        Margin = new Thickness(0, 0, 6, 4),
                        Background = PillBg,
                        BorderThickness = new Thickness(1),
                        BorderBrush = CardBorder,
                        Cursor = t.Available ? Cursors.Hand : Cursors.Arrow,
                        ToolTip = t.Detail,
                        Tag = (shortKey, lbl),
                        Child = row,
                    };
                    if (t.Available)
                    {
                        pill.MouseLeftButtonUp += (_, _) =>
                        {
                            _preferredAiTool = string.Equals(_preferredAiTool, shortKey, StringComparison.OrdinalIgnoreCase) ? null : shortKey;
                            foreach (Border child in _aiToolsBar.Children)
                            {
                                var (k, text) = ((string, TextBlock))child.Tag;
                                bool selected = string.Equals(k, _preferredAiTool, StringComparison.OrdinalIgnoreCase);
                                child.Background = selected ? Brushes.White : PillBg;
                                text.Foreground = selected ? DarkPillFg : TextPrimary;
                            }
                        };
                    }
                    _aiToolsBar.Children.Add(pill);
                }
            }

            var summary = await tokensTask;
            if (IsLoaded || IsVisible)
            {
                _aiTodayTokens.Text = FormatTokens(summary.TodayTokens);
                _aiWeekTokens.Text = FormatTokens(summary.WeekTokens);
                if (summary.ByModel.Count == 0)
                {
                    _aiModelsText.Text = "No local Claude/Codex token logs found in last 7 days.";
                }
                else
                {
                    var top = summary.ByModel
                        .OrderByDescending(kv => kv.Value)
                        .Take(3)
                        .Select(kv => $"{kv.Key}: {FormatTokens(kv.Value)}");
                    _aiModelsText.Text = string.Join(" · ", top);
                }
            }
        }
        catch { }
    }

    private async Task AskAiAsync()
    {
        if (_aiBusy) return;
        string prompt = _aiPromptBox.Text.Trim();
        if (string.IsNullOrEmpty(prompt)) return;

        _aiBusy = true;
        _aiAskBtn.Opacity = 0.5;
        _aiResponseBox.Text = "Thinking…";
        CancelToken(ref _aiCts);
        _aiCts = new CancellationTokenSource();

        try
        {
            var ai = new LocalAiService();
            string reply = await ai.AskAsync(prompt, _preferredAiTool, _aiCts.Token);
            if (!_aiCts.IsCancellationRequested)
                _aiResponseBox.Text = reply;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _aiResponseBox.Text = ex.Message;
        }
        finally
        {
            _aiBusy = false;
            _aiAskBtn.Opacity = 1.0;
        }
    }

    // =========================================================================
    // Tab 5: GitHub (53-Week Contribution Graph + KPI Strip)
    // =========================================================================

    private UIElement BuildGitHubTab()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 8, 18, 16) };

        // Top Bar: Left "GitHub" + "@user · YYYY"; Right ‹ [YYYY] › User Sync
        var ghTitle = new TextBlock
        {
            Text = "GitHub",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _ghUserYearText = new TextBlock
        {
            Text = FormatGhSublabel(),
            FontSize = 11.5,
            Foreground = FrozenBrush(0x88, 0xFF, 0xFF, 0xFF),
            Margin = new Thickness(8, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var leftBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftBar.Children.Add(ghTitle);
        leftBar.Children.Add(_ghUserYearText);

        var prevYearBtn = MakeDarkCircleButton(new TextBlock
        {
            Text = "‹",
            FontSize = 14,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -2, 0, 0),
        }, 24, "Previous Year", () =>
        {
            _ghYear = Math.Max(2008, _ghYear - 1);
            UpdateGitHubYearControls();
            _ = LoadGitHubAsync();
        });

        _ghYearText = new TextBlock
        {
            Text = _ghYear.ToString(CultureInfo.InvariantCulture),
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = DarkPillFg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var yearPill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(4, 0, 4, 0),
            Background = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _ghYearText,
        };

        _ghNextYearBtn = MakeDarkCircleButton(new TextBlock
        {
            Text = "›",
            FontSize = 14,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -2, 0, 0),
        }, 24, "Next Year", () =>
        {
            if (_ghYear >= DateTime.Now.Year) return;
            _ghYear++;
            UpdateGitHubYearControls();
            _ = LoadGitHubAsync();
        });

        var userBtn = MakePillButton("User", activeWhite: false, tooltip: "Edit GitHub username", onClick: () =>
        {
            bool show = _ghUserEditRow.Visibility != Visibility.Visible;
            _ghUserEditRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            AdjustPopupBounds();
            if (show) Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { _ghUserBox.Focus(); _ghUserBox.SelectAll(); });
        });
        userBtn.Margin = new Thickness(8, 0, 0, 0);

        var syncBtn = MakePillButton("Sync", activeWhite: false, tooltip: "Refresh contributions", onClick: () =>
        {
            _ = LoadGitHubAsync();
        });
        syncBtn.Margin = new Thickness(5, 0, 0, 0);

        var rightBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightBar.Children.Add(prevYearBtn);
        rightBar.Children.Add(yearPill);
        rightBar.Children.Add(_ghNextYearBtn);
        rightBar.Children.Add(userBtn);
        rightBar.Children.Add(syncBtn);

        var topBar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        topBar.Children.Add(leftBar);
        topBar.Children.Add(rightBar);

        // Collapsible inline username editor (toggled by "User" pill)
        _ghUserBox = MakeBorderlessTextBox("GitHub username…", isReadOnly: false, monospace: false);
        _ghUserBox.Text = _ghUsername;
        _ghUserBox.VerticalAlignment = VerticalAlignment.Center;
        _ghUserBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SaveAndLoadGitHub();
            }
        };
        var saveUserBtn = MakePillButton("Save", activeWhite: true, tooltip: "Load GitHub user", onClick: SaveAndLoadGitHub);
        saveUserBtn.Margin = new Thickness(8, 0, 0, 0);

        var editGrid = new Grid();
        editGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        editGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        editGrid.Children.Add(_ghUserBox);
        Grid.SetColumn(saveUserBtn, 1);
        editGrid.Children.Add(saveUserBtn);

        _ghUserEditRow = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = SurfaceBg,
            BorderBrush = InputBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 6, 5),
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed,
            Child = editGrid,
        };

        // 4 KPI stat columns
        _ghStatTotal = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = TextPrimary };
        _ghStatTotalLabel = new TextBlock { Text = $"total in {_ghYear}", FontSize = 11, Foreground = TextMuted, Margin = new Thickness(0, 1, 0, 0) };
        _ghStatToday = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = TextPrimary };
        _ghStatStreak = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = TextPrimary };
        _ghStatLongest = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = TextPrimary };

        var kpiGrid = new UniformGrid { Columns = 4, Margin = new Thickness(0, 2, 0, 12) };
        kpiGrid.Children.Add(MakeKpiCol(_ghStatTotal, _ghStatTotalLabel));
        kpiGrid.Children.Add(MakeKpiCol(_ghStatToday, "today"));
        kpiGrid.Children.Add(MakeKpiCol(_ghStatStreak, "day streak"));
        kpiGrid.Children.Add(MakeKpiCol(_ghStatLongest, "longest"));

        // 53x7 Contribution Graph Card + Bottom Legend
        _ghGraphCanvas = new Canvas
        {
            Width = 53 * 10 - 1.5,
            Height = 7 * 10 - 1.5,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        _ghStatusText = new TextBlock
        {
            Text = "",
            FontSize = 11,
            Foreground = TextSubtle,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var legendPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        legendPanel.Children.Add(new TextBlock { Text = "Less", FontSize = 10.5, Foreground = TextSubtle, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        Color[] legendColors =
        {
            Color.FromRgb(0x1B, 0x1B, 0x1E),
            Color.FromRgb(0x0E, 0x44, 0x29),
            Color.FromRgb(0x00, 0x6D, 0x32),
            Color.FromRgb(0x26, 0xA6, 0x41),
            Color.FromRgb(0x39, 0xD3, 0x53),
        };
        foreach (var c in legendColors)
        {
            legendPanel.Children.Add(new Border
            {
                Width = 8.5,
                Height = 8.5,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(c),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        legendPanel.Children.Add(new TextBlock { Text = "More", FontSize = 10.5, Foreground = TextSubtle, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });

        var graphFooter = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        graphFooter.Children.Add(_ghStatusText);
        graphFooter.Children.Add(legendPanel);

        var graphStack = new StackPanel();
        graphStack.Children.Add(_ghGraphCanvas);
        graphFooter.Margin = new Thickness(0, 10, 0, 0);
        graphStack.Children.Add(graphFooter);

        var graphCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = SurfaceBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 12, 12, 10),
            Child = graphStack,
        };

        stack.Children.Add(topBar);
        stack.Children.Add(_ghUserEditRow);
        stack.Children.Add(kpiGrid);
        stack.Children.Add(graphCard);

        UpdateGitHubYearControls();
        return stack;
    }

    private static StackPanel MakeKpiCol(TextBlock valueTb, string label) =>
        MakeKpiCol(valueTb, new TextBlock { Text = label, FontSize = 11, Foreground = TextMuted, Margin = new Thickness(0, 1, 0, 0) });

    private static StackPanel MakeKpiCol(TextBlock valueTb, TextBlock labelTb)
    {
        var sp = new StackPanel();
        sp.Children.Add(valueTb);
        sp.Children.Add(labelTb);
        return sp;
    }

    private string FormatGhSublabel()
    {
        string userDisplay = string.IsNullOrWhiteSpace(_ghUsername) ? "no user" : $"@{_ghUsername}";
        return $"{userDisplay} · {_ghYear}";
    }

    private void SaveAndLoadGitHub()
    {
        _ghUsername = _ghUserBox.Text.Trim().TrimStart('@');
        SettingsStore.Current.OpenPixelGitHubUser = _ghUsername;
        SettingsStore.Save();
        _ghUserEditRow.Visibility = Visibility.Collapsed;
        UpdateGitHubYearControls();
        AdjustPopupBounds();
        _ = LoadGitHubAsync();
    }

    private void UpdateGitHubYearControls()
    {
        _ghYearText.Text = _ghYear.ToString(CultureInfo.InvariantCulture);
        _ghUserYearText.Text = FormatGhSublabel();
        _ghStatTotalLabel.Text = $"total in {_ghYear}";
        _ghNextYearBtn.IsEnabled = _ghYear < DateTime.Now.Year;
        _ghNextYearBtn.Opacity = _ghNextYearBtn.IsEnabled ? 1.0 : 0.35;
    }

    private async Task LoadGitHubAsync()
    {
        _ghLoaded = true;
        string user = (_ghUsername ?? "").Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(user))
        {
            _ghStatusText.Text = "Click User to set a GitHub username.";
            _ghStatTotal.Text = "—";
            _ghStatToday.Text = "—";
            _ghStatStreak.Text = "—";
            _ghStatLongest.Text = "—";
            _ghGraphCanvas.Children.Clear();
            return;
        }

        CancelToken(ref _githubCts);
        _githubCts = new CancellationTokenSource();
        var ct = _githubCts.Token;

        _ghStatusText.Text = $"Loading @{user} ({_ghYear})…";

        try
        {
            var data = await _githubService.FetchYearAsync(user, _ghYear, ct);
            if (ct.IsCancellationRequested) return;

            UpdateGitHubStats(data);
            _ghStatusText.Text = "";
            RenderGitHubGraph(data);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _ghStatusText.Text = $"Could not load @{user}: {ex.Message}";
                _ghGraphCanvas.Children.Clear();
            }
        }
    }

    private void UpdateGitHubStats(GitHubContribService.ContribYear data)
    {
        _ghStatTotal.Text = data.TotalContributions.ToString("N0", CultureInfo.InvariantCulture);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var byDate = new Dictionary<DateOnly, int>(data.Days.Count);
        foreach (var d in data.Days)
            byDate[d.Date] = d.Count;

        int todayCount = byDate.TryGetValue(today, out int tc) ? tc : 0;
        _ghStatToday.Text = todayCount.ToString("N0", CultureInfo.InvariantCulture);

        // Longest streak within the year's days
        int longest = 0, run = 0;
        DateOnly? prevDate = null;
        foreach (var d in data.Days.OrderBy(x => x.Date))
        {
            if (d.Count > 0)
            {
                run = prevDate.HasValue && d.Date == prevDate.Value.AddDays(1) ? run + 1 : 1;
                if (run > longest) longest = run;
            }
            else
            {
                run = 0;
            }
            prevDate = d.Date;
        }

        // Current / ending streak: for current year check backwards from today (or yesterday if today is 0);
        // for past years check backwards from Dec 31.
        int streak = 0;
        DateOnly anchor = data.Year == today.Year ? today : new DateOnly(data.Year, 12, 31);
        if (byDate.TryGetValue(anchor, out int ac) && ac == 0 && data.Year == today.Year)
            anchor = anchor.AddDays(-1);
        while (byDate.TryGetValue(anchor, out int c) && c > 0)
        {
            streak++;
            anchor = anchor.AddDays(-1);
        }

        _ghStatStreak.Text = streak.ToString("N0", CultureInfo.InvariantCulture);
        _ghStatLongest.Text = longest.ToString("N0", CultureInfo.InvariantCulture);
    }

    private void RenderGitHubGraph(GitHubContribService.ContribYear data)
    {
        _ghGraphCanvas.Children.Clear();

        var byDate = new Dictionary<DateOnly, GitHubContribService.ContribDay>(data.Days.Count);
        foreach (var d in data.Days)
            byDate[d.Date] = d;

        var jan1 = new DateOnly(data.Year, 1, 1);
        DateOnly start = jan1.AddDays(-(int)jan1.DayOfWeek);

        Brush[] palette =
        {
            FrozenBrush(0xFF, 0x1B, 0x1B, 0x1E),
            FrozenBrush(0xFF, 0x0E, 0x44, 0x29),
            FrozenBrush(0xFF, 0x00, 0x6D, 0x32),
            FrozenBrush(0xFF, 0x26, 0xA6, 0x41),
            FrozenBrush(0xFF, 0x39, 0xD3, 0x53),
        };

        for (int col = 0; col < 53; col++)
        {
            for (int row = 0; row < 7; row++)
            {
                DateOnly date = start.AddDays(col * 7 + row);
                if (date.Year != data.Year) continue;

                byDate.TryGetValue(date, out var day);
                int level = day != null ? Math.Clamp(day.Level, 0, 4) : 0;
                int count = day?.Count ?? 0;

                var cell = new Border
                {
                    Width = 8.5,
                    Height = 8.5,
                    CornerRadius = new CornerRadius(2),
                    Background = palette[level],
                    ToolTip = $"{date:yyyy-MM-dd}: {count} contributions",
                };
                Canvas.SetLeft(cell, col * 10.0);
                Canvas.SetTop(cell, row * 10.0);
                _ghGraphCanvas.Children.Add(cell);
            }
        }
    }

    // =========================================================================
    // Tab 6: Focus (Pomodoro + System Stats + Quick Reminders)
    // =========================================================================

    private UIElement BuildWellnessCard()
    {
        _wellnessRows = new UniformGrid { Columns = 2 };
        var testBtn = MakePillButton("Testar 💧", activeWhite: true, tooltip: "Mostra o lembrete caindo da Ilha", onClick: () =>
        {
            string id = WellnessTestIds[_wellnessTestIndex++ % WellnessTestIds.Length];
            WellnessReminderService.Instance.TriggerNow(id);
        });
        testBtn.HorizontalAlignment = HorizontalAlignment.Right;

        var head = new Grid();
        head.Children.Add(SectionHeader("Saúde & Lembretes"));
        head.Children.Add(testBtn);

        var card = new StackPanel();
        card.Children.Add(head);
        card.Children.Add(_wellnessRows);
        RefreshWellnessCard();
        return DarkCard(card, new Thickness(0, 0, 0, 10));
    }

    private void RefreshWellnessCard()
    {
        if (_wellnessRows == null) return;
        _wellnessRows.Children.Clear();
        var svc = WellnessReminderService.Instance;
        var s = SettingsStore.Current;
        var next = svc.GetNextUpcoming();
        foreach (var r in svc.AllReminders)
        {
            int interval = r.Id switch
            {
                "water" => s.WellnessWaterMinutes,
                "posture" => s.WellnessPostureMinutes,
                "eyes" => s.WellnessEyesMinutes,
                _ => s.WellnessStretchMinutes,
            };
            bool enabled = s.WellnessRemindersEnabled && interval > 0;
            string sub = !enabled ? "desligado"
                : next.Alert?.Id == r.Id ? $"em {(int)Math.Ceiling(next.Remaining.TotalMinutes)} min"
                : $"a cada {interval} min";
            var glyph = new TextBlock { Text = r.Glyph, FontSize = 14, Foreground = new SolidColorBrush(r.AccentColor), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Opacity = enabled ? 1 : 0.35 };
            glyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(new TextBlock { Text = r.Title.TrimEnd('!'), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary, TextTrimming = TextTrimming.CharacterEllipsis });
            texts.Children.Add(new TextBlock { Text = sub, FontSize = 10.5, Foreground = TextSubtle });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 6, 3) };
            row.Children.Add(glyph);
            row.Children.Add(texts);
            _wellnessRows.Children.Add(row);
        }
    }

    // =========================================================================
    // Tab 7: Shelf (File Hub / Prateleira)
    // =========================================================================

    private UIElement BuildShelfTab()
    {
        _shelfCountText = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center };
        _shelfDragAllBtn = MakePillButton("Arrastar tudo", activeWhite: true, tooltip: "Arraste para mover todos os arquivos de uma vez", onClick: () => { });
        _shelfDragAllBtn.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed) BeginShelfDrag(IslandShelfService.Instance.Items.ToArray(), _shelfDragAllBtn);
        };
        _shelfClearBtn = MakePillButton("Limpar", activeWhite: false, tooltip: "Esvaziar a Prateleira (não apaga arquivos)", onClick: () => IslandShelfService.Instance.Clear());
        _shelfClearBtn.Margin = new Thickness(6, 0, 0, 0);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(_shelfDragAllBtn);
        buttons.Children.Add(_shelfClearBtn);
        var head = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(_shelfCountText);
        head.Children.Add(buttons);

        _shelfEmptyHint = new TextBlock
        {
            Text = "Solte arquivos aqui\nA Prateleira guarda links para seus arquivos enquanto você troca de app. Nada é copiado ou movido.",
            FontSize = 11.5, Foreground = TextSubtle, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 34, 12, 34),
        };
        _shelfList = new StackPanel();
        var scroll = new ScrollViewer { MaxHeight = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _shelfList };

        var body = new StackPanel();
        body.Children.Add(head);
        body.Children.Add(_shelfEmptyHint);
        body.Children.Add(scroll);

        _shelfCard = DarkCard(body, new Thickness(18, 6, 18, 16));
        _shelfCard.AllowDrop = true;
        _shelfCard.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        _shelfCard.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) IslandShelfService.Instance.AddFiles(paths);
            e.Handled = true;
        };
        RefreshShelfTab();
        return _shelfCard;
    }

    private void OnShelfServiceChanged() => Dispatcher.BeginInvoke(RefreshShelfTab);

    private void RefreshShelfTab()
    {
        if (_shelfList == null) return;
        var items = IslandShelfService.Instance.Items.ToList();
        _shelfCountText.Text = items.Count == 0 ? "Prateleira" : $"Prateleira · {items.Count}";
        _shelfEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _shelfDragAllBtn.Visibility = _shelfClearBtn.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _shelfList.Children.Clear();
        foreach (var path in items)
        {
            string p = path;
            var icon = new Image { Width = 22, Height = 22, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            _ = ShellIcons.GetAsync(p, ShellIcons.PixelsFor(22)).ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result != null) Dispatcher.BeginInvoke(() => icon.Source = t.Result);
            });
            var name = new TextBlock { Text = System.IO.Path.GetFileName(p.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : p, FontSize = 12, Foreground = TextPrimary, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var remove = new TextBlock { Text = "✕", FontSize = 11, Foreground = TextSubtle, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) };
            remove.MouseLeftButtonUp += (_, e) => { e.Handled = true; IslandShelfService.Instance.RemoveFile(p); };
            DockPanel.SetDock(remove, System.Windows.Controls.Dock.Right);
            var row = new DockPanel { LastChildFill = true };
            row.Children.Add(remove);
            row.Children.Add(icon);
            row.Children.Add(name);
            var frame = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = row, ToolTip = p };
            frame.MouseEnter += (_, _) => frame.Background = new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255));
            frame.MouseLeave += (_, _) => frame.Background = Brushes.Transparent;
            frame.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed) BeginShelfDrag(new[] { p }, frame);
            };
            _shelfList.Children.Add(frame);
        }
    }

    private void BeginShelfDrag(string[] paths, DependencyObject source)
    {
        if (_draggingShelfOut || paths == null || paths.Length == 0) return;
        _draggingShelfOut = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths);
            DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Move);
            IslandShelfService.Instance.Reload();   // a move drops the file from its old place
        }
        catch { }
        finally { _draggingShelfOut = false; }
    }

    private UIElement BuildFocusTab()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 6, 18, 16) };

        // Pomodoro card
        _pomodoroReadout = new TextBlock
        {
            Text = "25:00",
            FontSize = 30,
            FontWeight = FontWeights.Bold,
            FontFamily = MonoFont,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var presets = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (int mins in new[] { 25, 15, 5 })
        {
            int m = mins;
            var pBtn = MakePillButton($"{m}m", activeWhite: false, tooltip: $"Set {m} min", onClick: () => FocusTimerService.Instance.Reset(TimeSpan.FromMinutes(m)));
            pBtn.Margin = new Thickness(0, 0, 4, 0);
            presets.Children.Add(pBtn);
        }

        _pomodoroStartText = new TextBlock
        {
            Text = "Start",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = DarkPillFg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _pomodoroStartBtn = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(4, 0, 4, 0),
            Background = Brushes.White,
            Cursor = Cursors.Hand,
            Child = _pomodoroStartText,
        };
        _pomodoroStartBtn.MouseEnter += (_, _) => _pomodoroStartBtn.Opacity = 0.88;
        _pomodoroStartBtn.MouseLeave += (_, _) => _pomodoroStartBtn.Opacity = 1.0;
        _pomodoroStartBtn.MouseLeftButtonUp += (_, _) =>
        {
            var svc = FocusTimerService.Instance;
            if (svc.IsRunning) svc.Pause();
            else if (svc.Remaining > TimeSpan.Zero && svc.Remaining < svc.Total) svc.Resume();
            else svc.Start(svc.Total);
        };

        var resetBtn = MakePillButton("Reset", activeWhite: false, tooltip: "Reset timer", onClick: () => FocusTimerService.Instance.Reset(FocusTimerService.Instance.Total));

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        controls.Children.Add(presets);
        controls.Children.Add(_pomodoroStartBtn);
        controls.Children.Add(resetBtn);

        var pomoRow = new Grid();
        pomoRow.Children.Add(_pomodoroReadout);
        pomoRow.Children.Add(controls);

        var pomoCard = new StackPanel();
        pomoCard.Children.Add(SectionHeader("Pomodoro Focus Timer"));
        pomoCard.Children.Add(pomoRow);
        stack.Children.Add(DarkCard(pomoCard, new Thickness(0, 0, 0, 10)));

        // System Stats card
        _cpuText = new TextBlock { Text = "CPU: 0%", FontSize = 11.5, Foreground = TextPrimary };
        _cpuBarFill = new Border { Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 0, Background = BrightBlue };
        var cpuTrack = new Border { Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 5, 0, 10), Background = TrackLineBrush, ClipToBounds = true, Child = _cpuBarFill };

        _ramText = new TextBlock { Text = "RAM: 0 / 0 GB (0%)", FontSize = 11.5, Foreground = TextPrimary };
        _ramBarFill = new Border { Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 0, Background = GreenDotBrush };
        var ramTrack = new Border { Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 5, 0, 10), Background = TrackLineBrush, ClipToBounds = true, Child = _ramBarFill };

        _ramOptimizeStatus = new TextBlock { Text = "", FontSize = 11, Foreground = TextSubtle, VerticalAlignment = VerticalAlignment.Center };

        var optBtn = MakePillButton("Optimize RAM", activeWhite: false, tooltip: "Trim working sets", onClick: () => _ = OptimizeRamAsync());
        optBtn.HorizontalAlignment = HorizontalAlignment.Right;
        var optRow = new Grid();
        optRow.Children.Add(_ramOptimizeStatus);
        optRow.Children.Add(optBtn);

        var statsStack = new StackPanel();
        statsStack.Children.Add(SectionHeader("System Stats"));
        statsStack.Children.Add(_cpuText);
        statsStack.Children.Add(cpuTrack);
        statsStack.Children.Add(_ramText);
        statsStack.Children.Add(ramTrack);
        statsStack.Children.Add(optRow);
        stack.Children.Add(DarkCard(statsStack, new Thickness(0, 0, 0, 10)));

        // Wellness card (falling reminders from the Dynamic Island)
        stack.Children.Add(BuildWellnessCard());

        // Quick Reminders card
        _reminderInput = MakeBorderlessTextBox("Add a quick reminder…", isReadOnly: false, monospace: false);
        _reminderInput.VerticalAlignment = VerticalAlignment.Center;
        _reminderInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                AddReminderFromInput();
            }
        };
        var addRemBtn = MakePillButton("+", activeWhite: true, tooltip: "Add reminder", onClick: AddReminderFromInput);
        addRemBtn.Margin = new Thickness(8, 0, 0, 0);

        var remInputGrid = new Grid();
        remInputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        remInputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        remInputGrid.Children.Add(_reminderInput);
        Grid.SetColumn(addRemBtn, 1);
        remInputGrid.Children.Add(addRemBtn);

        var remInputPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = SurfaceBg,
            BorderBrush = InputBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 6, 5),
            Margin = new Thickness(0, 0, 0, 8),
            Child = remInputGrid,
        };

        _remindersList = new StackPanel();
        var remScroll = new ScrollViewer
        {
            MaxHeight = 115,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _remindersList,
        };

        var remStack = new StackPanel();
        remStack.Children.Add(SectionHeader("Quick Reminders"));
        remStack.Children.Add(remInputPill);
        remStack.Children.Add(remScroll);
        stack.Children.Add(DarkCard(remStack));

        return stack;
    }

    private void OnFocusTick()
    {
        var svc = FocusTimerService.Instance;
        _pomodoroReadout.Text = $"{(int)svc.Remaining.TotalMinutes:D2}:{svc.Remaining.Seconds:D2}";
        _pomodoroStartText.Text = svc.IsRunning ? "Pause" : "Start";
    }

    private void UpdateSystemStats()
    {
        double cpu = SystemMetricsService.GetCpuPercent();
        var (usedGb, totalGb, ramPct) = SystemMetricsService.GetMemoryInfo();

        _cpuText.Text = $"CPU: {cpu:F0}%";
        double cpuTrackW = (_cpuBarFill.Parent as Border)?.ActualWidth ?? 430;
        if (cpuTrackW <= 0) cpuTrackW = 430;
        _cpuBarFill.Width = cpuTrackW * Math.Clamp(cpu / 100.0, 0, 1);

        _ramText.Text = $"RAM: {usedGb:F1} / {totalGb:F1} GB ({ramPct}%)";
        double ramTrackW = (_ramBarFill.Parent as Border)?.ActualWidth ?? 430;
        if (ramTrackW <= 0) ramTrackW = 430;
        _ramBarFill.Width = ramTrackW * Math.Clamp(ramPct / 100.0, 0, 1);
    }

    private async Task OptimizeRamAsync()
    {
        _ramOptimizeStatus.Text = "Optimizing memory…";
        double reclaimedMb = await Task.Run(SystemMetricsService.OptimizeMemory);
        _ramOptimizeStatus.Text = reclaimedMb > 0 ? $"Reclaimed {reclaimedMb:F1} MB" : "Memory trimmed";
        UpdateSystemStats();
    }

    private void AddReminderFromInput()
    {
        string text = _reminderInput.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        QuickRemindersService.Instance.Add(text);
        _reminderInput.Text = "";
        RefreshRemindersList();
    }

    private void RefreshRemindersList()
    {
        _remindersList.Children.Clear();
        var items = QuickRemindersService.Instance.GetAll();
        if (items.Count == 0)
        {
            _remindersList.Children.Add(new TextBlock { Text = "No reminders yet.", FontSize = 11.5, Foreground = TextSubtle });
            return;
        }

        foreach (var item in items)
        {
            var r = item;
            var checkGlyph = new TextBlock
            {
                Text = r.Done ? "\uE73E" : "",
                FontSize = 9,
                Foreground = DarkPillFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            checkGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

            var checkCircle = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 0, 9, 0),
                Background = r.Done ? Brushes.White : Brushes.Transparent,
                BorderBrush = r.Done ? Brushes.White : FrozenBrush(0x55, 0xFF, 0xFF, 0xFF),
                BorderThickness = new Thickness(1.2),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Child = checkGlyph,
            };
            checkCircle.MouseLeftButtonUp += (_, _) =>
            {
                QuickRemindersService.Instance.Toggle(r.Id);
                RefreshRemindersList();
            };

            var lbl = new TextBlock
            {
                Text = r.Text,
                FontSize = 12,
                Foreground = r.Done ? TextSubtle : TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                TextDecorations = r.Done ? TextDecorations.Strikethrough : null,
            };

            var del = new TextBlock
            {
                Text = "×",
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = TextSubtle,
                Padding = new Thickness(6, 0, 4, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
            };
            del.MouseEnter += (_, _) => del.Foreground = TextPrimary;
            del.MouseLeave += (_, _) => del.Foreground = TextSubtle;
            del.MouseLeftButtonUp += (_, _) =>
            {
                QuickRemindersService.Instance.Remove(r.Id);
                RefreshRemindersList();
            };

            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(checkCircle);
            Grid.SetColumn(lbl, 1);
            row.Children.Add(lbl);
            Grid.SetColumn(del, 2);
            row.Children.Add(del);
            _remindersList.Children.Add(row);
        }
    }

    // =========================================================================
    // Tab 7: Tools (OpenPixel Desktop Features Launcher)
    // =========================================================================

    private UIElement BuildToolsTab()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 6, 18, 16) };

        stack.Children.Add(MakeToolCard("\uE8C1", "Fullscreen BetterLyrics", "Immersive synced karaoke & ambient glow", () =>
        {
            CloseMenu();
            OpenPixelLyricsWindow.ShowOrFocus();
        }));
        stack.Children.Add(MakeToolCard("\uE7AD", "Radial File Converter (Win+Shift+Q)", "Convert images, PDFs, JSON, Markdown & media", () =>
        {
            CloseMenu();
            RadialFileConverter.ShowForExplorerOrPicker();
        }));
        stack.Children.Add(MakeToolCard("\uEF3C", "Color Picker (Win+Shift+C)", "Screen pixel loupe & instant HEX copy", () =>
        {
            CloseMenu();
            ColorPickerOverlay.Pick();
        }));
        stack.Children.Add(MakeToolCard("\uEB9F", "Desktop Wallpaper Picker (Win+Shift+W)", "Browse & apply desktop wallpapers quickly", () =>
        {
            CloseMenu();
            WallpaperPickerWindow.ShowOrFocus();
        }));

        // Easy Snap card with custom sleek toggle switch + preset pills (no default WPF CheckBox/ComboBox)
        var snapIcon = new TextBlock
        {
            Text = "\uE746",
            FontSize = 15,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        snapIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var snapIconBadge = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = PillBg,
            VerticalAlignment = VerticalAlignment.Top,
            Child = snapIcon,
        };

        var snapTitle = new TextBlock
        {
            Text = "Easy Snap Window Zones (Shift + Drag)",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _easySnapThumb = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _easySnapTrack = new Border
        {
            Width = 36,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(2),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _easySnapThumb,
        };
        _easySnapTrack.MouseLeftButtonUp += (_, _) =>
        {
            SettingsStore.Current.OpenPixelEasySnapEnabled = !SettingsStore.Current.OpenPixelEasySnapEnabled;
            SettingsStore.Save();
            RefreshToolsTab();
        };

        var snapHeader = new Grid();
        snapHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        snapHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        snapHeader.Children.Add(snapTitle);
        Grid.SetColumn(_easySnapTrack, 1);
        snapHeader.Children.Add(_easySnapTrack);

        var presetWrap = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        _easySnapPresetPills.Clear();
        foreach (var preset in EasySnapService.Presets)
        {
            string p = preset;
            var lbl = new TextBlock
            {
                Text = p,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 5, 5),
                Cursor = Cursors.Hand,
                Child = lbl,
            };
            pill.MouseLeftButtonUp += (_, _) =>
            {
                SettingsStore.Current.OpenPixelEasySnapPreset = p;
                SettingsStore.Save();
                RefreshToolsTab();
            };
            _easySnapPresetPills[p] = (pill, lbl);
            presetWrap.Children.Add(pill);
        }

        var snapRight = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        snapRight.Children.Add(snapHeader);
        snapRight.Children.Add(presetWrap);

        var snapGrid = new Grid();
        snapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        snapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        snapGrid.Children.Add(snapIconBadge);
        Grid.SetColumn(snapRight, 1);
        snapGrid.Children.Add(snapRight);

        stack.Children.Add(DarkCard(snapGrid));
        RefreshToolsTab();
        return stack;
    }

    private void RefreshToolsTab()
    {
        bool enabled = SettingsStore.Current.OpenPixelEasySnapEnabled;
        _easySnapTrack.Background = enabled ? AccentBlue : FrozenBrush(0x2A, 0xFF, 0xFF, 0xFF);
        _easySnapThumb.HorizontalAlignment = enabled ? HorizontalAlignment.Right : HorizontalAlignment.Left;

        string activePreset = EasySnapService.Instance.ActivePreset;
        foreach (var (preset, (pill, lbl)) in _easySnapPresetPills)
        {
            bool active = string.Equals(preset, activePreset, StringComparison.OrdinalIgnoreCase);
            pill.Background = active ? Brushes.White : PillBg;
            lbl.Foreground = active ? DarkPillFg : TextSecondary;
            lbl.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
        }
    }

    private static Border MakeToolCard(string glyph, string title, string subtitle, Action onClick)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = 15,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var iconBadge = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = PillBg,
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon,
        };

        var titleTb = new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary };
        var subTb = new TextBlock { Text = subtitle, FontSize = 11, Foreground = TextMuted, Margin = new Thickness(0, 1, 0, 0) };

        var textCol = new StackPanel { Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(titleTb);
        textCol.Children.Add(subTb);

        var chevron = new TextBlock { Text = "\uE76C", FontSize = 11, Foreground = TextSubtle, VerticalAlignment = VerticalAlignment.Center };
        chevron.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(iconBadge);
        Grid.SetColumn(textCol, 1);
        row.Children.Add(textCol);
        Grid.SetColumn(chevron, 2);
        row.Children.Add(chevron);

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = row,
        };
        card.MouseEnter += (_, _) => card.Background = CardHoverBg;
        card.MouseLeave += (_, _) => card.Background = CardBg;
        card.MouseLeftButtonUp += (_, _) => onClick();
        return card;
    }

    // =========================================================================
    // Custom Sleek Horizontal Slider (No default WPF blue Slider!)
    // =========================================================================

    private sealed class ThinTrackSlider
    {
        public Grid Root { get; }
        public event Action<double> ValueChanged;

        private readonly Border _track;
        private readonly Border _fill;
        private readonly Border _thumb;
        private double _value;
        private bool _dragging;
        private bool _enabled = true;

        public double Value
        {
            get => _value;
            set
            {
                double clamped = Math.Clamp(value, 0, 100);
                if (Math.Abs(_value - clamped) < 0.01) return;
                _value = clamped;
                UpdateVisual();
            }
        }

        public bool IsEnabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                Root.IsHitTestVisible = value;
                Root.Opacity = value ? 1.0 : 0.4;
            }
        }

        public ThinTrackSlider(double width, double height, double trackHeight, bool showThumb)
        {
            double radius = trackHeight * 0.5;
            _fill = new Border
            {
                Height = trackHeight,
                CornerRadius = new CornerRadius(radius),
                Background = BrightBlue,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Width = 0,
            };

            _track = new Border
            {
                Height = trackHeight,
                CornerRadius = new CornerRadius(radius),
                Background = TrackLineBrush,
                VerticalAlignment = VerticalAlignment.Center,
                ClipToBounds = true,
                Child = _fill,
            };

            Root = new Grid
            {
                Height = height,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (!double.IsNaN(width)) Root.Width = width;
            Root.Children.Add(_track);

            if (showThumb)
            {
                _thumb = new Border
                {
                    Width = 9,
                    Height = 9,
                    CornerRadius = new CornerRadius(4.5),
                    Background = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                };
                Root.Children.Add(_thumb);
            }

            Root.SizeChanged += (_, _) => UpdateVisual();
            Root.MouseLeftButtonDown += (_, e) =>
            {
                if (!_enabled) return;
                _dragging = true;
                Root.CaptureMouse();
                UpdateFromMouse(e);
            };
            Root.MouseMove += (_, e) =>
            {
                if (_dragging) UpdateFromMouse(e);
            };
            Root.MouseLeftButtonUp += (_, e) =>
            {
                if (!_dragging) return;
                _dragging = false;
                Root.ReleaseMouseCapture();
                UpdateFromMouse(e);
            };
            Root.MouseWheel += (_, e) =>
            {
                if (!_enabled) return;
                double next = Math.Clamp(_value + (e.Delta > 0 ? 4 : -4), 0, 100);
                if (Math.Abs(next - _value) >= 0.01)
                {
                    _value = next;
                    UpdateVisual();
                    ValueChanged?.Invoke(_value);
                }
                e.Handled = true;
            };
        }

        private void UpdateFromMouse(MouseEventArgs e)
        {
            double w = Root.ActualWidth;
            if (w <= 0) return;
            double pct = Math.Clamp(e.GetPosition(Root).X / w, 0, 1) * 100.0;
            _value = pct;
            UpdateVisual();
            ValueChanged?.Invoke(_value);
        }

        private void UpdateVisual()
        {
            double w = Root.ActualWidth > 0 ? Root.ActualWidth : (!double.IsNaN(Root.Width) ? Root.Width : 0);
            if (w <= 0) return;
            double f = Math.Clamp(_value / 100.0, 0, 1);
            double fillW = w * f;
            _fill.Width = fillW;
            if (_thumb != null)
            {
                double x = Math.Clamp(fillW - _thumb.Width * 0.5, 0, Math.Max(0, w - _thumb.Width));
                _thumb.Margin = new Thickness(x, 0, 0, 0);
            }
        }
    }

    // =========================================================================
    // Shared Dark Notch UI Helpers
    // =========================================================================

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private static Border DarkCard(UIElement child, Thickness? margin = null, Thickness? padding = null) => new()
    {
        CornerRadius = new CornerRadius(12),
        Padding = padding ?? new Thickness(12),
        Margin = margin ?? new Thickness(0),
        Background = CardBg,
        BorderBrush = CardBorder,
        BorderThickness = new Thickness(1),
        Child = child,
    };

    private static TextBlock SectionHeader(string title, double marginBottom = 8) => new()
    {
        Text = title,
        FontSize = 12,
        FontWeight = FontWeights.SemiBold,
        Foreground = TextPrimary,
        Margin = new Thickness(0, 0, 0, marginBottom),
    };

    private static TextBlock SubLabel(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = TextMuted,
    };

    private static Border MakeDarkCircleButton(UIElement content, double size, string tooltip, Action onClick)
    {
        var b = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.5),
            Background = CircleBtnBg,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = content,
        };
        b.MouseEnter += (_, _) => b.Background = CircleBtnHoverBg;
        b.MouseLeave += (_, _) => b.Background = CircleBtnBg;
        b.MouseLeftButtonUp += (_, _) => onClick();
        return b;
    }

    private static Border MakePillButton(string text, bool activeWhite, string tooltip, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = activeWhite ? FontWeights.Bold : FontWeights.Medium,
            Foreground = activeWhite ? DarkPillFg : FrozenBrush(0xFF, 0xE5, 0xE5, 0xEA),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var b = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 3, 10, 3),
            Background = activeWhite ? Brushes.White : PillBg,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            VerticalAlignment = VerticalAlignment.Center,
            Child = tb,
        };
        b.MouseEnter += (_, _) =>
        {
            if (activeWhite) b.Opacity = 0.88;
            else b.Background = PillHoverBg;
        };
        b.MouseLeave += (_, _) =>
        {
            if (activeWhite) b.Opacity = 1.0;
            else b.Background = PillBg;
        };
        b.MouseLeftButtonUp += (_, _) => onClick();
        return b;
    }

    private static TextBox MakeBorderlessTextBox(string placeholder, bool isReadOnly, bool monospace, Brush foreground = null)
    {
        var tb = new TextBox
        {
            IsReadOnly = isReadOnly,
            FontSize = monospace ? 11.5 : 12.5,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = foreground ?? TextPrimary,
            CaretBrush = TextPrimary,
            Tag = placeholder,
        };
        if (monospace) tb.FontFamily = MonoFont;

        var template = new ControlTemplate(typeof(TextBox));
        var inner = new FrameworkElementFactory(typeof(Grid));
        var sv = new FrameworkElementFactory(typeof(ScrollViewer));
        sv.Name = "PART_ContentHost";
        inner.AppendChild(sv);

        if (!isReadOnly && !string.IsNullOrEmpty(placeholder))
        {
            var wm = new FrameworkElementFactory(typeof(TextBlock));
            wm.Name = "Watermark";
            wm.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(FrameworkElement.TagProperty));
            wm.SetValue(TextBlock.ForegroundProperty, TextSubtle);
            wm.SetValue(UIElement.IsHitTestVisibleProperty, false);
            wm.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 0, 0));
            wm.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            wm.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            inner.AppendChild(wm);

            var emptyTrigger = new Trigger { Property = TextBox.TextProperty, Value = "" };
            emptyTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Watermark"));
            template.Triggers.Add(emptyTrigger);
        }

        template.VisualTree = inner;
        tb.Template = template;
        return tb;
    }

    private static void CancelToken(ref CancellationTokenSource cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); cts.Dispose(); } catch { }
        cts = null;
    }

    private static string FormatTime(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private static string FormatTokens(long n) =>
        n >= 1_000_000 ? $"{n / 1_000_000.0:F1}M" :
        n >= 1_000 ? $"{n / 1_000.0:F1}K" :
        n.ToString("N0", CultureInfo.InvariantCulture);
}
