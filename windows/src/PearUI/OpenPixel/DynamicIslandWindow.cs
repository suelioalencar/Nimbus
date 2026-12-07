using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using PearUI.Core;
using PearUI.Native;
using PearUI.Shell;
using Forms = System.Windows.Forms;

namespace PearUI.OpenPixel;

/// <summary>
/// Floating top-center OpenPixel Dynamic Island pill with swipe-down mode switching,
/// drag-and-drop File Hub shelf, and falling wellness reminder drop cards.
/// </summary>
public sealed class DynamicIslandWindow : OverlayWindow
{
    public static DynamicIslandWindow Instance { get; private set; }

    private enum PillMode
    {
        Music,
        Pomodoro,
        Wellness,
        FileHub
    }

    private const double CompactMinWidth = 228;
    private const double CompactMaxWidth = 310;
    private const double CompactHeight = 32;
    private const double DragExpandWidth = 376;
    private const double DragExpandHeight = 114;
    private const double TrayExpandWidth = 370;
    private const double TrayExpandHeight = 126;

    private static readonly Brush ObsidianFill = FrozenBrush(0xFA, 0x07, 0x07, 0x09);
    private static readonly Brush DefaultRim = FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DragRim = FrozenBrush(0xFF, 0x38, 0xBD, 0xF8);
    private static readonly Brush TrayRim = FrozenBrush(0x80, 0x38, 0xBD, 0xF8);
    private static readonly Brush DropCardBg = FrozenBrush(0xF5, 0x0B, 0x0B, 0x0E);
    private static readonly Brush DotActiveBrush = Brushes.White;
    private static readonly Brush DotInactiveBrush = FrozenBrush(0x4A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush CyanAccent = FrozenBrush(0xFF, 0x38, 0xBD, 0xF8);
    private static readonly Brush CoralAccent = FrozenBrush(0xFF, 0xFF, 0x6B, 0x6B);
    private static readonly Brush SubtleChipBg = FrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush SubtleChipHoverBg = FrozenBrush(0x2E, 0xFF, 0xFF, 0xFF);
    private static readonly Brush SubtleBorder = FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Segoe UI");

    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _trayHideTimer;
    private readonly DispatcherTimer _dragLeaveTimer;
    private readonly DispatcherTimer _dropRetractTimer;

    private readonly Border _pill;
    private readonly Border _pillClip;
    private readonly Border _albumWash;
    private readonly Grid _compactHost;
    private readonly Grid _compactContent;
    private readonly TranslateTransform _modeSlideTransform = new();
    private readonly Border[] _modeDots = new Border[4];

    // Mode 1: Music
    private readonly Grid _musicView;
    private readonly Image _musicArt;
    private readonly TextBlock _musicNoteGlyph;
    private readonly TextBlock _musicLabel;
    private readonly Rectangle[] _vizBars = new Rectangle[4];

    // Mode 2: Pomodoro
    private readonly Grid _pomoView;
    private readonly TextBlock _pomoGlyph;
    private readonly TextBlock _pomoLabel;
    private readonly Border _pomoToggleBtn;
    private readonly TextBlock _pomoToggleGlyph;

    // Mode 3: Wellness
    private readonly Grid _wellnessView;
    private readonly TextBlock _wellnessGlyph;
    private readonly TextBlock _wellnessLabel;
    private readonly Ellipse _wellnessDot;

    // Mode 4: FileHub
    private readonly Grid _fileHubView;
    private readonly TextBlock _fileHubLabel;
    private readonly Border _fileHubActionBtn;
    private readonly TextBlock _fileHubActionText;

    // Expanded Drag / Dropped Files Tray inside _pill
    private readonly Grid _trayHost;
    private readonly TextBlock _trayHeaderText;
    private readonly Border _trayClearBtn;
    private readonly Border _trayCloseBtn;
    private readonly StackPanel _trayChipsPanel;

    // Falling Wellness Drop Card below _pill
    private readonly Border _dropCard;
    private readonly Border _dropIconCircle;
    private readonly TextBlock _dropGlyph;
    private readonly TextBlock _dropTitle;
    private readonly TextBlock _dropSubtitle;
    private readonly Border _dropDoneBtn;
    private readonly Border _dropSnoozeBtn;
    private readonly TranslateTransform _dropTranslate = new();
    private readonly ScaleTransform _dropScale = new(1, 1);

    private PillMode _mode = PillMode.Music;
    private DateTime _manualModeLockUntil = DateTime.MinValue;
    private bool _wasPlaying;
    private bool _wasPomoRunning;
    private bool _isExpanded;
    private bool _isDragTarget;
    private bool _isPostDropTray;
    private bool _draggingOut;
    private bool _isPressingPill;
    private bool _swipedThisPress;
    private Point _pressPt;
    private int _tickCount;
    private int _dropAnimGeneration;
    private bool _hiddenForGame;
    private WellnessAlert _activeAlert;
    private MenuBar.MediaPopup _openPopup;

    private RichMediaState _mediaState = new();
    private string _currentTrackKey = "";
    private IReadOnlyList<LyricLine> _lyrics = Array.Empty<LyricLine>();
    private CancellationTokenSource _lyricsCts;
    private bool _pollingMedia;
    private double _vizPhase;

    public DynamicIslandWindow() : base(SurfaceKind.Transparent, noActivate: true)
    {
        Instance = this;
        Title = "OpenPixel Dynamic Island";
        WrapContent = false;
        ToolWindow = true;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Manual;
        Width = 420;
        Height = 250;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // ---- 1. Top-Center Pill ----
        _albumWash = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0.28,
            Visibility = Visibility.Collapsed,
        };

        // Music View
        _musicNoteGlyph = new TextBlock
        {
            Text = "\uE8D6",
            FontSize = 11,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _musicNoteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _musicArt = new Image { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_musicArt, BitmapScalingMode.HighQuality);

        var artBox = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Background = SubtleChipBg,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Grid { Children = { _musicNoteGlyph, _musicArt } },
        };

        _musicLabel = new TextBlock
        {
            Text = "OpenPixel · Pronto",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
            MaxWidth = 195,
        };

        var vizPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Height = 14,
        };
        for (int i = 0; i < _vizBars.Length; i++)
        {
            var bar = new Rectangle
            {
                Width = 2.5,
                Height = 4,
                RadiusX = 1.25,
                RadiusY = 1.25,
                Fill = CyanAccent,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(1, 0, 1, 0),
                Opacity = 0.45,
            };
            _vizBars[i] = bar;
            vizPanel.Children.Add(bar);
        }

        _musicView = BuildModeRow(artBox, _musicLabel, vizPanel);

        // Pomodoro View
        _pomoGlyph = new TextBlock
        {
            Text = "\uE916",
            FontSize = 12.5,
            Foreground = CoralAccent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _pomoGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _pomoLabel = new TextBlock
        {
            Text = "25:00 · Pronto",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };

        _pomoToggleGlyph = new TextBlock
        {
            Text = "\uE768",
            FontSize = 9.5,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _pomoToggleGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _pomoToggleBtn = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = SubtleChipBg,
            Cursor = Cursors.Hand,
            ToolTip = "Iniciar / Pausar Focus",
            Tag = "interactive",
            Child = _pomoToggleGlyph,
        };
        _pomoToggleBtn.MouseEnter += (_, _) => _pomoToggleBtn.Background = SubtleChipHoverBg;
        _pomoToggleBtn.MouseLeave += (_, _) => _pomoToggleBtn.Background = SubtleChipBg;
        _pomoToggleBtn.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
        _pomoToggleBtn.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var svc = FocusTimerService.Instance;
            if (svc.IsRunning) svc.Pause();
            else if (svc.Remaining > TimeSpan.Zero && svc.Remaining < svc.Total) svc.Resume();
            else svc.Start(svc.Total);
            RefreshPomodoroView();
        };

        _pomoView = BuildModeRow(_pomoGlyph, _pomoLabel, _pomoToggleBtn);

        // Wellness View
        _wellnessGlyph = new TextBlock
        {
            Text = "\uEB42",
            FontSize = 12.5,
            Foreground = CyanAccent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _wellnessGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _wellnessLabel = new TextBlock
        {
            Text = "Bem-estar ativo",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };

        _wellnessDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = CyanAccent,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _wellnessView = BuildModeRow(_wellnessGlyph, _wellnessLabel, _wellnessDot);

        // FileHub View
        var folderGlyph = new TextBlock
        {
            Text = "\uE8B7",
            FontSize = 12.5,
            Foreground = CyanAccent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        folderGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _fileHubLabel = new TextBlock
        {
            Text = "Arraste arquivos aqui",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };

        _fileHubActionText = new TextBlock
        {
            Text = "Hub",
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _fileHubActionBtn = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Background = SubtleChipBg,
            Cursor = Cursors.Hand,
            Tag = "interactive",
            Child = _fileHubActionText,
        };
        _fileHubActionBtn.MouseEnter += (_, _) => _fileHubActionBtn.Background = SubtleChipHoverBg;
        _fileHubActionBtn.MouseLeave += (_, _) => _fileHubActionBtn.Background = SubtleChipBg;
        _fileHubActionBtn.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
        _fileHubActionBtn.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (IslandShelfService.Instance.Count > 0)
            {
                IslandShelfService.Instance.Clear();
                RefreshFileHubView();
            }
            else
            {
                ShowAnchoredHub("Shelf");
            }
        };

        _fileHubView = BuildModeRow(folderGlyph, _fileHubLabel, _fileHubActionBtn);

        _compactContent = new Grid
        {
            RenderTransform = _modeSlideTransform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _compactContent.Children.Add(_musicView);
        _compactContent.Children.Add(_pomoView);
        _compactContent.Children.Add(_wellnessView);
        _compactContent.Children.Add(_fileHubView);

        var dotsStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 2.5),
            IsHitTestVisible = false,
        };
        for (int i = 0; i < _modeDots.Length; i++)
        {
            var dot = new Border
            {
                Width = 3,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = DotInactiveBrush,
                Margin = new Thickness(2, 0, 2, 0),
            };
            _modeDots[i] = dot;
            dotsStrip.Children.Add(dot);
        }

        _compactHost = new Grid { Margin = new Thickness(12, 2, 12, 4) };
        _compactHost.Children.Add(_compactContent);
        _compactHost.Children.Add(dotsStrip);

        // ---- Expanded Drag / File Tray ----
        var trayIcon = new TextBlock
        {
            Text = "\uE8B7",
            FontSize = 13,
            Foreground = CyanAccent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        trayIcon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _trayHeaderText = new TextBlock
        {
            Text = "Solte os arquivos na Ilha",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var trayHeaderLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trayHeaderLeft.Children.Add(trayIcon);
        trayHeaderLeft.Children.Add(_trayHeaderText);

        _trayClearBtn = MakeTrayPill("Limpar", () =>
        {
            IslandShelfService.Instance.Clear();
            RebuildTrayChips();
            RefreshFileHubView();
        });
        _trayCloseBtn = MakeTrayPill("×", () => CollapsePill());
        _trayCloseBtn.Margin = new Thickness(5, 0, 0, 0);

        var trayHeaderRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        trayHeaderRight.Children.Add(_trayClearBtn);
        trayHeaderRight.Children.Add(_trayCloseBtn);

        var trayHeader = new Grid();
        trayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        trayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        trayHeader.Children.Add(trayHeaderLeft);
        Grid.SetColumn(trayHeaderRight, 1);
        trayHeader.Children.Add(trayHeaderRight);

        _trayChipsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var trayScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 10, 0, 0),
            Content = _trayChipsPanel,
        };

        _trayHost = new Grid
        {
            Margin = new Thickness(14, 10, 14, 10),
            Visibility = Visibility.Collapsed,
        };
        _trayHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _trayHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _trayHost.Children.Add(trayHeader);
        Grid.SetRow(trayScroll, 1);
        _trayHost.Children.Add(trayScroll);

        var pillInner = new Grid();
        pillInner.Children.Add(_albumWash);
        pillInner.Children.Add(_compactHost);
        pillInner.Children.Add(_trayHost);

        _pillClip = new Border
        {
            CornerRadius = new CornerRadius(0, 0, 18, 18),
            ClipToBounds = true,
            Child = pillInner,
        };

        _pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            MinWidth = CompactMinWidth,
            MaxWidth = CompactMaxWidth,
            Height = CompactHeight,
            CornerRadius = new CornerRadius(0, 0, 18, 18),
            Background = ObsidianFill,
            BorderBrush = DefaultRim,
            BorderThickness = new Thickness(1, 0, 1, 1),
            AllowDrop = true,
            Cursor = Cursors.Hand,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 3,
                Opacity = 0.55,
            },
            Child = _pillClip,
        };

        HookPillInteractions();

        // ---- 2. Falling Wellness Drop Card ----
        _dropGlyph = new TextBlock
        {
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _dropGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _dropIconCircle = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _dropGlyph,
        };

        _dropTitle = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _dropSubtitle = new TextBlock
        {
            FontSize = 11.5,
            Foreground = FrozenBrush(0xC2, 0xFF, 0xFF, 0xFF),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var dropTextCol = new StackPanel
        {
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        dropTextCol.Children.Add(_dropTitle);
        dropTextCol.Children.Add(_dropSubtitle);

        var dropBody = new Grid();
        dropBody.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dropBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dropBody.Children.Add(_dropIconCircle);
        Grid.SetColumn(dropTextCol, 1);
        dropBody.Children.Add(dropTextCol);

        _dropDoneBtn = MakeCardActionPill("Feito ✓", isPrimary: true, () =>
        {
            if (_activeAlert != null)
                WellnessReminderService.Instance.MarkDone(_activeAlert.Id);
            RetractDropCard();
        });

        _dropSnoozeBtn = MakeCardActionPill("Adiar 10m", isPrimary: false, () =>
        {
            if (_activeAlert != null)
                WellnessReminderService.Instance.Snooze(_activeAlert.Id, 10);
            RetractDropCard();
        });
        _dropSnoozeBtn.Margin = new Thickness(8, 0, 0, 0);

        var dropActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
        dropActions.Children.Add(_dropDoneBtn);
        dropActions.Children.Add(_dropSnoozeBtn);

        var dropContent = new StackPanel();
        dropContent.Children.Add(dropBody);
        dropContent.Children.Add(dropActions);

        var dropTransformGroup = new TransformGroup();
        dropTransformGroup.Children.Add(_dropScale);
        dropTransformGroup.Children.Add(_dropTranslate);

        _dropCard = new Border
        {
            Width = 320,
            HorizontalAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(18),
            Background = DropCardBg,
            BorderBrush = CyanAccent,
            BorderThickness = new Thickness(1.2),
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(14, 12, 14, 12),
            Visibility = Visibility.Collapsed,
            RenderTransformOrigin = new Point(0.5, 0),
            RenderTransform = dropTransformGroup,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 22,
                ShadowDepth = 6,
                Opacity = 0.65,
            },
            Child = dropContent,
        };

        // ---- Root Transparent Hit-Through Container (ONLY _pill and _dropCard have Background) ----
        var rootStack = new StackPanel
        {
            Width = 420,
            Height = 250,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        rootStack.Children.Add(_pill);
        rootStack.Children.Add(_dropCard);

        Content = rootStack;

        // ---- Timers & Events ----
        _tickTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Normal, OnTick, Dispatcher);
        _trayHideTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, OnTrayHideTick, Dispatcher);
        _dragLeaveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(70), DispatcherPriority.Normal, OnDragLeaveTimeout, Dispatcher);
        _dropRetractTimer = new DispatcherTimer(TimeSpan.FromSeconds(12), DispatcherPriority.Normal, OnDropRetractTick, Dispatcher);

        _dropCard.MouseEnter += (_, _) => _dropRetractTimer.Stop();
        _dropCard.MouseLeave += (_, _) =>
        {
            if (_dropCard.Visibility == Visibility.Visible)
                _dropRetractTimer.Start();
        };

        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        SystemStatus.MediaChanged += OnMediaChanged;
        FocusTimerService.Instance.Tick += OnFocusTick;
        WellnessReminderService.Instance.AlertTriggered += OnWellnessAlertTriggered;
        IslandShelfService.Instance.Changed += OnShelfChanged;
        Closed += OnWindowClosed;

        ApplyModeVisuals(animate: false);
        RefreshPomodoroView();
        RefreshWellnessView();
        RefreshFileHubView();
        _ = PollMediaAsync();
        _tickTimer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        PositionTopCenter();
    }

    public void ShowAnchoredHub(string initialTab = null)
    {
        if (_openPopup != null)
        {
            _openPopup.CloseMenu();
            _openPopup = null;
            return;
        }

        string tab = string.IsNullOrWhiteSpace(initialTab) ? TabForMode(_mode) : initialTab;
        var popup = new MenuBar.MediaPopup(tab);
        popup.PopupClosed += () =>
        {
            if (ReferenceEquals(_openPopup, popup))
                _openPopup = null;
        };
        _openPopup = popup;

        var screen = Forms.Screen.PrimaryScreen;
        double pillHeight = _pill.ActualHeight > 0 ? _pill.ActualHeight : CompactHeight;
        double islandBottomDip = Top + pillHeight;
        popup.ShowCenteredUnderIsland(screen, islandBottomDip);
    }

    private void PositionTopCenter()
    {
        var screen = Forms.Screen.PrimaryScreen;
        if (screen == null) return;

        double scale = Win32.GetScaleForScreen(screen);
        if (scale <= 0) scale = 1.0;

        const double wDip = 420;
        const double hDip = 250;
        int wPx = (int)Math.Ceiling(wDip * scale);
        int hPx = (int)Math.Ceiling(hDip * scale);
        int xPx = screen.Bounds.Left + (screen.Bounds.Width - wPx) / 2;
        int yPx = screen.Bounds.Top;

        Width = wDip;
        Height = hDip;
        Left = xPx / scale;
        Top = yPx / scale;

        if (Handle != IntPtr.Zero)
            PlacePx(xPx, yPx, wPx, hPx, topmost: true, raise: false);
    }

    private void HookPillInteractions()
    {
        _pill.MouseWheel += (_, e) =>
        {
            if (_isExpanded) return;
            int step = e.Delta < 0 ? 1 : -1;
            _manualModeLockUntil = DateTime.UtcNow.AddSeconds(30);
            CycleMode(step);
            e.Handled = true;
        };

        _pill.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_isExpanded || IsInteractiveSource(e.OriginalSource as DependencyObject))
                return;

            _pressPt = e.GetPosition(_pill);
            _isPressingPill = true;
            _swipedThisPress = false;
            _pill.CaptureMouse();
        };

        _pill.PreviewMouseMove += (_, e) =>
        {
            if (!_isPressingPill || _swipedThisPress || e.LeftButton != MouseButtonState.Pressed)
                return;

            var pos = e.GetPosition(_pill);
            if (pos.Y - _pressPt.Y >= 12.0)
            {
                _swipedThisPress = true;
                _isPressingPill = false;
                if (_pill.IsMouseCaptured) _pill.ReleaseMouseCapture();
                _manualModeLockUntil = DateTime.UtcNow.AddSeconds(30);
                CycleMode(1);
            }
        };

        _pill.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (_pill.IsMouseCaptured) _pill.ReleaseMouseCapture();

            if (!_isPressingPill)
            {
                _swipedThisPress = false;
                return;
            }

            _isPressingPill = false;
            var pos = e.GetPosition(_pill);
            double dist = (pos - _pressPt).Length;
            bool wasSwipe = _swipedThisPress;
            _swipedThisPress = false;

            if (!wasSwipe && dist < 8.0 && !_isExpanded)
                ShowAnchoredHub(TabForMode(_mode));
        };

        _pill.LostMouseCapture += (_, _) => _isPressingPill = false;

        // Drag-and-Drop File Hub directly on _pill
        _pill.PreviewDragEnter += OnPillDragEnterOrOver;
        _pill.PreviewDragOver += OnPillDragEnterOrOver;
        _pill.PreviewDragLeave += (_, e) =>
        {
            if (_isPostDropTray) return;
            _dragLeaveTimer.Stop();
            _dragLeaveTimer.Start();
            e.Handled = true;
        };
        _pill.PreviewDrop += OnPillDrop;
    }

    private void OnPillDragEnterOrOver(object sender, DragEventArgs e)
    {
        _dragLeaveTimer.Stop();
        if (_draggingOut || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;

        if (!_isDragTarget)
        {
            _isDragTarget = true;
            _isPostDropTray = false;
            _trayHideTimer.Stop();
            ExpandForTray(isDragHover: true);
        }
    }

    private void OnDragLeaveTimeout(object sender, EventArgs e)
    {
        _dragLeaveTimer.Stop();
        if (_isDragTarget && !_isPostDropTray)
        {
            _isDragTarget = false;
            CollapsePill();
        }
    }

    private void OnPillDrop(object sender, DragEventArgs e)
    {
        _dragLeaveTimer.Stop();
        _isDragTarget = false;
        e.Handled = true;

        if (_draggingOut || !e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            CollapsePill();
            return;
        }

        IslandShelfService.Instance.AddFiles(paths);
        _manualModeLockUntil = DateTime.UtcNow.AddSeconds(30);
        SetMode(PillMode.FileHub, animate: false);
        RefreshFileHubView();

        _isPostDropTray = true;
        ExpandForTray(isDragHover: false);
        _trayHideTimer.Stop();
        _trayHideTimer.Start();
    }

    private void OnTrayHideTick(object sender, EventArgs e)
    {
        if (!_isPostDropTray)
        {
            _trayHideTimer.Stop();
            return;
        }

        if (_pill.IsMouseOver || _draggingOut)
            return;

        _trayHideTimer.Stop();
        _isPostDropTray = false;
        CollapsePill();
    }

    private void ExpandForTray(bool isDragHover)
    {
        _isExpanded = true;
        _compactHost.Visibility = Visibility.Collapsed;
        _trayHost.Visibility = Visibility.Visible;
        _albumWash.Visibility = Visibility.Collapsed;

        int count = IslandShelfService.Instance.Count;
        _trayHeaderText.Text = isDragHover
            ? "Solte os arquivos na Ilha"
            : $"{count} arquivo(s) na Ilha · Arraste para fora";
        _trayClearBtn.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _trayCloseBtn.Visibility = isDragHover ? Visibility.Collapsed : Visibility.Visible;

        RebuildTrayChips();

        double targetW = isDragHover ? DragExpandWidth : TrayExpandWidth;
        double targetH = isDragHover ? DragExpandHeight : TrayExpandHeight;
        _pill.BorderBrush = isDragHover ? DragRim : TrayRim;
        _pill.BorderThickness = new Thickness(1.2, 0, 1.2, 1.2);
        AnimatePillSize(targetW, targetH, expanding: true);
    }

    private void CollapsePill()
    {
        _isExpanded = false;
        _isDragTarget = false;
        _isPostDropTray = false;
        _trayHideTimer.Stop();

        _pill.BorderBrush = DefaultRim;
        _pill.BorderThickness = new Thickness(1, 0, 1, 1);
        AnimatePillSize(256, CompactHeight, expanding: false);
    }

    private void AnimatePillSize(double targetW, double targetH, bool expanding)
    {
        double startW = _pill.ActualWidth > 0 ? _pill.ActualWidth : (double.IsNaN(_pill.Width) ? 250 : _pill.Width);
        double startH = _pill.ActualHeight > 0 ? _pill.ActualHeight : _pill.Height;

        _pill.BeginAnimation(WidthProperty, null);
        _pill.BeginAnimation(HeightProperty, null);

        if (expanding)
            _pill.MaxWidth = 400;

        _pill.Width = startW;
        _pill.Height = startH;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(220);

        var wAnim = new DoubleAnimation(startW, targetW, dur) { EasingFunction = ease };
        var hAnim = new DoubleAnimation(startH, targetH, dur) { EasingFunction = ease };

        if (!expanding)
        {
            hAnim.Completed += (_, _) =>
            {
                if (_isExpanded) return;
                _pill.BeginAnimation(WidthProperty, null);
                _pill.BeginAnimation(HeightProperty, null);
                _pill.Width = double.NaN;
                _pill.Height = CompactHeight;
                _pill.MaxWidth = CompactMaxWidth;
                _trayHost.Visibility = Visibility.Collapsed;
                _compactHost.Visibility = Visibility.Visible;
                UpdateAlbumWash();
            };
        }

        _pill.BeginAnimation(WidthProperty, wAnim);
        _pill.BeginAnimation(HeightProperty, hAnim);
    }

    private void RebuildTrayChips()
    {
        _trayChipsPanel.Children.Clear();
        var items = IslandShelfService.Instance.Items;

        if (items.Count == 0)
        {
            _trayChipsPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = FrozenBrush(0x38, 0x38, 0xBD, 0xF8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 7, 12, 7),
                Background = FrozenBrush(0x14, 0x38, 0xBD, 0xF8),
                Child = new TextBlock
                {
                    Text = "Solte arquivos ou pastas aqui para guardar",
                    FontSize = 11.5,
                    Foreground = FrozenBrush(0xCC, 0xFF, 0xFF, 0xFF),
                },
            });
            return;
        }

        foreach (string filePath in items)
        {
            string path = filePath;
            string name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(name)) name = path;

            var icon = new Image
            {
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            _ = LoadChipIconAsync(icon, path);

            var label = new TextBlock
            {
                Text = name,
                FontSize = 11,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 94,
                Margin = new Thickness(6, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var removeTb = new TextBlock
            {
                Text = "×",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = FrozenBrush(0x99, 0xFF, 0xFF, 0xFF),
                Padding = new Thickness(3, 0, 2, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = "interactive",
            };
            removeTb.MouseEnter += (_, _) => removeTb.Foreground = Brushes.White;
            removeTb.MouseLeave += (_, _) => removeTb.Foreground = FrozenBrush(0x99, 0xFF, 0xFF, 0xFF);
            removeTb.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
            removeTb.PreviewMouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                IslandShelfService.Instance.RemoveFile(path);
                RebuildTrayChips();
                RefreshFileHubView();
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(icon);
            row.Children.Add(label);
            row.Children.Add(removeTb);

            var chip = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = SubtleChipBg,
                BorderBrush = SubtleBorder,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 5, 7, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.SizeAll,
                ToolTip = path,
                Tag = "interactive",
                Child = row,
            };
            chip.MouseEnter += (_, _) => chip.Background = SubtleChipHoverBg;
            chip.MouseLeave += (_, _) => chip.Background = SubtleChipBg;

            Point? dragStart = null;
            chip.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (IsDescendantOrSelf(e.OriginalSource as DependencyObject, removeTb))
                    return;
                dragStart = e.GetPosition(chip);
            };
            chip.PreviewMouseMove += (_, e) =>
            {
                if (dragStart == null || e.LeftButton != MouseButtonState.Pressed) return;
                var p = e.GetPosition(chip);
                if (Math.Abs(p.X - dragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(p.Y - dragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;

                dragStart = null;
                if (!File.Exists(path) && !Directory.Exists(path)) return;

                _draggingOut = true;
                chip.Opacity = 0.5;
                try
                {
                    var data = new DataObject(DataFormats.FileDrop, new[] { path });
                    DragDrop.DoDragDrop(chip, data, DragDropEffects.Copy | DragDropEffects.Move);
                }
                catch { }
                finally
                {
                    _draggingOut = false;
                    chip.Opacity = 1.0;
                }
            };
            chip.PreviewMouseLeftButtonUp += (_, _) => dragStart = null;

            _trayChipsPanel.Children.Add(chip);
        }
    }

    private static async Task LoadChipIconAsync(Image target, string path)
    {
        try
        {
            var img = await ShellIcons.GetAsync(path, 32);
            if (img != null) target.Source = img;
        }
        catch { }
    }

    // ---- Mode Cycling & Animations ----

    private void CycleMode(int delta)
    {
        int total = Enum.GetValues<PillMode>().Length;
        int next = ((int)_mode + delta + total) % total;
        SetMode((PillMode)next, animate: true, slideFromY: delta >= 0 ? -12 : 12);
    }

    private void SetMode(PillMode mode, bool animate, double slideFromY = -12)
    {
        if (_mode == mode)
        {
            ApplyModeVisuals(animate: false);
            return;
        }

        _mode = mode;
        ApplyModeVisuals(animate, slideFromY);
    }

    private void ApplyModeVisuals(bool animate, double slideFromY = -12)
    {
        _musicView.Visibility = _mode == PillMode.Music ? Visibility.Visible : Visibility.Collapsed;
        _pomoView.Visibility = _mode == PillMode.Pomodoro ? Visibility.Visible : Visibility.Collapsed;
        _wellnessView.Visibility = _mode == PillMode.Wellness ? Visibility.Visible : Visibility.Collapsed;
        _fileHubView.Visibility = _mode == PillMode.FileHub ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _modeDots.Length; i++)
        {
            bool active = i == (int)_mode;
            _modeDots[i].Width = active ? 10 : 3;
            _modeDots[i].Background = active ? DotActiveBrush : DotInactiveBrush;
        }

        UpdateAlbumWash();

        if (_mode == PillMode.Wellness) RefreshWellnessView();
        else if (_mode == PillMode.Pomodoro) RefreshPomodoroView();
        else if (_mode == PillMode.FileHub) RefreshFileHubView();

        if (animate && !_isExpanded)
        {
            var dur = TimeSpan.FromMilliseconds(170);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            _modeSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            _compactContent.BeginAnimation(OpacityProperty, null);

            _modeSlideTransform.Y = slideFromY;
            _compactContent.Opacity = 0;

            _modeSlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slideFromY, 0, dur) { EasingFunction = ease });
            _compactContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        }
    }

    private void UpdateAlbumWash()
    {
        bool show = !_isExpanded &&
                    _mode == PillMode.Music &&
                    _mediaState.HasSession &&
                    _mediaState.IsPlaying &&
                    SettingsStore.Current.OpenPixelAlbumBackdrop;

        if (!show)
        {
            _albumWash.Visibility = Visibility.Collapsed;
            return;
        }

        var dom = _mediaState.DominantColor;
        var sec = _mediaState.SecondaryColor;
        _albumWash.Background = new LinearGradientBrush(
            Color.FromArgb(0xFF, dom.R, dom.G, dom.B),
            Color.FromArgb(0xA0, sec.R, sec.G, sec.B),
            15);
        _albumWash.Visibility = Visibility.Visible;
    }

    // ---- Mode Data Refresh ----

    private void OnTick(object sender, EventArgs e)
    {
        _tickCount++;

        if (_tickCount % 5 == 0)
            UpdateGameVisibility();

        if (_hiddenForGame) return;

        if (_tickCount % 12 == 0)
            _ = PollMediaAsync();

        if (_mode == PillMode.Music)
            UpdateMusicTickVisuals();

        if (_tickCount % 8 == 0)
        {
            if (_mode == PillMode.Pomodoro) RefreshPomodoroView();
            else if (_mode == PillMode.Wellness) RefreshWellnessView();
        }
    }

    private void UpdateGameVisibility()
    {
        bool game = GameDetector.IsGameInFront();
        if (game && !_hiddenForGame)
        {
            _hiddenForGame = true;
            if (IsVisible) Hide();
        }
        else if (!game && _hiddenForGame)
        {
            _hiddenForGame = false;
            if (!IsVisible)
            {
                PositionTopCenter();
                Show();
                PositionTopCenter();
            }
        }
    }

    private void OnMediaChanged() => Dispatcher.BeginInvoke(async () =>
    {
        if (!_hiddenForGame)
            await PollMediaAsync();
    });

    private async Task PollMediaAsync()
    {
        if (_pollingMedia) return;
        _pollingMedia = true;
        try
        {
            var state = await OpenPixelMediaService.Instance.GetStateAsync();
            if (IsLoaded || IsVisible)
                ApplyMediaState(state);
        }
        catch { }
        finally
        {
            _pollingMedia = false;
        }
    }

    private void ApplyMediaState(RichMediaState state)
    {
        state ??= new RichMediaState { HasSession = false };
        bool trackChanged = !string.Equals(state.TrackKey, _currentTrackKey, StringComparison.Ordinal);
        bool startedPlaying = !_wasPlaying && state.IsPlaying;
        _wasPlaying = state.IsPlaying;
        _mediaState = state;

        if (trackChanged)
        {
            _currentTrackKey = state.TrackKey ?? "";
            _lyrics = Array.Empty<LyricLine>();
            if (state.HasSession && !string.IsNullOrWhiteSpace(state.Title))
                _ = FetchLyricsAsync(state);
        }

        if (!state.HasSession)
        {
            _musicArt.Source = null;
            _musicNoteGlyph.Visibility = Visibility.Visible;
            _musicLabel.Text = "OpenPixel · Pronto";
        }
        else
        {
            _musicArt.Source = state.AlbumArt;
            _musicNoteGlyph.Visibility = state.AlbumArt == null ? Visibility.Visible : Visibility.Collapsed;
            UpdateMusicLabelText();
        }

        if (startedPlaying && DateTime.UtcNow >= _manualModeLockUntil && !FocusTimerService.Instance.IsRunning && !_isExpanded)
            SetMode(PillMode.Music, animate: true);

        UpdateAlbumWash();
        UpdateMusicTickVisuals();
    }

    private async Task FetchLyricsAsync(RichMediaState state)
    {
        try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;

        try
        {
            var lines = await OpenPixelMediaService.Instance.GetLyricsAsync(state, ct);
            if (!ct.IsCancellationRequested && lines != null && string.Equals(state.TrackKey, _currentTrackKey, StringComparison.Ordinal))
            {
                _lyrics = lines;
                UpdateMusicLabelText();
            }
        }
        catch { }
    }

    private void UpdateMusicLabelText()
    {
        if (!_mediaState.HasSession)
        {
            _musicLabel.Text = "OpenPixel · Pronto";
            return;
        }

        if (_mediaState.IsPlaying && _lyrics.Count > 0)
        {
            double liveSec = GetLiveTrackSeconds();
            int idx = OpenPixelMediaService.GetActiveLyricIndex(_lyrics, liveSec);
            if (idx >= 0 && idx < _lyrics.Count)
            {
                string line = _lyrics[idx].Text;
                if (!string.IsNullOrWhiteSpace(line) && line != "♪")
                {
                    _musicLabel.Text = line;
                    return;
                }
            }
        }

        _musicLabel.Text = string.IsNullOrWhiteSpace(_mediaState.Title) ? "OpenPixel · Mídia" : _mediaState.Title;
    }

    private double GetLiveTrackSeconds()
    {
        TimeSpan pos = _mediaState.Position;
        if (_mediaState.IsPlaying && _mediaState.TimelineUpdatedAt > DateTimeOffset.MinValue)
        {
            var age = DateTimeOffset.UtcNow - _mediaState.TimelineUpdatedAt;
            if (age > TimeSpan.Zero && age < TimeSpan.FromHours(6))
                pos += age;
        }
        if (_mediaState.Duration > TimeSpan.Zero && pos > _mediaState.Duration)
            pos = _mediaState.Duration;
        return Math.Max(0, pos.TotalSeconds);
    }

    private void UpdateMusicTickVisuals()
    {
        if (_mediaState.HasSession && _mediaState.IsPlaying && _lyrics.Count > 0 && _tickCount % 3 == 0)
            UpdateMusicLabelText();

        var dom = _mediaState.HasSession ? _mediaState.DominantColor : Color.FromRgb(0x38, 0xBD, 0xF8);
        var tint = Color.FromRgb(
            (byte)Math.Clamp(dom.R + 40, 80, 255),
            (byte)Math.Clamp(dom.G + 40, 80, 255),
            (byte)Math.Clamp(dom.B + 40, 80, 255));
        var barBrush = new SolidColorBrush(tint);
        barBrush.Freeze();

        if (!_mediaState.HasSession || !_mediaState.IsPlaying)
        {
            for (int i = 0; i < _vizBars.Length; i++)
            {
                _vizBars[i].Height = i % 2 == 0 ? 4 : 6;
                _vizBars[i].Fill = barBrush;
                _vizBars[i].Opacity = 0.35;
            }
            return;
        }

        float peak = 0.45f;
        try { peak = Math.Clamp(OpenPixelMediaService.Instance.GetRenderPeakLevel(), 0.15f, 1.0f); } catch { }

        _vizPhase += 0.72;
        for (int i = 0; i < _vizBars.Length; i++)
        {
            double wave = 0.5 + 0.5 * Math.Sin(_vizPhase + i * 1.35);
            double h = 3.5 + (10.5 * peak * (0.45 + 0.55 * wave));
            _vizBars[i].Height = Math.Clamp(h, 3.5, 14.0);
            _vizBars[i].Fill = barBrush;
            _vizBars[i].Opacity = 0.95;
        }
    }

    private void OnFocusTick()
    {
        bool running = FocusTimerService.Instance.IsRunning;
        bool startedNow = !_wasPomoRunning && running;
        _wasPomoRunning = running;

        if (startedNow && !_isExpanded)
            SetMode(PillMode.Pomodoro, animate: true);

        RefreshPomodoroView();
    }

    private void RefreshPomodoroView()
    {
        var svc = FocusTimerService.Instance;
        string clock = $"{(int)svc.Remaining.TotalMinutes:D2}:{svc.Remaining.Seconds:D2}";
        if (svc.IsRunning)
        {
            _pomoLabel.Text = $"{clock} · Focus";
            _pomoToggleGlyph.Text = "\uE769";
            _pomoGlyph.Opacity = (_tickCount % 8) < 4 ? 1.0 : 0.6;
        }
        else if (svc.Remaining > TimeSpan.Zero && svc.Remaining < svc.Total)
        {
            _pomoLabel.Text = $"{clock} · Pausado";
            _pomoToggleGlyph.Text = "\uE768";
            _pomoGlyph.Opacity = 0.85;
        }
        else
        {
            _pomoLabel.Text = $"{clock} · Pronto";
            _pomoToggleGlyph.Text = "\uE768";
            _pomoGlyph.Opacity = 1.0;
        }
    }

    private void RefreshWellnessView()
    {
        var (alert, remaining) = WellnessReminderService.Instance.GetNextUpcoming();
        if (alert == null)
        {
            _wellnessGlyph.Text = "\uEB42";
            _wellnessGlyph.Foreground = CyanAccent;
            _wellnessDot.Fill = FrozenBrush(0x55, 0xFF, 0xFF, 0xFF);
            _wellnessLabel.Text = "Bem-estar pausado";
            return;
        }

        var brush = new SolidColorBrush(alert.AccentColor);
        brush.Freeze();
        _wellnessGlyph.Text = alert.Glyph;
        _wellnessGlyph.Foreground = brush;
        _wellnessDot.Fill = brush;

        string name = alert.Id.ToLowerInvariant() switch
        {
            "water" => "Água",
            "posture" => "Postura",
            "eyes" => "Olhos",
            "stretch" => "Alongar",
            _ => alert.Title
        };
        string when = remaining.TotalMinutes >= 1
            ? $"em {(int)Math.Ceiling(remaining.TotalMinutes)}m"
            : $"em {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))}s";
        _wellnessLabel.Text = $"{name} {when}";
    }

    private void OnShelfChanged() => Dispatcher.BeginInvoke(() =>
    {
        RefreshFileHubView();
        if (_isExpanded)
        {
            int count = IslandShelfService.Instance.Count;
            _trayHeaderText.Text = _isDragTarget
                ? "Solte os arquivos na Ilha"
                : $"{count} arquivo(s) na Ilha · Arraste para fora";
            _trayClearBtn.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RebuildTrayChips();
        }
    });

    private void RefreshFileHubView()
    {
        int count = IslandShelfService.Instance.Count;
        if (count > 0)
        {
            _fileHubLabel.Text = $"{count} arquivo(s) na Ilha";
            _fileHubActionText.Text = "Limpar";
            _fileHubActionBtn.ToolTip = "Limpar arquivos da Ilha";
        }
        else
        {
            _fileHubLabel.Text = "Arraste arquivos aqui";
            _fileHubActionText.Text = "Hub";
            _fileHubActionBtn.ToolTip = "Abrir File Hub";
        }
    }

    // ---- Falling Wellness Drop Card ----

    private void OnWellnessAlertTriggered(WellnessAlert alert) => Dispatcher.BeginInvoke(() =>
    {
        if (alert == null || GameDetector.IsGameInFront())
            return;

        if (!IsVisible)
        {
            PositionTopCenter();
            Show();
            PositionTopCenter();
        }

        ShowFallingDropCard(alert);
    });

    private void ShowFallingDropCard(WellnessAlert alert)
    {
        _activeAlert = alert;
        _dropAnimGeneration++;

        var accent = new SolidColorBrush(alert.AccentColor);
        accent.Freeze();
        var borderBrush = new SolidColorBrush(Color.FromArgb(0xA6, alert.AccentColor.R, alert.AccentColor.G, alert.AccentColor.B));
        borderBrush.Freeze();
        var circleBg = new SolidColorBrush(Color.FromArgb(0x2E, alert.AccentColor.R, alert.AccentColor.G, alert.AccentColor.B));
        circleBg.Freeze();
        var circleRim = new SolidColorBrush(Color.FromArgb(0x66, alert.AccentColor.R, alert.AccentColor.G, alert.AccentColor.B));
        circleRim.Freeze();

        _dropCard.BorderBrush = borderBrush;
        _dropIconCircle.Background = circleBg;
        _dropIconCircle.BorderBrush = circleRim;
        _dropGlyph.Text = alert.Glyph;
        _dropGlyph.Foreground = accent;
        _dropTitle.Text = alert.Title;
        _dropSubtitle.Text = alert.Subtitle;

        _dropTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        _dropScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _dropScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _dropCard.BeginAnimation(OpacityProperty, null);

        _dropTranslate.Y = -58;
        _dropScale.ScaleX = 0.84;
        _dropScale.ScaleY = 0.84;
        _dropCard.Opacity = 0;
        _dropCard.Visibility = Visibility.Visible;

        var dropEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 };
        var scaleEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        _dropTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-58, 0, TimeSpan.FromMilliseconds(520)) { EasingFunction = dropEase });
        _dropScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.84, 1.0, TimeSpan.FromMilliseconds(440)) { EasingFunction = scaleEase });
        _dropScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.84, 1.0, TimeSpan.FromMilliseconds(440)) { EasingFunction = scaleEase });
        _dropCard.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));

        _dropRetractTimer.Stop();
        _dropRetractTimer.Start();
        RefreshWellnessView();
    }

    private void OnDropRetractTick(object sender, EventArgs e)
    {
        if (_dropCard.IsMouseOver) return;
        _dropRetractTimer.Stop();
        RetractDropCard();
    }

    private void RetractDropCard()
    {
        _dropRetractTimer.Stop();
        if (_dropCard.Visibility != Visibility.Visible) return;

        int gen = ++_dropAnimGeneration;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var yAnim = new DoubleAnimation(0, -48, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        var opAnim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));

        yAnim.Completed += (_, _) =>
        {
            if (gen == _dropAnimGeneration)
                _dropCard.Visibility = Visibility.Collapsed;
        };

        _dropTranslate.BeginAnimation(TranslateTransform.YProperty, yAnim);
        _dropCard.BeginAnimation(OpacityProperty, opAnim);
        RefreshWellnessView();
    }

    // ---- Cleanup & Helpers ----

    private void OnDisplaysChanged(object sender, EventArgs e) => Dispatcher.BeginInvoke(PositionTopCenter);

    private void OnWindowClosed(object sender, EventArgs e)
    {
        _tickTimer.Stop();
        _trayHideTimer.Stop();
        _dragLeaveTimer.Stop();
        _dropRetractTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        SystemStatus.MediaChanged -= OnMediaChanged;
        FocusTimerService.Instance.Tick -= OnFocusTick;
        WellnessReminderService.Instance.AlertTriggered -= OnWellnessAlertTriggered;
        IslandShelfService.Instance.Changed -= OnShelfChanged;
        try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
        try { _openPopup?.CloseMenu(); } catch { }
        if (ReferenceEquals(Instance, this)) Instance = null;
    }

    private static string TabForMode(PillMode mode) => mode switch
    {
        PillMode.Music => "Music",
        PillMode.Pomodoro => "Focus",
        PillMode.Wellness => "Focus",
        PillMode.FileHub => "Shelf",
        _ => "Music"
    };

    private static bool IsInteractiveSource(DependencyObject d)
    {
        while (d != null)
        {
            if (d is FrameworkElement fe && Equals(fe.Tag, "interactive"))
                return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private static bool IsDescendantOrSelf(DependencyObject d, DependencyObject ancestor)
    {
        while (d != null)
        {
            if (ReferenceEquals(d, ancestor)) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private static Grid BuildModeRow(UIElement left, UIElement center, UIElement right)
    {
        var g = new Grid { Visibility = Visibility.Collapsed };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(left);
        Grid.SetColumn(center, 1);
        g.Children.Add(center);
        Grid.SetColumn(right, 2);
        g.Children.Add(right);
        return g;
    }

    private static Border MakeTrayPill(string text, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var b = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            Background = SubtleChipBg,
            Cursor = Cursors.Hand,
            Tag = "interactive",
            Child = tb,
        };
        b.MouseEnter += (_, _) => b.Background = SubtleChipHoverBg;
        b.MouseLeave += (_, _) => b.Background = SubtleChipBg;
        b.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
        b.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return b;
    }

    private static Border MakeCardActionPill(string text, bool isPrimary, Action onClick)
    {
        var fg = isPrimary ? FrozenBrush(0xFF, 0x11, 0x11, 0x13) : Brushes.White;
        var bg = isPrimary ? Brushes.White : SubtleChipBg;
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var b = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 5, 12, 5),
            Background = bg,
            Cursor = Cursors.Hand,
            Child = tb,
        };
        b.MouseEnter += (_, _) =>
        {
            if (isPrimary) b.Opacity = 0.88;
            else b.Background = SubtleChipHoverBg;
        };
        b.MouseLeave += (_, _) =>
        {
            if (isPrimary) b.Opacity = 1.0;
            else b.Background = SubtleChipBg;
        };
        b.MouseLeftButtonUp += (_, _) => onClick();
        return b;
    }

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }
}
