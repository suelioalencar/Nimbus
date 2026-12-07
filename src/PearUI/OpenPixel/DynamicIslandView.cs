using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using PearUI.Core;
using PearUI.MenuBar;
using PearUI.Shell;

namespace PearUI.OpenPixel;

/// <summary>
/// The OpenPixel Dynamic Island, hosted inside the menu bar: a black notch centred in the bar, as tall as the bar and rounded at the
/// bottom. It shows Music / Timer / Wellness / Files, switches mode with a scroll or a swipe down, and takes files dropped on it.
/// Anything bigger (the hub, the dropped-files tray, the reminder card) opens as a panel attached to the bar's bottom edge under it.
/// All state lives in singleton services (and the few statics below), so the bar can be closed and recreated freely.
/// </summary>
public sealed class DynamicIslandView : UserControl
{
    /// <summary>The island of the bar that currently shows it (the primary display's).</summary>
    public static DynamicIslandView Current { get; private set; }

    public enum PillMode
    {
        Music,
        Pomodoro,
        Wellness,
        FileHub
    }

    public const double CompactMinWidth = 210;
    public const double CompactMaxWidth = 300;
    public const double SqueezedMinWidth = 140;

    private static readonly Brush ObsidianFill = IslandUi.ObsidianFill;
    private static readonly Brush DragFill = IslandUi.FrozenBrush(0xFF, 0x06, 0x1B, 0x26);
    private static readonly Brush DotActiveBrush = Brushes.White;
    private static readonly Brush DotInactiveBrush = IslandUi.FrozenBrush(0x4A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush CyanAccent = IslandUi.CyanAccent;
    private static readonly Brush CoralAccent = IslandUi.CoralAccent;
    private static readonly Brush SubtleChipBg = IslandUi.SubtleChipBg;
    private static readonly Brush SubtleChipHoverBg = IslandUi.SubtleChipHoverBg;
    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b) => IslandUi.FrozenBrush(a, r, g, b);

    // Survives the bar being rebuilt (display changes, settings): the mode the user picked and the "do not auto-switch" lock.
    internal const double PillRadius = 5;
    internal static PillMode Mode = PillMode.Music;
    internal static DateTime ManualLockUntil = DateTime.MinValue;

    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _dragLeaveTimer;

    private readonly Border _pill;
    private readonly Border _pillClip;
    private readonly Border _albumWash;
    private readonly Grid _compactHost;
    private readonly Grid _compactContent;
    private readonly Border _dragHint;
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

    private bool _wasPlaying;
    private bool _wasPomoRunning;
    private bool _firstMediaState = true;
    private bool _isDragTarget;
    private bool _isPressingPill;
    private bool _swipedThisPress;
    private Point _pressPt;
    private int _tickCount;
    private bool _hiddenForGame;
    private bool _attached;
    private readonly Grid _root;

    private RichMediaState _mediaState = new();
    private string _currentTrackKey = "";
    private IReadOnlyList<LyricLine> _lyrics = Array.Empty<LyricLine>();
    private CancellationTokenSource _lyricsCts;
    private bool _pollingMedia;
    private double _vizPhase;

    /// <summary>True while a drag hovers the island or the dropped-files tray is open: no automatic mode switching then.</summary>
    private bool Busy => _isDragTarget || IslandExpandedWindow.IsOpen;

    public DynamicIslandView()
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Stretch;
        Focusable = false;
        _wasPomoRunning = FocusTimerService.Instance.IsRunning;

        // ---- Compact pill ----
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
                Expand(PillMode.FileHub, null, 0);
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
            Margin = new Thickness(0, 0, 0, -3),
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

        _compactHost = new Grid { Margin = new Thickness(10, 0, 10, 5) };
        _compactHost.Children.Add(_compactContent);
        _compactHost.Children.Add(dotsStrip);

        // Drag hover feedback lives on the pill itself: it lights up and says where to drop.
        var hintGlyph = new TextBlock { Text = "\uE8B7", FontSize = 12.5, Foreground = CyanAccent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
        hintGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var hintText = new TextBlock
        {
            Text = "Solte os arquivos na Ilha",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var hintRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        hintRow.Children.Add(hintGlyph);
        hintRow.Children.Add(hintText);
        _dragHint = new Border { Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 8, 2), Child = hintRow };

        var pillInner = new Grid();
        pillInner.Children.Add(_albumWash);
        pillInner.Children.Add(_compactHost);
        pillInner.Children.Add(_dragHint);

        _pillClip = new Border
        {
            CornerRadius = new CornerRadius(PillRadius),
            ClipToBounds = true,
            Child = pillInner,
        };

        // A notch: it grows out of the bar at y = 0 and is as tall as the bar, with rounded bottom corners. No rim: it is part of the bar.
        _pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 3, 0, 3),   // an island: it floats inside the bar, clear of both edges
            MinWidth = CompactMinWidth,
            MaxWidth = CompactMaxWidth,
            CornerRadius = new CornerRadius(PillRadius),
            Background = Brushes.Transparent,   // the bar's own colour shows through; only the rim marks the island
            BorderBrush = IslandUi.RimBrush,
            BorderThickness = new Thickness(1.2),
            AllowDrop = true,
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Child = _pillClip,
        };

        // Concave shoulders melt the top corners into the bar, like a real notch.
        _root = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch };
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IslandShape.Shoulder) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IslandShape.Shoulder) });
        var shL = IslandShape.MakeShoulder(true);
        var shR = IslandShape.MakeShoulder(false);
        Grid.SetColumn(_pill, 1);
        Grid.SetColumn(shR, 2);
        _root.Children.Add(_pill);
        Content = _root;

        HookPillInteractions();

        _tickTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Normal, OnTick, Dispatcher);
        _tickTimer.Stop();
        _dragLeaveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(70), DispatcherPriority.Normal, OnDragLeaveTimeout, Dispatcher);
        _dragLeaveTimer.Stop();

        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();

        ApplyModeVisuals(animate: false);
        RefreshPomodoroView();
        RefreshWellnessView();
        RefreshFileHubView();
    }

    // ---- Life cycle ----

    private void Attach()
    {
        if (_attached) return;
        _attached = true;
        Current = this;
        SystemStatus.MediaChanged += OnMediaChanged;
        FocusTimerService.Instance.Tick += OnFocusTick;
        WellnessReminderService.Instance.AlertTriggered += OnWellnessAlertTriggered;
        IslandShelfService.Instance.Changed += OnShelfChanged;
        _ = PollMediaAsync();
        _tickTimer.Start();
    }

    /// <summary>Stops everything this view started. Safe to call more than once (the bar calls it when it closes).</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _tickTimer.Stop();
        _dragLeaveTimer.Stop();
        SystemStatus.MediaChanged -= OnMediaChanged;
        FocusTimerService.Instance.Tick -= OnFocusTick;
        WellnessReminderService.Instance.AlertTriggered -= OnWellnessAlertTriggered;
        IslandShelfService.Instance.Changed -= OnShelfChanged;
        try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
        IslandExpandedWindow.CollapseCurrent();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    /// <summary>The widest the island may be (the bar leaves room for its status items on both sides); it shrinks to its minimum when space is short.</summary>
    public void SetAvailableWidth(double width)
    {
        double max = Math.Clamp(width - 2 * IslandShape.Shoulder, SqueezedMinWidth, CompactMaxWidth);
        _pill.MaxWidth = max;
        _pill.MinWidth = Math.Min(CompactMinWidth, max);
    }

    /// <summary>With an island on every display, reminders pop out only from the primary one.</summary>
    private bool IsOnPrimaryScreen()
    {
        try
        {
            if (PresentationSource.FromVisual(this) == null) return false;
            var p = PointToScreen(new Point(ActualWidth / 2, ActualHeight / 2));
            return System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)p.X, (int)p.Y)).Primary;
        }
        catch { return true; }
    }

    // ---- Expanding in place ----

    /// <summary>Expands (or collapses, when already expanded) the island: the same black shape grows into the card of the current mode.</summary>
    public void ToggleExpanded()
    {
        if (IslandExpandedWindow.IsOpen) { IslandExpandedWindow.CollapseCurrent(); return; }
        Expand(Mode, null, 0);
    }

    private void Expand(PillMode mode, WellnessAlert alert, double autoCollapseSec)
    {
        if (!_attached || PresentationSource.FromVisual(_pill) == null) return;
        if (Mode != mode) SetMode(mode, animate: false);
        var tl = _pill.PointToScreen(new Point(0, 0));
        var br = _pill.PointToScreen(new Point(_pill.ActualWidth, _pill.ActualHeight));
        int l = (int)Math.Round(tl.X), t = (int)Math.Round(tl.Y);
        int w = (int)Math.Round(br.X) - l, h = (int)Math.Round(br.Y) - t;
        if (w <= 0 || h <= 0) return;

        IslandExpandedWindow.Open(l, t, w, h, mode, alert, autoCollapseSec,
            onMode: m =>
            {
                ManualLockUntil = DateTime.UtcNow.AddSeconds(30);
                if (Mode != m) SetMode(m, animate: false);
            },
            onShown: () => _root.Opacity = 0,
            onClosed: () =>
            {
                _root.Opacity = 1;
                ApplyModeVisuals(animate: false);
                RefreshFileHubView();
            });
    }

    private void HookPillInteractions()
    {
        _pill.MouseWheel += (_, e) =>
        {
            int step = e.Delta < 0 ? 1 : -1;
            ManualLockUntil = DateTime.UtcNow.AddSeconds(30);
            CycleMode(step);
            e.Handled = true;
        };

        // Click = expand. Drag down = next column. No mouse capture: the bar's window loses it mid-click.
        _pill.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IslandUi.IsInteractiveSource(e.OriginalSource as DependencyObject))
                return;
            _pressPt = e.GetPosition(_pill);
            _isPressingPill = true;
            _swipedThisPress = false;
            e.Handled = true;   // the bar's empty part drags the window in front; the island must not
        };

        _pill.PreviewMouseMove += (_, e) =>
        {
            if (!_isPressingPill || _swipedThisPress) return;
            if (e.LeftButton != MouseButtonState.Pressed) { _isPressingPill = false; return; }
            var pos = e.GetPosition(_pill);
            if (pos.Y - _pressPt.Y >= 10.0)
            {
                _swipedThisPress = true;
                ManualLockUntil = DateTime.UtcNow.AddSeconds(30);
                CycleMode(1);
            }
        };

        _pill.PreviewMouseLeftButtonUp += (_, e) =>
        {
            bool pressed = _isPressingPill, swiped = _swipedThisPress;
            _isPressingPill = false;
            _swipedThisPress = false;
            if (!pressed) return;
            e.Handled = true;
            if (!swiped) ToggleExpanded();
        };

        // Releasing below the island after a drag still counts as the end of the press.
        _pill.MouseLeave += (_, e) =>
        {
            if (_isPressingPill && !_swipedThisPress && e.LeftButton == MouseButtonState.Pressed && e.GetPosition(_pill).Y > _pill.ActualHeight)
            {
                _swipedThisPress = true;
                ManualLockUntil = DateTime.UtcNow.AddSeconds(30);
                CycleMode(1);
            }
        };

        // Drag-and-drop File Hub directly on the pill
        _pill.PreviewDragEnter += OnPillDragEnterOrOver;
        _pill.PreviewDragOver += OnPillDragEnterOrOver;
        _pill.PreviewDragLeave += (_, e) =>
        {
            _dragLeaveTimer.Stop();
            _dragLeaveTimer.Start();
            e.Handled = true;
        };
        _pill.PreviewDrop += OnPillDrop;
    }

    private void OnPillDragEnterOrOver(object sender, DragEventArgs e)
    {
        _dragLeaveTimer.Stop();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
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
            SetDragVisuals(true);
        }
    }

    private void OnDragLeaveTimeout(object sender, EventArgs e)
    {
        _dragLeaveTimer.Stop();
        if (_isDragTarget)
        {
            _isDragTarget = false;
            SetDragVisuals(false);
        }
    }

    private void SetDragVisuals(bool dragging)
    {
        _pill.Background = dragging ? DragFill : Brushes.Transparent;
        _pill.BorderBrush = dragging ? IslandUi.DragRim : IslandUi.RimBrush;
        _dragHint.Visibility = dragging ? Visibility.Visible : Visibility.Collapsed;
        _compactHost.Visibility = dragging ? Visibility.Collapsed : Visibility.Visible;
        if (dragging) _albumWash.Visibility = Visibility.Collapsed;
        else UpdateAlbumWash();
    }

    private void OnPillDrop(object sender, DragEventArgs e)
    {
        _dragLeaveTimer.Stop();
        _isDragTarget = false;
        SetDragVisuals(false);
        e.Handled = true;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
            return;

        IslandShelfService.Instance.AddFiles(paths);
        ManualLockUntil = DateTime.UtcNow.AddSeconds(30);
        SetMode(PillMode.FileHub, animate: false);
        RefreshFileHubView();
        Expand(PillMode.FileHub, null, 6);
    }


    // ---- Mode Cycling & Animations ----

    // ---- Mode Cycling & Animations ----

    private void CycleMode(int delta)
    {
        int total = Enum.GetValues<PillMode>().Length;
        int next = ((int)Mode + delta + total) % total;
        SetMode((PillMode)next, animate: true, slideFromY: delta >= 0 ? -12 : 12);
    }

    private void SetMode(PillMode mode, bool animate, double slideFromY = -12)
    {
        if (Mode == mode)
        {
            ApplyModeVisuals(animate: false);
            return;
        }

        Mode = mode;
        ApplyModeVisuals(animate, slideFromY);
    }

    private void ApplyModeVisuals(bool animate, double slideFromY = -12)
    {
        _musicView.Visibility = Mode == PillMode.Music ? Visibility.Visible : Visibility.Collapsed;
        _pomoView.Visibility = Mode == PillMode.Pomodoro ? Visibility.Visible : Visibility.Collapsed;
        _wellnessView.Visibility = Mode == PillMode.Wellness ? Visibility.Visible : Visibility.Collapsed;
        _fileHubView.Visibility = Mode == PillMode.FileHub ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _modeDots.Length; i++)
        {
            bool active = i == (int)Mode;
            _modeDots[i].Width = active ? 10 : 3;
            _modeDots[i].Background = active ? DotActiveBrush : DotInactiveBrush;
        }

        UpdateAlbumWash();

        if (Mode == PillMode.Wellness) RefreshWellnessView();
        else if (Mode == PillMode.Pomodoro) RefreshPomodoroView();
        else if (Mode == PillMode.FileHub) RefreshFileHubView();

        if (animate)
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
        bool show = Mode == PillMode.Music &&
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
            _hiddenForGame = GameDetector.IsGameInFront();

        if (_hiddenForGame) return;

        if (_tickCount % 12 == 0)
            _ = PollMediaAsync();

        if (Mode == PillMode.Music)
            UpdateMusicTickVisuals();

        if (_tickCount % 8 == 0)
        {
            if (Mode == PillMode.Pomodoro) RefreshPomodoroView();
            else if (Mode == PillMode.Wellness) RefreshWellnessView();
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
            if (_attached)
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
        bool startedPlaying = !_wasPlaying && state.IsPlaying && !_firstMediaState;
        _firstMediaState = false;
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

        if (startedPlaying && DateTime.UtcNow >= ManualLockUntil && !FocusTimerService.Instance.IsRunning && !Busy)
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

        if (startedNow && !Busy)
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

    private void OnShelfChanged() => Dispatcher.BeginInvoke(RefreshFileHubView);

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

    // ---- Wellness reminder: the island expands in place to show it ----

    private void OnWellnessAlertTriggered(WellnessAlert alert) => Dispatcher.BeginInvoke(() =>
    {
        if (alert == null || GameDetector.IsGameInFront() || !_attached || !IsOnPrimaryScreen())
            return;

        // The reminder comes out of the island itself: it expands showing the reminder.
        Expand(PillMode.Wellness, alert, 12);
        RefreshWellnessView();
    });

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
}
