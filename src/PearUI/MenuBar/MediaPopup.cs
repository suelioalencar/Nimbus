using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PearUI.Core;
using PearUI.Native;
using PearUI.OpenPixel;
using PearUI.Shell;
using PearUI.Themes;

namespace PearUI.MenuBar;

/// <summary>
/// OpenPixel Hub popup: 7-tab command center featuring Media Player + Synced Lyrics,
/// Per-App Audio Mixer, Inline Terminal, Local AI + Token Monitor, GitHub Contributions,
/// Focus Timer + System Stats + Reminders, and Desktop Tools.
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
        (HubTab.Tools, "Tools", "\uE90F"),
    };

    private static readonly string[] ProgressStyles = { "Wave", "Pixels", "SongShape", "Simple" };

    // Shared inline terminal state so CWD, output, and history persist across popup openings
    private static readonly InlineTerminalService SharedTerminal = new();
    private static readonly StringBuilder SharedTerminalOutput = new();
    private static readonly List<string> SharedTerminalHistory = new();

    private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<HubTab, Border> _tabButtons = new();
    private readonly Dictionary<HubTab, (TextBlock Icon, TextBlock Label)> _tabTexts = new();
    private readonly Dictionary<HubTab, UIElement> _tabViews = new();
    private readonly Grid _tabHost = new();
    private HubTab _activeTab = HubTab.Music;

    // Cancellation tokens for async background tasks
    private CancellationTokenSource _lyricsCts;
    private CancellationTokenSource _terminalCts;
    private CancellationTokenSource _aiCts;
    private CancellationTokenSource _githubCts;

    // ---- Tab 1: Music ----
    private Border _musicCard;
    private Border _musicBackdropGrad;
    private Border _musicBackdropScrim;
    private Image _artImage;
    private TextBlock _artPlaceholder;
    private Border _sourceAppBadge;
    private Image _sourceAppIcon;
    private TextBlock _titleText;
    private TextBlock _artistText;
    private TextBlock _albumSourceText;
    private Grid _progressHost;
    private Canvas _progressCanvas;
    private TextBlock _elapsedText;
    private TextBlock _remainingText;
    private Border _progressStyleBtn;
    private TextBlock _progressStyleLabel;
    private Button _prevBtn;
    private Button _playBtn;
    private Button _nextBtn;
    private TextBlock _playGlyph;
    private Border _masterMuteBtn;
    private TextBlock _masterMuteGlyph;
    private Slider _musicVolSlider;
    private bool _updatingMusicVol;
    private Border _loopPill;
    private TextBlock _loopIcon;
    private TextBlock _loopLabel;
    private Border _paletteToggle;
    private TextBlock _paletteIcon;
    private Border _lyricsToggle;
    private TextBlock _lyricsIcon;
    private Border _lyricsBox;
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
    private Slider _mixerMasterSlider;
    private Border _mixerMuteBtn;
    private TextBlock _mixerMuteGlyph;
    private TextBlock _mixerVolPct;
    private StackPanel _brightnessPanel;
    private Slider _brightnessSlider;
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
    private TextBox _termOutputBox;
    private TextBox _termInputBox;
    private Button _termRunBtn;
    private int _termHistoryIndex = -1;
    private bool _termBusy;

    // ---- Tab 4: AI ----
    private WrapPanel _aiToolsBar;
    private TextBlock _aiTodayTokens;
    private TextBlock _aiWeekTokens;
    private TextBlock _aiModelsText;
    private TextBox _aiPromptBox;
    private Button _aiAskBtn;
    private TextBox _aiResponseBox;
    private string _preferredAiTool;
    private bool _aiLoaded;
    private bool _aiBusy;

    // ---- Tab 5: GitHub ----
    private readonly GitHubContribService _githubService = new();
    private TextBox _ghUserBox;
    private TextBlock _ghYearText;
    private Border _ghNextYearBtn;
    private TextBlock _ghSummaryText;
    private Canvas _ghGraphCanvas;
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
    private TextBox _reminderInput;
    private StackPanel _remindersList;

    // ---- Tab 7: Tools ----
    private CheckBox _easySnapSwitch;
    private ComboBox _easySnapCombo;
    private bool _updatingTools;

    public MediaPopup() : base(480)
    {
        FallbackCornerRadius = 16;

        var tabBar = BuildTabBar();

        _tabViews[HubTab.Music] = BuildMusicTab();
        _tabViews[HubTab.Mixer] = BuildMixerTab();
        _tabViews[HubTab.Terminal] = BuildTerminalTab();
        _tabViews[HubTab.AI] = BuildAiTab();
        _tabViews[HubTab.GitHub] = BuildGitHubTab();
        _tabViews[HubTab.Focus] = BuildFocusTab();
        _tabViews[HubTab.Tools] = BuildToolsTab();

        foreach (var (tab, view) in _tabViews)
        {
            view.Visibility = tab == _activeTab ? Visibility.Visible : Visibility.Collapsed;
            _tabHost.Children.Add(view);
        }

        var root = new StackPanel { Margin = new Thickness(14, 12, 14, 14) };
        root.Children.Add(tabBar);
        root.Children.Add(_tabHost);
        Content = root;

        UpdateTabStyles();

        _tickTimer.Tick += OnTick;
        Closed += OnPopupClosed;
        ApplyMediaState(new RichMediaState { HasSession = false });
    }

    protected override async void OnShown()
    {
        SystemStatus.MediaChanged += OnMediaChanged;
        FocusTimerService.Instance.Tick += OnFocusTick;
        OnFocusTick();
        _tickTimer.Start();
        await PollMediaAsync();
        RefreshMasterAudio();
    }

    private void OnPopupClosed(object sender, EventArgs e)
    {
        _tickTimer.Stop();
        SystemStatus.MediaChanged -= OnMediaChanged;
        FocusTimerService.Instance.Tick -= OnFocusTick;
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
    // Top Tab Bar
    // =========================================================================

    private Border BuildTabBar()
    {
        var strip = new UniformGrid { Rows = 1, Columns = TabDefs.Length };
        foreach (var (tab, title, glyph) in TabDefs)
        {
            var icon = new TextBlock
            {
                Text = glyph,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
            };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

            var label = new TextBlock
            {
                Text = title,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(icon);
            content.Children.Add(label);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 5, 6, 5),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = content,
            };

            var capturedTab = tab;
            pill.MouseEnter += (_, _) =>
            {
                if (_activeTab != capturedTab)
                    pill.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
            };
            pill.MouseLeave += (_, _) =>
            {
                if (_activeTab != capturedTab)
                {
                    pill.ClearValue(Border.BackgroundProperty);
                    pill.Background = Brushes.Transparent;
                }
            };
            pill.MouseLeftButtonUp += (_, _) => SwitchTab(capturedTab);

            _tabButtons[tab] = pill;
            _tabTexts[tab] = (icon, label);
            strip.Children.Add(pill);
        }

        var container = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 12),
            Child = strip,
        };
        container.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
        container.PreviewMouseWheel += (_, e) =>
        {
            int idx = Array.FindIndex(TabDefs, t => t.Tab == _activeTab);
            int delta = e.Delta > 0 ? -1 : 1;
            int next = (idx + delta + TabDefs.Length) % TabDefs.Length;
            SwitchTab(TabDefs[next].Tab);
            e.Handled = true;
        };
        return container;
    }

    private void SwitchTab(HubTab tab)
    {
        if (_activeTab == tab) return;
        _activeTab = tab;

        foreach (var (t, view) in _tabViews)
            view.Visibility = t == tab ? Visibility.Visible : Visibility.Collapsed;

        UpdateTabStyles();

        Width = tab is HubTab.Terminal or HubTab.GitHub ? 600 : 480;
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
                _termCwdText.Text = SharedTerminal.CurrentDirectory;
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
        foreach (var (tab, pill) in _tabButtons)
        {
            bool active = tab == _activeTab;
            var (icon, label) = _tabTexts[tab];
            if (active)
            {
                pill.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
                icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
                label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
                label.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                pill.ClearValue(Border.BackgroundProperty);
                pill.Background = Brushes.Transparent;
                icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
                label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
                label.FontWeight = FontWeights.Medium;
            }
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
    // Tab 1: Music (Media Player + Inline Synced Lyrics)
    // =========================================================================

    private UIElement BuildMusicTab()
    {
        _musicBackdropGrad = new Border { Visibility = Visibility.Collapsed };
        _musicBackdropScrim = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0x12, 0x14, 0x18)),
            Visibility = Visibility.Collapsed,
        };

        // Top row: 76x76 art + 22x22 app badge + Track metadata
        _artPlaceholder = new TextBlock
        {
            Text = "\uE8D6",
            FontSize = 28,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.55,
        };
        _artPlaceholder.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _artImage = new Image { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_artImage, BitmapScalingMode.HighQuality);

        var artClip = new Border
        {
            Width = 76,
            Height = 76,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = new Grid { Children = { _artPlaceholder, _artImage } },
        };
        artClip.SetResourceReference(Border.BackgroundProperty, "Brush.Track");

        _sourceAppIcon = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_sourceAppIcon, BitmapScalingMode.HighQuality);
        _sourceAppBadge = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x14, 0x16, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0.8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -4, -4),
            Visibility = Visibility.Collapsed,
            Child = _sourceAppIcon,
        };

        var artHost = new Grid
        {
            Width = 76,
            Height = 76,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        artHost.Children.Add(artClip);
        artHost.Children.Add(_sourceAppBadge);

        _titleText = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _artistText = new TextBlock
        {
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        };
        _albumSourceText = new TextBlock
        {
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var metaStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        metaStack.Children.Add(_titleText);
        metaStack.Children.Add(_artistText);
        metaStack.Children.Add(_albumSourceText);

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.Children.Add(artHost);
        Grid.SetColumn(metaStack, 1);
        topRow.Children.Add(metaStack);

        // Interactive Progress Bar (Height = 20)
        _progressCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        _progressHost = new Grid
        {
            Height = 20,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 12, 0, 2),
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

        // Times + Style-cycle button
        _elapsedText = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _remainingText = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };

        _progressStyleLabel = new TextBlock
        {
            Text = NormalizeProgressStyle(SettingsStore.Current.OpenPixelProgressStyle),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _progressStyleBtn = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "Cycle progress bar style (Wave / Pixels / SongShape / Simple)",
            Child = _progressStyleLabel,
        };
        _progressStyleBtn.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
        _progressStyleBtn.MouseLeftButtonUp += (_, _) => CycleProgressStyle();

        var rightTime = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightTime.Children.Add(_remainingText);
        rightTime.Children.Add(_progressStyleBtn);

        var timeRow = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        timeRow.Children.Add(_elapsedText);
        timeRow.Children.Add(rightTime);

        // Transport Controls row: Prev, Play/Pause circle, Next
        _prevBtn = TransportIconButton("\uE892", 18, async () =>
        {
            await OpenPixelMediaService.Instance.PreviousAsync();
            await Task.Delay(150);
            await PollMediaAsync();
        });
        _playGlyph = new TextBlock
        {
            Text = "\uE768",
            FontSize = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _playGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var playCircle = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(21),
            IsHitTestVisible = false,
            Child = _playGlyph,
        };
        playCircle.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        _playBtn = TransportIconButton(null, 0, async () =>
        {
            await OpenPixelMediaService.Instance.PlayPauseAsync();
            await Task.Delay(120);
            await PollMediaAsync();
        });
        _playBtn.Width = 52;
        _playBtn.Height = 46;
        _playBtn.Content = playCircle;

        _nextBtn = TransportIconButton("\uE893", 18, async () =>
        {
            await OpenPixelMediaService.Instance.NextAsync();
            await Task.Delay(150);
            await PollMediaAsync();
        });

        var transportRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 6),
        };
        transportRow.Children.Add(_prevBtn);
        transportRow.Children.Add(_playBtn);
        transportRow.Children.Add(_nextBtn);

        // Action & Volume row
        _masterMuteGlyph = new TextBlock
        {
            Text = "\uE767",
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _masterMuteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _masterMuteBtn = MakeMiniCircleButton(_masterMuteGlyph, "Mute / Unmute", () =>
        {
            AudioVolume.SetMute(!AudioVolume.GetMute());
            RefreshMasterAudio();
        });

        _musicVolSlider = new Slider
        {
            Width = 80,
            Minimum = 0,
            Maximum = 100,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0),
            ToolTip = "Master Volume",
        };
        _musicVolSlider.SetResourceReference(StyleProperty, "ThinSlider");
        _musicVolSlider.ValueChanged += (_, e) =>
        {
            if (_updatingMusicVol) return;
            AudioVolume.SetVolume((float)(e.NewValue / 100.0));
            RefreshMasterAudio(skipSlider: true);
        };

        var volGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        volGroup.Children.Add(_masterMuteBtn);
        volGroup.Children.Add(_musicVolSlider);

        _loopIcon = new TextBlock { Text = "\uE8EE", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        _loopIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _loopLabel = new TextBlock { Text = "Loop", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        var loopInner = new StackPanel { Orientation = Orientation.Horizontal };
        loopInner.Children.Add(_loopIcon);
        loopInner.Children.Add(_loopLabel);
        _loopPill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 5, 0),
            Cursor = Cursors.Hand,
            ToolTip = "Toggle Auto-Loop",
            Child = loopInner,
        };
        _loopPill.MouseLeftButtonUp += (_, _) =>
        {
            OpenPixelMediaService.Instance.LoopEnabled = !OpenPixelMediaService.Instance.LoopEnabled;
            UpdateMusicToggleButtons();
        };

        _paletteIcon = new TextBlock { Text = "\uE790", FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _paletteIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _paletteToggle = MakeMiniCircleButton(_paletteIcon, "Toggle Album Color Backdrop", () =>
        {
            SettingsStore.Current.OpenPixelAlbumBackdrop = !SettingsStore.Current.OpenPixelAlbumBackdrop;
            SettingsStore.Save();
            ApplyMusicCardTheme();
            UpdateMusicToggleButtons();
            RedrawProgressVisual();
        });
        _paletteToggle.Margin = new Thickness(0, 0, 5, 0);

        _lyricsIcon = new TextBlock { Text = "\uE8C1", FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _lyricsIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _lyricsToggle = MakeMiniCircleButton(_lyricsIcon, "Toggle Inline Synced Lyrics", () =>
        {
            _inlineLyricsExpanded = !_inlineLyricsExpanded;
            _lyricsBox.Visibility = _inlineLyricsExpanded ? Visibility.Visible : Visibility.Collapsed;
            UpdateMusicToggleButtons();
            if (_inlineLyricsExpanded && _mediaState.HasSession && _lyrics.Count == 0 && !_lyricsLoading)
                _ = FetchInlineLyricsAsync(_mediaState);
            AdjustPopupBounds();
        });
        _lyricsToggle.Margin = new Thickness(0, 0, 5, 0);

        var fsIcon = new TextBlock { Text = "\uE740", FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        fsIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var fsBtn = MakeMiniCircleButton(fsIcon, "Fullscreen BetterLyrics", () =>
        {
            CloseMenu();
            OpenPixelLyricsWindow.ShowOrFocus();
        });

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightActions.Children.Add(_loopPill);
        rightActions.Children.Add(_paletteToggle);
        rightActions.Children.Add(_lyricsToggle);
        rightActions.Children.Add(fsBtn);

        var actionRow = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        actionRow.Children.Add(volGroup);
        actionRow.Children.Add(rightActions);

        // Inline Synced Lyrics panel
        _lyricsStack = new StackPanel { Margin = new Thickness(4, 4, 4, 4) };
        _lyricsScroll = new ScrollViewer
        {
            MaxHeight = 165,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _lyricsStack,
        };
        _lyricsBox = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 10, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x36, 0x00, 0x00, 0x00)),
            Visibility = Visibility.Collapsed,
            Child = _lyricsScroll,
        };

        var cardContent = new StackPanel { Margin = new Thickness(14) };
        cardContent.Children.Add(topRow);
        cardContent.Children.Add(_progressHost);
        cardContent.Children.Add(timeRow);
        cardContent.Children.Add(transportRow);
        cardContent.Children.Add(actionRow);
        cardContent.Children.Add(_lyricsBox);

        var cardLayers = new Grid();
        cardLayers.Children.Add(_musicBackdropGrad);
        cardLayers.Children.Add(_musicBackdropScrim);
        cardLayers.Children.Add(cardContent);

        _musicCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Child = cardLayers,
        };

        UpdateMusicToggleButtons();
        ApplyMusicCardTheme();
        return _musicCard;
    }

    private Button TransportIconButton(string glyph, double size, Func<Task> click)
    {
        TextBlock tb = null;
        if (glyph != null)
        {
            tb = new TextBlock
            {
                Text = glyph,
                FontSize = size,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            tb.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        }

        var btn = new Button
        {
            Content = tb,
            Width = 42,
            Height = 46,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            Template = FlatButtonTemplate(),
        };
        btn.Click += async (_, _) => { try { await click(); } catch { } };
        return btn;
    }

    private Border MakeMiniCircleButton(TextBlock icon, string tooltip, Action onClick)
    {
        var b = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = icon,
        };
        b.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        b.MouseLeftButtonUp += (_, _) => onClick();
        return b;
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
            _albumSourceText.Text = "";
            _albumSourceText.Visibility = Visibility.Collapsed;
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

            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(state.Album)) parts.Add(state.Album);
            if (!string.IsNullOrWhiteSpace(state.SourceAppName)) parts.Add(state.SourceAppName);
            _albumSourceText.Text = string.Join(" · ", parts);
            _albumSourceText.Visibility = parts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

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

        ApplyMusicCardTheme();
        UpdateMusicToggleButtons();
        UpdateTimeLabels();
        RedrawProgressVisual();
        UpdateActiveInlineLyric();
    }

    private void ApplyMusicCardTheme()
    {
        bool backdropActive = SettingsStore.Current.OpenPixelAlbumBackdrop && _mediaState.HasSession;
        if (backdropActive)
        {
            _musicCard.ClearValue(Border.BackgroundProperty);
            _musicCard.Background = Brushes.Transparent;
            _musicBackdropGrad.Background = new LinearGradientBrush(
                _mediaState.DominantColor,
                _mediaState.SecondaryColor,
                35);
            _musicBackdropGrad.Visibility = Visibility.Visible;
            _musicBackdropScrim.Visibility = Visibility.Visible;

            var white = Brushes.White;
            var subWhite = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
            var mutedWhite = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));

            _titleText.Foreground = white;
            _artistText.Foreground = subWhite;
            _albumSourceText.Foreground = mutedWhite;
            _elapsedText.Foreground = mutedWhite;
            _remainingText.Foreground = mutedWhite;
            _progressStyleLabel.Foreground = white;
            _artPlaceholder.Foreground = white;
            _prevBtn.Foreground = white;
            _playBtn.Foreground = white;
            _nextBtn.Foreground = white;
            _playGlyph.Foreground = white;
            _masterMuteGlyph.Foreground = white;
            foreach (var b in new[] { _masterMuteBtn, _paletteToggle, _lyricsToggle })
            {
                if (b == _paletteToggle && SettingsStore.Current.OpenPixelAlbumBackdrop) continue;
                if (b == _lyricsToggle && _inlineLyricsExpanded) continue;
                b.Background = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
            }
            _lyricsBox.Background = new SolidColorBrush(Color.FromArgb(0x40, 0x00, 0x00, 0x00));
        }
        else
        {
            _musicBackdropGrad.Visibility = Visibility.Collapsed;
            _musicBackdropScrim.Visibility = Visibility.Collapsed;
            _musicCard.SetResourceReference(Border.BackgroundProperty, "Brush.GlassCard");

            _titleText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            _artistText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            _artistText.Opacity = 0.82;
            _albumSourceText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
            _elapsedText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
            _remainingText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
            _progressStyleLabel.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            _artPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            _prevBtn.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
            _playBtn.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
            _nextBtn.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
            _playGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            _masterMuteGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            _masterMuteBtn.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
            _lyricsBox.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
        }
    }

    private void UpdateMusicToggleButtons()
    {
        bool backdrop = SettingsStore.Current.OpenPixelAlbumBackdrop && _mediaState.HasSession;

        bool loop = OpenPixelMediaService.Instance.LoopEnabled;
        if (loop)
        {
            _loopPill.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
            _loopIcon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
            _loopLabel.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
        }
        else
        {
            if (backdrop)
            {
                _loopPill.Background = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
                _loopIcon.Foreground = Brushes.White;
                _loopLabel.Foreground = Brushes.White;
            }
            else
            {
                _loopPill.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
                _loopIcon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
                _loopLabel.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            }
        }

        ApplyCircleToggle(_paletteToggle, _paletteIcon, SettingsStore.Current.OpenPixelAlbumBackdrop, backdrop);
        ApplyCircleToggle(_lyricsToggle, _lyricsIcon, _inlineLyricsExpanded, backdrop);
    }

    private static void ApplyCircleToggle(Border btn, TextBlock icon, bool active, bool darkBackdrop)
    {
        if (active)
        {
            btn.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
        }
        else if (darkBackdrop)
        {
            btn.Background = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
            icon.Foreground = Brushes.White;
        }
        else
        {
            btn.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        }
    }

    private void CycleProgressStyle()
    {
        string cur = NormalizeProgressStyle(SettingsStore.Current.OpenPixelProgressStyle);
        int idx = Array.IndexOf(ProgressStyles, cur);
        string next = ProgressStyles[(idx + 1) % ProgressStyles.Length];
        SettingsStore.Current.OpenPixelProgressStyle = next;
        SettingsStore.Save();
        _progressStyleLabel.Text = next;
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
            _remainingText.Text = "";
        }
    }

    private void RedrawProgressVisual()
    {
        _progressCanvas.Children.Clear();
        double w = _progressHost.ActualWidth;
        if (w <= 4) return;
        const double h = 20.0;
        const double cy = h / 2.0;

        double f = _duration > TimeSpan.Zero ? Math.Clamp(_interpolatedPos.TotalSeconds / _duration.TotalSeconds, 0, 1) : 0;
        double px = w * f;

        bool backdrop = SettingsStore.Current.OpenPixelAlbumBackdrop && _mediaState.HasSession;
        Brush playedBrush = backdrop ? Brushes.White : (Brush)FindResource("Brush.Accent");
        Brush unplayedBrush = backdrop
            ? new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF))
            : (Brush)FindResource("Brush.Track");

        string style = NormalizeProgressStyle(SettingsStore.Current.OpenPixelProgressStyle);
        _progressStyleLabel.Text = style;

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
                    for (double x = 0; x <= px; x += 3)
                    {
                        double y = cy + Math.Sin(x * 0.14 - _wavePhase) * amp;
                        poly.Points.Add(new Point(x, y));
                    }
                    double endY = cy + Math.Sin(px * 0.14 - _wavePhase) * amp;
                    poly.Points.Add(new Point(px, endY));
                    _progressCanvas.Children.Add(poly);
                }

                var dot = new Ellipse { Width = 8, Height = 8, Fill = playedBrush };
                Canvas.SetLeft(dot, Math.Clamp(px - 4, 0, Math.Max(0, w - 8)));
                Canvas.SetTop(dot, cy - 4);
                _progressCanvas.Children.Add(dot);
                break;
            }
            case "Pixels":
            {
                int count = Math.Clamp((int)(w / 8.0), 12, 56);
                double slot = w / count;
                double boxSize = Math.Min(5.0, slot * 0.62);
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
                break;
            }
            case "SongShape":
            {
                int count = _songShapeHeights.Length;
                double slot = w / count;
                double barW = Math.Max(2.0, slot * 0.58);
                for (int i = 0; i < count; i++)
                {
                    double cx = (i + 0.5) * slot;
                    double bh = Math.Max(3.0, _songShapeHeights[i] * 16.0);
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
                break;
            }
            default: // Simple
            {
                var bg = new Rectangle
                {
                    Width = w, Height = 5, RadiusX = 2.5, RadiusY = 2.5,
                    Fill = unplayedBrush,
                };
                Canvas.SetLeft(bg, 0);
                Canvas.SetTop(bg, cy - 2.5);
                _progressCanvas.Children.Add(bg);

                if (px > 0)
                {
                    var fg = new Rectangle
                    {
                        Width = px, Height = 5, RadiusX = 2.5, RadiusY = 2.5,
                        Fill = playedBrush,
                    };
                    Canvas.SetLeft(fg, 0);
                    Canvas.SetTop(fg, cy - 2.5);
                    _progressCanvas.Children.Add(fg);
                }

                var dot = new Ellipse { Width = 9, Height = 9, Fill = playedBrush };
                Canvas.SetLeft(dot, Math.Clamp(px - 4.5, 0, Math.Max(0, w - 9)));
                Canvas.SetTop(dot, cy - 4.5);
                _progressCanvas.Children.Add(dot);
                break;
            }
        }
    }

    private static double[] CreateSongShape(string key)
    {
        const int count = 42;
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
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 12, 0, 12),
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
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(0x96, 0xFF, 0xFF, 0xFF)),
            };
            var row = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 1, 0, 1),
                Background = Brushes.Transparent,
                Cursor = line.TimestampSec >= 0 ? Cursors.Hand : Cursors.Arrow,
                Child = tb,
            };
            if (line.TimestampSec >= 0)
            {
                row.MouseEnter += (_, _) => row.Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
                row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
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
            prev.FontSize = 12;
            prev.FontWeight = FontWeights.Normal;
            prev.Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
        }

        _activeLyricIndex = nextIdx;
        if (_activeLyricIndex >= 0 && _activeLyricIndex < _lyricRows.Count)
        {
            var cur = _lyricRows[_activeLyricIndex];
            cur.Text.FontSize = 13.5;
            cur.Text.FontWeight = FontWeights.Bold;
            cur.Text.Foreground = Brushes.White;
            if (_inlineLyricsExpanded)
                cur.Row.BringIntoView();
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
        var stack = new StackPanel();

        // Master Volume row
        _mixerMuteGlyph = new TextBlock { Text = "\uE767", FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _mixerMuteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _mixerMuteBtn = MakeMiniCircleButton(_mixerMuteGlyph, "Mute / Unmute", () =>
        {
            AudioVolume.SetMute(!AudioVolume.GetMute());
            RefreshMasterAudio();
        });

        _mixerMasterSlider = new Slider { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        _mixerMasterSlider.SetResourceReference(StyleProperty, "ThinSlider");
        _mixerMasterSlider.ValueChanged += (_, e) =>
        {
            if (_updatingMixerControls) return;
            AudioVolume.SetVolume((float)(e.NewValue / 100.0));
            RefreshMasterAudio(skipSlider: true);
        };

        _mixerVolPct = new TextBlock { Text = "0%", Width = 36, FontSize = 11.5, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _mixerVolPct.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var volRow = new Grid();
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.Children.Add(_mixerMuteBtn);
        Grid.SetColumn(_mixerMasterSlider, 1);
        volRow.Children.Add(_mixerMasterSlider);
        Grid.SetColumn(_mixerVolPct, 2);
        volRow.Children.Add(_mixerVolPct);

        // Brightness row (collapsed if unsupported)
        var sunIcon = new TextBlock { Text = "\uE706", FontSize = 13, Width = 26, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sunIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _brightnessSlider = new Slider { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        _brightnessSlider.SetResourceReference(StyleProperty, "ThinSlider");
        _brightnessSlider.ValueChanged += (_, e) =>
        {
            if (_updatingMixerControls) return;
            int val = (int)Math.Round(e.NewValue);
            _brightnessPct.Text = val + "%";
            _ = Task.Run(() => SystemStatus.SetBrightness(val));
        };
        _brightnessPct = new TextBlock { Text = "100%", Width = 36, FontSize = 11.5, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _brightnessPct.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var brightRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.Children.Add(sunIcon);
        Grid.SetColumn(_brightnessSlider, 1);
        brightRow.Children.Add(_brightnessSlider);
        Grid.SetColumn(_brightnessPct, 2);
        brightRow.Children.Add(_brightnessPct);

        _brightnessPanel = new StackPanel { Visibility = Visibility.Collapsed };
        _brightnessPanel.Children.Add(brightRow);

        var masterCardStack = new StackPanel();
        masterCardStack.Children.Add(SectionHeader("Master Controls"));
        masterCardStack.Children.Add(volRow);
        masterCardStack.Children.Add(_brightnessPanel);
        stack.Children.Add(GlassCard(masterCardStack, new Thickness(0, 0, 0, 10)));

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
        _radialChip = MakeQuickToggleChip("\uE7AD", "Radial Alt+Q", () =>
        {
            SettingsStore.Current.OpenPixelRadialConverterEnabled = !SettingsStore.Current.OpenPixelRadialConverterEnabled;
            SettingsStore.Save();
            RefreshQuickToggleChips();
        });

        togglesGrid.Children.Add(_darkModeChip);
        togglesGrid.Children.Add(_dndChip);
        togglesGrid.Children.Add(_easySnapChip);
        togglesGrid.Children.Add(_radialChip);
        stack.Children.Add(GlassCard(togglesGrid, new Thickness(0, 0, 0, 10)));

        // Per-App Audio Mixer
        var refreshIcon = new TextBlock { Text = "\uE72C", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        refreshIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var refreshBtn = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
            Cursor = Cursors.Hand, ToolTip = "Refresh App Sessions",
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = refreshIcon,
        };
        refreshBtn.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        refreshBtn.MouseLeftButtonUp += (_, _) => RebuildAppMixerList();

        var mixerHeader = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        mixerHeader.Children.Add(SectionHeader("Per-App Volume Mixer", marginBottom: 0));
        mixerHeader.Children.Add(refreshBtn);

        _appMixerList = new StackPanel();
        var mixerScroll = new ScrollViewer
        {
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _appMixerList,
        };

        var mixerCardStack = new StackPanel();
        mixerCardStack.Children.Add(mixerHeader);
        mixerCardStack.Children.Add(mixerScroll);
        stack.Children.Add(GlassCard(mixerCardStack));

        return stack;
    }

    private Border MakeQuickToggleChip(string glyph, string label, Action onClick)
    {
        var icon = new TextBlock { Text = glyph, FontSize = 12.5, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var text = new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(text);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(3),
            Cursor = Cursors.Hand,
            Tag = (icon, text),
            Child = row,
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
        var (icon, text) = ((TextBlock, TextBlock))chip.Tag;
        if (active)
        {
            chip.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
            text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
        }
        else
        {
            chip.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        }
    }

    private void RebuildAppMixerList()
    {
        _appMixerList.Children.Clear();
        var sessions = OpenPixelMediaService.Instance.GetAppAudioSessions();
        if (sessions.Count == 0)
        {
            var empty = new TextBlock { Text = "No active app audio sessions.", FontSize = 12, Opacity = 0.65 };
            _appMixerList.Children.Add(empty);
            AdjustPopupBounds();
            return;
        }

        foreach (var session in sessions)
        {
            var s = session;
            UIElement iconEl;
            if (s.Icon != null)
            {
                var img = new Image { Source = s.Icon, Width = 18, Height = 18, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconEl = img;
            }
            else
            {
                var fallback = new TextBlock { Text = "\uE7F6", FontSize = 14, Width = 18, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                fallback.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
                iconEl = fallback;
            }

            var nameText = new TextBlock
            {
                Text = s.DisplayName,
                FontSize = 12,
                Width = 110,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = s.DisplayName,
            };

            bool isMuted = s.IsMuted;
            var muteGlyph = new TextBlock
            {
                Text = isMuted ? "\uE74F" : "\uE767",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            muteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
            var muteBtn = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                Margin = new Thickness(0, 0, 8, 0),
                Cursor = Cursors.Hand,
                Child = muteGlyph,
            };
            muteBtn.SetResourceReference(Border.BackgroundProperty, "Brush.Track");

            var slider = new Slider
            {
                Minimum = 0, Maximum = 100,
                Value = isMuted ? 0 : Math.Round(s.Volume * 100),
                VerticalAlignment = VerticalAlignment.Center,
            };
            slider.SetResourceReference(StyleProperty, "ThinSlider");

            bool suppress = false;
            muteBtn.MouseLeftButtonUp += (_, _) =>
            {
                OpenPixelMediaService.Instance.ToggleAppMute(s.ProcessName);
                isMuted = !isMuted;
                muteGlyph.Text = isMuted ? "\uE74F" : "\uE767";
                suppress = true;
                slider.Value = isMuted ? 0 : Math.Round(s.Volume * 100);
                suppress = false;
            };
            slider.ValueChanged += (_, e) =>
            {
                if (suppress) return;
                float vol = (float)(e.NewValue / 100.0);
                OpenPixelMediaService.Instance.SetAppVolume(s.ProcessName, vol);
                if (vol > 0 && isMuted)
                {
                    isMuted = false;
                    muteGlyph.Text = "\uE767";
                }
            };

            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(iconEl);
            Grid.SetColumn(nameText, 1);
            row.Children.Add(nameText);
            Grid.SetColumn(muteBtn, 2);
            row.Children.Add(muteBtn);
            Grid.SetColumn(slider, 3);
            row.Children.Add(slider);

            _appMixerList.Children.Add(row);
        }
        AdjustPopupBounds();
    }

    // =========================================================================
    // Tab 3: Terminal (OpenPixel Inline Terminal)
    // =========================================================================

    private UIElement BuildTerminalTab()
    {
        var stack = new StackPanel();

        _termCwdText = new TextBlock
        {
            Text = SharedTerminal.CurrentDirectory,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _termCwdText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var clearBtn = MakeSmallActionButton("Clear", () =>
        {
            SharedTerminalOutput.Clear();
            _termOutputBox.Text = "";
        });
        var extBtn = MakeSmallActionButton("External", () =>
        {
            CloseMenu();
            Launch.Terminal(directory: SharedTerminal.CurrentDirectory);
        });
        extBtn.Margin = new Thickness(6, 0, 0, 0);

        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        headerRight.Children.Add(clearBtn);
        headerRight.Children.Add(extBtn);

        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(_termCwdText);
        Grid.SetColumn(headerRight, 1);
        header.Children.Add(headerRight);

        _termOutputBox = MakeStyledTextBox("", isReadOnly: true, height: 210, monospace: true);
        _termOutputBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _termOutputBox.TextWrapping = TextWrapping.Wrap;
        _termOutputBox.Text = SharedTerminalOutput.ToString();
        if (_termOutputBox.Text.Length > 0)
            _termOutputBox.ScrollToEnd();

        var promptGlyph = new TextBlock
        {
            Text = ">",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 8, 0),
        };
        promptGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");

        _termInputBox = MakeStyledTextBox("Enter PowerShell command…", isReadOnly: false, height: double.NaN, monospace: true);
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

        _termRunBtn = new Button { Content = "Run", Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        _termRunBtn.SetResourceReference(StyleProperty, "AccentButton");
        _termRunBtn.Click += async (_, _) => await RunTerminalCommandAsync();

        var inputRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputRow.Children.Add(promptGlyph);
        Grid.SetColumn(_termInputBox, 1);
        inputRow.Children.Add(_termInputBox);
        Grid.SetColumn(_termRunBtn, 2);
        inputRow.Children.Add(_termRunBtn);

        stack.Children.Add(header);
        stack.Children.Add(_termOutputBox);
        stack.Children.Add(inputRow);
        return GlassCard(stack);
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
        _termRunBtn.IsEnabled = false;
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
            _termRunBtn.IsEnabled = true;
            _termCwdText.Text = SharedTerminal.CurrentDirectory;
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
        var stack = new StackPanel();

        _aiToolsBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _aiToolsBar.Children.Add(new TextBlock { Text = "Detecting local AI engines…", FontSize = 11.5, Opacity = 0.7 });
        stack.Children.Add(_aiToolsBar);

        // Token monitor card
        _aiTodayTokens = new TextBlock { Text = "—", FontSize = 17, FontWeight = FontWeights.Bold };
        _aiWeekTokens = new TextBlock { Text = "—", FontSize = 17, FontWeight = FontWeights.Bold };
        _aiModelsText = new TextBlock
        {
            Text = "Scanning local CLI sessions…",
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0),
        };
        _aiModelsText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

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
        stack.Children.Add(GlassCard(tokenStack, new Thickness(0, 0, 0, 10)));

        // Inline AI Chat
        _aiPromptBox = MakeStyledTextBox("Ask local AI…", isReadOnly: false, height: double.NaN, monospace: false);
        _aiPromptBox.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await AskAiAsync();
            }
        };
        _aiAskBtn = new Button { Content = "Ask", Padding = new Thickness(14, 4, 14, 5), Margin = new Thickness(8, 0, 0, 0) };
        _aiAskBtn.SetResourceReference(StyleProperty, "AccentButton");
        _aiAskBtn.Click += async (_, _) => await AskAiAsync();

        var askRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        askRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        askRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        askRow.Children.Add(_aiPromptBox);
        Grid.SetColumn(_aiAskBtn, 1);
        askRow.Children.Add(_aiAskBtn);

        _aiResponseBox = MakeStyledTextBox("", isReadOnly: true, height: 150, monospace: false);
        _aiResponseBox.TextWrapping = TextWrapping.Wrap;
        _aiResponseBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

        var chatStack = new StackPanel();
        chatStack.Children.Add(SectionHeader("Inline AI Chat"));
        chatStack.Children.Add(askRow);
        chatStack.Children.Add(_aiResponseBox);
        stack.Children.Add(GlassCard(chatStack));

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
                        Width = 7, Height = 7,
                        Fill = t.Available ? new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58)) : new SolidColorBrush(Color.FromArgb(0x60, 0x8E, 0x8E, 0x93)),
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var lbl = new TextBlock { Text = t.Name, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
                    var row = new StackPanel { Orientation = Orientation.Horizontal };
                    row.Children.Add(dot);
                    row.Children.Add(lbl);

                    string shortKey = t.Name.Split(' ')[0].ToLowerInvariant();
                    var pill = new Border
                    {
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(9, 4, 9, 4),
                        Margin = new Thickness(0, 0, 6, 4),
                        Cursor = t.Available ? Cursors.Hand : Cursors.Arrow,
                        ToolTip = t.Detail,
                        Child = row,
                    };
                    pill.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
                    if (t.Available)
                    {
                        pill.MouseLeftButtonUp += (_, _) =>
                        {
                            _preferredAiTool = string.Equals(_preferredAiTool, shortKey, StringComparison.OrdinalIgnoreCase) ? null : shortKey;
                            foreach (Border child in _aiToolsBar.Children)
                                child.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
                            if (_preferredAiTool != null)
                                pill.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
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
        _aiAskBtn.IsEnabled = false;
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
            _aiAskBtn.IsEnabled = true;
        }
    }

    // =========================================================================
    // Tab 5: GitHub (53-Week Contribution Graph)
    // =========================================================================

    private UIElement BuildGitHubTab()
    {
        var stack = new StackPanel();

        _ghUserBox = MakeStyledTextBox("GitHub username", isReadOnly: false, height: double.NaN, monospace: false);
        _ghUserBox.Width = 175;
        _ghUserBox.Text = GitHubContribService.DetectDefaultUsername();
        _ghUserBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SaveAndLoadGitHub();
            }
        };

        var loadBtn = new Button { Content = "Load", Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(6, 0, 0, 0) };
        loadBtn.SetResourceReference(StyleProperty, "AccentButton");
        loadBtn.Click += (_, _) => SaveAndLoadGitHub();

        var prevYearBtn = MakeSmallActionButton("‹", () =>
        {
            _ghYear = Math.Max(2008, _ghYear - 1);
            UpdateGitHubYearControls();
            _ = LoadGitHubAsync();
        });
        _ghYearText = new TextBlock
        {
            Text = _ghYear.ToString(CultureInfo.InvariantCulture),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };
        _ghNextYearBtn = MakeSmallActionButton("›", () =>
        {
            if (_ghYear >= DateTime.Now.Year) return;
            _ghYear++;
            UpdateGitHubYearControls();
            _ = LoadGitHubAsync();
        });

        var yearSwitcher = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        yearSwitcher.Children.Add(prevYearBtn);
        yearSwitcher.Children.Add(_ghYearText);
        yearSwitcher.Children.Add(_ghNextYearBtn);

        var leftBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftBar.Children.Add(_ghUserBox);
        leftBar.Children.Add(loadBtn);

        var topBar = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        topBar.Children.Add(leftBar);
        topBar.Children.Add(yearSwitcher);

        _ghSummaryText = new TextBlock
        {
            Text = "Enter a GitHub username to view contributions.",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _ghSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        _ghGraphCanvas = new Canvas
        {
            Width = 53 * 10 - 1.5,
            Height = 7 * 10 - 1.5,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var graphHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = _ghGraphCanvas,
        };
        graphHost.SetResourceReference(Border.BackgroundProperty, "Brush.Field");

        stack.Children.Add(topBar);
        stack.Children.Add(_ghSummaryText);
        stack.Children.Add(graphHost);

        UpdateGitHubYearControls();
        return GlassCard(stack);
    }

    private void SaveAndLoadGitHub()
    {
        string user = _ghUserBox.Text.Trim().TrimStart('@');
        SettingsStore.Current.OpenPixelGitHubUser = user;
        SettingsStore.Save();
        _ = LoadGitHubAsync();
    }

    private void UpdateGitHubYearControls()
    {
        _ghYearText.Text = _ghYear.ToString(CultureInfo.InvariantCulture);
        _ghNextYearBtn.IsEnabled = _ghYear < DateTime.Now.Year;
        _ghNextYearBtn.Opacity = _ghNextYearBtn.IsEnabled ? 1.0 : 0.35;
    }

    private async Task LoadGitHubAsync()
    {
        _ghLoaded = true;
        string user = _ghUserBox.Text.Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(user))
        {
            _ghSummaryText.Text = "Enter a GitHub username and click Load.";
            _ghGraphCanvas.Children.Clear();
            return;
        }

        CancelToken(ref _githubCts);
        _githubCts = new CancellationTokenSource();
        var ct = _githubCts.Token;

        _ghSummaryText.Text = $"Loading @{user} ({_ghYear})…";

        try
        {
            var data = await _githubService.FetchYearAsync(user, _ghYear, ct);
            if (ct.IsCancellationRequested) return;

            _ghSummaryText.Text = $"{data.TotalContributions:N0} contributions in {data.Year}";
            RenderGitHubGraph(data);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _ghSummaryText.Text = $"Could not load @{user}: {ex.Message}";
                _ghGraphCanvas.Children.Clear();
            }
        }
    }

    private void RenderGitHubGraph(GitHubContribService.ContribYear data)
    {
        _ghGraphCanvas.Children.Clear();

        var byDate = new Dictionary<DateOnly, GitHubContribService.ContribDay>(data.Days.Count);
        foreach (var d in data.Days)
            byDate[d.Date] = d;

        var jan1 = new DateOnly(data.Year, 1, 1);
        DateOnly start = jan1.AddDays(-(int)jan1.DayOfWeek);

        bool dark = ThemeManager.IsDark;
        Brush[] palette = dark
            ? new Brush[]
            {
                new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
                new SolidColorBrush(Color.FromRgb(0x0E, 0x44, 0x29)),
                new SolidColorBrush(Color.FromRgb(0x00, 0x6D, 0x32)),
                new SolidColorBrush(Color.FromRgb(0x26, 0xA6, 0x41)),
                new SolidColorBrush(Color.FromRgb(0x39, 0xD3, 0x53)),
            }
            : new Brush[]
            {
                new SolidColorBrush(Color.FromArgb(0x1C, 0x00, 0x00, 0x00)),
                new SolidColorBrush(Color.FromRgb(0x9B, 0xE9, 0xA8)),
                new SolidColorBrush(Color.FromRgb(0x40, 0xC4, 0x63)),
                new SolidColorBrush(Color.FromRgb(0x30, 0xA1, 0x4E)),
                new SolidColorBrush(Color.FromRgb(0x21, 0x6E, 0x39)),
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

    private UIElement BuildFocusTab()
    {
        var stack = new StackPanel();

        // Pomodoro card
        _pomodoroReadout = new TextBlock
        {
            Text = "25:00",
            FontSize = 30,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var presets = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (int mins in new[] { 25, 15, 5 })
        {
            int m = mins;
            var pBtn = MakeSmallActionButton($"{m}m", () => FocusTimerService.Instance.Reset(TimeSpan.FromMinutes(m)));
            pBtn.Margin = new Thickness(0, 0, 4, 0);
            presets.Children.Add(pBtn);
        }

        _pomodoroStartText = new TextBlock { Text = "Start", FontSize = 12, FontWeight = FontWeights.SemiBold };
        _pomodoroStartText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
        _pomodoroStartBtn = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(4, 0, 4, 0),
            Cursor = Cursors.Hand,
            Child = _pomodoroStartText,
        };
        _pomodoroStartBtn.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
        _pomodoroStartBtn.MouseLeftButtonUp += (_, _) =>
        {
            var svc = FocusTimerService.Instance;
            if (svc.IsRunning) svc.Pause();
            else if (svc.Remaining > TimeSpan.Zero && svc.Remaining < svc.Total) svc.Resume();
            else svc.Start(svc.Total);
        };

        var resetBtn = MakeSmallActionButton("Reset", () => FocusTimerService.Instance.Reset(FocusTimerService.Instance.Total));

        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(presets);
        controls.Children.Add(_pomodoroStartBtn);
        controls.Children.Add(resetBtn);

        var pomoRow = new Grid();
        pomoRow.Children.Add(_pomodoroReadout);
        pomoRow.Children.Add(controls);

        var pomoCard = new StackPanel();
        pomoCard.Children.Add(SectionHeader("Pomodoro Focus Timer"));
        pomoCard.Children.Add(pomoRow);
        stack.Children.Add(GlassCard(pomoCard, new Thickness(0, 0, 0, 10)));

        // System Stats card
        _cpuText = new TextBlock { Text = "CPU: 0%", FontSize = 11.5 };
        _cpuBarFill = new Border { Height = 5, CornerRadius = new CornerRadius(2.5), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        _cpuBarFill.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
        var cpuTrack = new Border { Height = 5, CornerRadius = new CornerRadius(2.5), Margin = new Thickness(0, 4, 0, 8), ClipToBounds = true, Child = _cpuBarFill };
        cpuTrack.SetResourceReference(Border.BackgroundProperty, "Brush.Track");

        _ramText = new TextBlock { Text = "RAM: 0 / 0 GB (0%)", FontSize = 11.5 };
        _ramBarFill = new Border { Height = 5, CornerRadius = new CornerRadius(2.5), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        _ramBarFill.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
        var ramTrack = new Border { Height = 5, CornerRadius = new CornerRadius(2.5), Margin = new Thickness(0, 4, 0, 8), ClipToBounds = true, Child = _ramBarFill };
        ramTrack.SetResourceReference(Border.BackgroundProperty, "Brush.Track");

        _ramOptimizeStatus = new TextBlock { Text = "", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _ramOptimizeStatus.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var optBtn = MakeSmallActionButton("Optimize RAM", () => _ = OptimizeRamAsync());
        var optRow = new Grid();
        optRow.Children.Add(_ramOptimizeStatus);
        optBtn.HorizontalAlignment = HorizontalAlignment.Right;
        optRow.Children.Add(optBtn);

        var statsStack = new StackPanel();
        statsStack.Children.Add(SectionHeader("System Stats"));
        statsStack.Children.Add(_cpuText);
        statsStack.Children.Add(cpuTrack);
        statsStack.Children.Add(_ramText);
        statsStack.Children.Add(ramTrack);
        statsStack.Children.Add(optRow);
        stack.Children.Add(GlassCard(statsStack, new Thickness(0, 0, 0, 10)));

        // Quick Reminders card
        _reminderInput = MakeStyledTextBox("Add a quick reminder…", isReadOnly: false, height: double.NaN, monospace: false);
        _reminderInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                AddReminderFromInput();
            }
        };
        var addRemBtn = new Button { Content = "+", Padding = new Thickness(12, 3, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        addRemBtn.SetResourceReference(StyleProperty, "AccentButton");
        addRemBtn.Click += (_, _) => AddReminderFromInput();

        var remInputRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        remInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        remInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        remInputRow.Children.Add(_reminderInput);
        Grid.SetColumn(addRemBtn, 1);
        remInputRow.Children.Add(addRemBtn);

        _remindersList = new StackPanel();
        var remScroll = new ScrollViewer
        {
            MaxHeight = 120,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _remindersList,
        };

        var remStack = new StackPanel();
        remStack.Children.Add(SectionHeader("Quick Reminders"));
        remStack.Children.Add(remInputRow);
        remStack.Children.Add(remScroll);
        stack.Children.Add(GlassCard(remStack));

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
        double cpuTrackW = (_cpuBarFill.Parent as Border)?.ActualWidth ?? 400;
        if (cpuTrackW <= 0) cpuTrackW = 400;
        _cpuBarFill.Width = cpuTrackW * Math.Clamp(cpu / 100.0, 0, 1);

        _ramText.Text = $"RAM: {usedGb:F1} / {totalGb:F1} GB ({ramPct}%)";
        double ramTrackW = (_ramBarFill.Parent as Border)?.ActualWidth ?? 400;
        if (ramTrackW <= 0) ramTrackW = 400;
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
            _remindersList.Children.Add(new TextBlock { Text = "No reminders yet.", FontSize = 11.5, Opacity = 0.6 });
            return;
        }

        foreach (var item in items)
        {
            var r = item;
            var cb = new CheckBox
            {
                IsChecked = r.Done,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Focusable = false,
            };
            cb.Click += (_, _) =>
            {
                QuickRemindersService.Instance.Toggle(r.Id);
                RefreshRemindersList();
            };

            var lbl = new TextBlock
            {
                Text = r.Text,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = r.Done ? 0.5 : 1.0,
                TextDecorations = r.Done ? TextDecorations.Strikethrough : null,
            };

            var del = new TextBlock
            {
                Text = "×",
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(6, 0, 4, 0),
                Cursor = Cursors.Hand,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center,
            };
            del.MouseLeftButtonUp += (_, _) =>
            {
                QuickRemindersService.Instance.Remove(r.Id);
                RefreshRemindersList();
            };

            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(cb);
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
        var stack = new StackPanel();

        stack.Children.Add(MakeToolCard("\uE8C1", "Fullscreen BetterLyrics", "Immersive synced karaoke & ambient glow", () =>
        {
            CloseMenu();
            OpenPixelLyricsWindow.ShowOrFocus();
        }));
        stack.Children.Add(MakeToolCard("\uE7AD", "Radial File Converter (Alt+Q)", "Convert images, PDFs, JSON, Markdown & media", () =>
        {
            CloseMenu();
            RadialFileConverter.ShowForExplorerOrPicker();
        }));
        stack.Children.Add(MakeToolCard("\uEF3C", "Color Picker (Ctrl+Alt+C)", "Screen pixel loupe & instant HEX copy", () =>
        {
            CloseMenu();
            ColorPickerOverlay.Pick();
        }));
        stack.Children.Add(MakeToolCard("\uEB9F", "Desktop Wallpaper Picker (Ctrl+Alt+W)", "Browse & apply desktop wallpapers quickly", () =>
        {
            CloseMenu();
            WallpaperPickerWindow.ShowOrFocus();
        }));

        // Easy Snap card with toggle switch + preset ComboBox
        var snapIcon = new TextBlock { Text = "\uE746", FontSize = 16, Width = 28, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        snapIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _easySnapSwitch = new CheckBox
        {
            Content = "Easy Snap Window Zones (Shift + Drag)",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            IsChecked = SettingsStore.Current.OpenPixelEasySnapEnabled,
            Focusable = false,
        };
        _easySnapSwitch.SetResourceReference(StyleProperty, "Switch");
        _easySnapSwitch.Click += (_, _) =>
        {
            if (_updatingTools) return;
            SettingsStore.Current.OpenPixelEasySnapEnabled = _easySnapSwitch.IsChecked == true;
            SettingsStore.Save();
        };

        _easySnapCombo = new ComboBox
        {
            ItemsSource = EasySnapService.Presets,
            SelectedItem = EasySnapService.Instance.ActivePreset,
            Width = 155,
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Focusable = false,
        };
        _easySnapCombo.SetResourceReference(StyleProperty, "MacCombo");
        _easySnapCombo.SelectionChanged += (_, _) =>
        {
            if (_updatingTools || _easySnapCombo.SelectedItem is not string preset) return;
            SettingsStore.Current.OpenPixelEasySnapPreset = preset;
            SettingsStore.Save();
        };

        var snapRight = new StackPanel();
        snapRight.Children.Add(_easySnapSwitch);
        snapRight.Children.Add(_easySnapCombo);

        var snapGrid = new Grid();
        snapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        snapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        snapGrid.Children.Add(snapIcon);
        Grid.SetColumn(snapRight, 1);
        snapGrid.Children.Add(snapRight);

        stack.Children.Add(GlassCard(snapGrid));
        return stack;
    }

    private void RefreshToolsTab()
    {
        _updatingTools = true;
        _easySnapSwitch.IsChecked = SettingsStore.Current.OpenPixelEasySnapEnabled;
        _easySnapCombo.SelectedItem = EasySnapService.Instance.ActivePreset;
        _updatingTools = false;
    }

    private Border MakeToolCard(string glyph, string title, string subtitle, Action onClick)
    {
        var icon = new TextBlock { Text = glyph, FontSize = 16, Width = 28, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        var titleTb = new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold };
        var subTb = new TextBlock { Text = subtitle, FontSize = 11 };
        subTb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var textCol = new StackPanel { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(titleTb);
        textCol.Children.Add(subTb);

        var chevron = new TextBlock { Text = "\uE76C", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.6 };
        chevron.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(icon);
        Grid.SetColumn(textCol, 1);
        row.Children.Add(textCol);
        Grid.SetColumn(chevron, 2);
        row.Children.Add(chevron);

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Cursor = Cursors.Hand,
            Child = row,
        };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.GlassCard");
        card.MouseEnter += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
        card.MouseLeave += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "Brush.GlassCard");
        card.MouseLeftButtonUp += (_, _) => onClick();
        return card;
    }

    // =========================================================================
    // Shared UI Helpers
    // =========================================================================

    private static Border GlassCard(UIElement child, Thickness? margin = null)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Margin = margin ?? new Thickness(0),
            Child = child,
        };
        b.SetResourceReference(Border.BackgroundProperty, "Brush.GlassCard");
        return b;
    }

    private static TextBlock SectionHeader(string title, double marginBottom = 8)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, marginBottom),
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        return tb;
    }

    private static TextBlock SubLabel(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 10.5 };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
        return tb;
    }

    private static Border MakeSmallActionButton(string text, Action onClick)
    {
        var tb = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        var b = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 4, 9, 4),
            Cursor = Cursors.Hand,
            Child = tb,
        };
        b.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
        b.MouseLeave += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        b.MouseLeftButtonUp += (_, _) => onClick();
        return b;
    }

    private static TextBox MakeStyledTextBox(string placeholder, bool isReadOnly, double height, bool monospace)
    {
        var tb = new TextBox
        {
            IsReadOnly = isReadOnly,
            FontSize = monospace ? 11.5 : 12.5,
            Padding = new Thickness(8, 5, 8, 5),
            BorderThickness = new Thickness(1),
            Tag = placeholder,
        };
        if (!double.IsNaN(height)) tb.Height = height;
        if (monospace) tb.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        tb.SetResourceReference(Control.BackgroundProperty, "Brush.Field");
        tb.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        tb.SetResourceReference(TextBox.CaretBrushProperty, "Brush.Text");
        tb.SetResourceReference(Control.BorderBrushProperty, "Brush.Separator");

        // Rounded template for frosted glass look with watermark placeholder
        var template = new ControlTemplate(typeof(TextBox));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));

        var inner = new FrameworkElementFactory(typeof(Grid));
        var sv = new FrameworkElementFactory(typeof(ScrollViewer));
        sv.Name = "PART_ContentHost";
        inner.AppendChild(sv);

        if (!isReadOnly && !string.IsNullOrEmpty(placeholder))
        {
            var wm = new FrameworkElementFactory(typeof(TextBlock));
            wm.Name = "Watermark";
            wm.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(FrameworkElement.TagProperty));
            wm.SetValue(UIElement.IsHitTestVisibleProperty, false);
            wm.SetValue(UIElement.OpacityProperty, 0.45);
            wm.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 5, 8, 5));
            wm.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            wm.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            inner.AppendChild(wm);

            var emptyTrigger = new Trigger { Property = TextBox.TextProperty, Value = "" };
            emptyTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Watermark"));
            template.Triggers.Add(emptyTrigger);
        }

        bd.AppendChild(inner);
        template.VisualTree = bd;
        tb.Template = template;
        return tb;
    }

    private static ControlTemplate FlatButtonTemplate()
    {
        var t = new ControlTemplate(typeof(Button));
        var bg = new FrameworkElementFactory(typeof(Border));
        bg.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bg.AppendChild(cp);
        t.VisualTree = bg;
        return t;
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
