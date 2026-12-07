using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using PearUI.MenuBar;
using PearUI.Native;
using PearUI.Shell;
using Forms = System.Windows.Forms;

namespace PearUI.OpenPixel;

/// <summary>Brushes and small controls shared by the island's pill and the panels that open under it.</summary>
internal static class IslandUi
{
    public static readonly Brush ObsidianFill = FrozenBrush(0xFA, 0x07, 0x07, 0x09);
    public static readonly Brush PanelFill = FrozenBrush(0xF4, 0x0B, 0x0B, 0x0E);
    public static readonly Brush DefaultRim = FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
    public static readonly Brush DragRim = FrozenBrush(0xFF, 0x38, 0xBD, 0xF8);
    public static readonly Brush CyanAccent = FrozenBrush(0xFF, 0x38, 0xBD, 0xF8);
    public static readonly Brush CoralAccent = FrozenBrush(0xFF, 0xFF, 0x6B, 0x6B);
    public static readonly Brush SubtleChipBg = FrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
    public static readonly Brush SubtleChipHoverBg = FrozenBrush(0x2E, 0xFF, 0xFF, 0xFF);
    public static readonly Brush SubtleBorder = FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);

    public static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    public static bool IsInteractiveSource(DependencyObject d)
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

    public static bool IsDescendantOrSelf(DependencyObject d, DependencyObject ancestor)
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

    public static Border MakeTrayPill(string text, Action onClick)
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

    public static Border MakeCardActionPill(string text, bool isPrimary, Action onClick)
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

    public static async Task LoadChipIconAsync(Image target, string path)
    {
        try
        {
            var img = await ShellIcons.GetAsync(path, 32);
            if (img != null) target.Source = img;
        }
        catch { }
    }
}

/// <summary>
/// The file-drop card: opens as a panel flush under the island (attached to the bar's bottom edge) after files are dropped on the
/// island, listing them as chips that can be dragged back out.
/// </summary>
public sealed class IslandTrayPopup : BarPopup
{
    private readonly TextBlock _header;
    private readonly Border _clearBtn;
    private readonly StackPanel _chips;
    private readonly DispatcherTimer _hideTimer;
    private readonly bool _autoHide;
    private bool _draggingOut;

    public IslandTrayPopup(bool autoHide) : base(370)
    {
        _autoHide = autoHide;
        FallbackCornerRadius = 14;
        System.Windows.Documents.TextElement.SetForeground(this, Brushes.White);

        var icon = new TextBlock
        {
            Text = "",
            FontSize = 13,
            Foreground = IslandUi.CyanAccent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _header = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(icon);
        left.Children.Add(_header);

        _clearBtn = IslandUi.MakeTrayPill("Limpar", () => IslandShelfService.Instance.Clear());
        var close = IslandUi.MakeTrayPill("×", CloseMenu);
        close.Margin = new Thickness(5, 0, 0, 0);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_clearBtn);
        right.Children.Add(close);

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(left);
        Grid.SetColumn(right, 1);
        header.Children.Add(right);

        _chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 10, 0, 0),
            Content = _chips,
        };

        var body = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };
        body.Children.Add(header);
        body.Children.Add(scroll);

        Content = new Border { Background = IslandUi.PanelFill, CornerRadius = new CornerRadius(0, 0, 14, 14), Child = body };

        _hideTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, OnHideTick, Dispatcher);
        _hideTimer.Stop();

        Refresh();
    }

    protected override Color GlassTint => Color.FromArgb(0xE0, 0x07, 0x07, 0x09);

    protected override void ApplyGlass()
    {
        base.ApplyGlass();
        Backdrop.SetCorners(Handle, round: true, border: null);
    }

    protected override void OnShown()
    {
        IslandShelfService.Instance.Changed += OnShelfChanged;
        Closed += (_, _) =>
        {
            IslandShelfService.Instance.Changed -= OnShelfChanged;
            _hideTimer.Stop();
        };
        if (_autoHide) _hideTimer.Start();
    }

    private void OnHideTick(object sender, EventArgs e)
    {
        if (IsMouseOver || _draggingOut) return;
        _hideTimer.Stop();
        CloseMenu();
    }

    private void OnShelfChanged() => Dispatcher.BeginInvoke(Refresh);

    private void Refresh()
    {
        int count = IslandShelfService.Instance.Count;
        _header.Text = $"{count} arquivo(s) na Ilha · Arraste para fora";
        _clearBtn.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RebuildChips();
    }

    private void RebuildChips()
    {
        _chips.Children.Clear();
        var items = IslandShelfService.Instance.Items;

        if (items.Count == 0)
        {
            _chips.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = IslandUi.FrozenBrush(0x38, 0x38, 0xBD, 0xF8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 7, 12, 7),
                Background = IslandUi.FrozenBrush(0x14, 0x38, 0xBD, 0xF8),
                Child = new TextBlock
                {
                    Text = "Solte arquivos ou pastas na Ilha para guardar",
                    FontSize = 11.5,
                    Foreground = IslandUi.FrozenBrush(0xCC, 0xFF, 0xFF, 0xFF),
                },
            });
            return;
        }

        foreach (string filePath in items)
        {
            string path = filePath;
            string name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(name)) name = path;

            var icon = new Image { Width = 16, Height = 16, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            _ = IslandUi.LoadChipIconAsync(icon, path);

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
                Foreground = IslandUi.FrozenBrush(0x99, 0xFF, 0xFF, 0xFF),
                Padding = new Thickness(3, 0, 2, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = "interactive",
            };
            removeTb.MouseEnter += (_, _) => removeTb.Foreground = Brushes.White;
            removeTb.MouseLeave += (_, _) => removeTb.Foreground = IslandUi.FrozenBrush(0x99, 0xFF, 0xFF, 0xFF);
            removeTb.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
            removeTb.PreviewMouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                IslandShelfService.Instance.RemoveFile(path);
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(icon);
            row.Children.Add(label);
            row.Children.Add(removeTb);

            var chip = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = IslandUi.SubtleChipBg,
                BorderBrush = IslandUi.SubtleBorder,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 5, 7, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.SizeAll,
                ToolTip = path,
                Tag = "interactive",
                Child = row,
            };
            chip.MouseEnter += (_, _) => chip.Background = IslandUi.SubtleChipHoverBg;
            chip.MouseLeave += (_, _) => chip.Background = IslandUi.SubtleChipBg;

            Point? dragStart = null;
            chip.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (IslandUi.IsDescendantOrSelf(e.OriginalSource as DependencyObject, removeTb))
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

            _chips.Children.Add(chip);
        }
    }
}

/// <summary>
/// A wellness reminder falling out of the island: a card that slides down from the bar's bottom edge, directly under the island,
/// with Done / Snooze. It is a no-activate topmost window whose top edge sits on the bar's bottom edge, so the card appears to
/// come out from behind the bar.
/// </summary>
public sealed class IslandDropCardWindow : OverlayWindow
{
    private const double CardWidth = 320;
    private const double WindowWidth = 360;
    private const double ShadowRoom = 18;

    private static IslandDropCardWindow _current;

    /// <summary>Shows (or replaces) the card with its top-centre at the given screen point (device pixels).</summary>
    public static void Present(WellnessAlert alert, int centerXPx, int topYPx)
    {
        if (_current == null) _current = new IslandDropCardWindow();
        _current.Display(alert, centerXPx, topYPx);
    }

    public static void Dismiss() => _current?.Retract();

    private readonly Border _card;
    private readonly Border _iconCircle;
    private readonly TextBlock _glyph;
    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly TranslateTransform _translate = new();
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly DispatcherTimer _retractTimer;
    private WellnessAlert _alert;
    private int _generation;
    private double _cardHeight = 120;

    private IslandDropCardWindow() : base(SurfaceKind.Transparent, noActivate: true)
    {
        Title = "OpenPixel Island Reminder";
        WrapContent = false;
        ToolWindow = true;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Manual;
        Width = WindowWidth;
        Height = 160;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _glyph = new TextBlock { FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _glyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

        _iconCircle = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _glyph,
        };

        _title = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
        _subtitle = new TextBlock
        {
            FontSize = 11.5,
            Foreground = IslandUi.FrozenBrush(0xC2, 0xFF, 0xFF, 0xFF),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var textCol = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(_title);
        textCol.Children.Add(_subtitle);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(_iconCircle);
        Grid.SetColumn(textCol, 1);
        body.Children.Add(textCol);

        var done = IslandUi.MakeCardActionPill("Feito ✓", isPrimary: true, () =>
        {
            if (_alert != null) WellnessReminderService.Instance.MarkDone(_alert.Id);
            Retract();
        });
        var snooze = IslandUi.MakeCardActionPill("Adiar 10m", isPrimary: false, () =>
        {
            if (_alert != null) WellnessReminderService.Instance.Snooze(_alert.Id, 10);
            Retract();
        });
        snooze.Margin = new Thickness(8, 0, 0, 0);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        actions.Children.Add(done);
        actions.Children.Add(snooze);

        var content = new StackPanel();
        content.Children.Add(body);
        content.Children.Add(actions);

        var group = new TransformGroup();
        group.Children.Add(_scale);
        group.Children.Add(_translate);

        _card = new Border
        {
            Width = CardWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(0, 0, 18, 18),
            Background = IslandUi.PanelFill,
            BorderBrush = IslandUi.CyanAccent,
            BorderThickness = new Thickness(1.2, 0, 1.2, 1.2),
            Margin = new Thickness(0, 0, 0, ShadowRoom),
            Padding = new Thickness(14, 12, 14, 12),
            RenderTransformOrigin = new Point(0.5, 0),
            RenderTransform = group,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 4, Opacity = 0.6 },
            Child = content,
        };

        // Only the card has a background: the rest of the window lets clicks through.
        Content = new Grid { Children = { _card } };

        _retractTimer = new DispatcherTimer(TimeSpan.FromSeconds(12), DispatcherPriority.Normal, (_, _) =>
        {
            if (_card.IsMouseOver) return;
            Retract();
        }, Dispatcher);
        _retractTimer.Stop();
        _card.MouseEnter += (_, _) => _retractTimer.Stop();
        _card.MouseLeave += (_, _) => { if (IsVisible) _retractTimer.Start(); };

        Closed += (_, _) =>
        {
            _retractTimer.Stop();
            if (ReferenceEquals(_current, this)) _current = null;
        };
    }

    private void Display(WellnessAlert alert, int centerXPx, int topYPx)
    {
        _alert = alert;
        _generation++;

        var c = alert.AccentColor;
        var accent = IslandUi.FrozenBrush(0xFF, c.R, c.G, c.B);
        _card.BorderBrush = IslandUi.FrozenBrush(0xA6, c.R, c.G, c.B);
        _iconCircle.Background = IslandUi.FrozenBrush(0x2E, c.R, c.G, c.B);
        _iconCircle.BorderBrush = IslandUi.FrozenBrush(0x66, c.R, c.G, c.B);
        _glyph.Text = alert.Glyph;
        _glyph.Foreground = accent;
        _title.Text = alert.Title;
        _subtitle.Text = alert.Subtitle;

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        var screen = Forms.Screen.FromPoint(new System.Drawing.Point(centerXPx, topYPx));
        double s = Win32.GetScaleForScreen(screen);
        if (s <= 0) s = 1;

        ((UIElement)Content).Measure(new Size(WindowWidth, double.PositiveInfinity));
        double hDip = Math.Ceiling(((UIElement)Content).DesiredSize.Height);
        _cardHeight = Math.Max(40, hDip - ShadowRoom);
        Height = hDip;

        int wPx = (int)Math.Ceiling(WindowWidth * s);
        int hPx = (int)Math.Ceiling(hDip * s);
        int x = centerXPx - wPx / 2;
        var area = screen.WorkingArea;
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - wPx));
        int y = Math.Max(screen.Bounds.Top, topYPx);
        Left = x / s;
        Top = y / s;

        _translate.BeginAnimation(TranslateTransform.YProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _card.BeginAnimation(OpacityProperty, null);
        _translate.Y = -(_cardHeight + 6);
        _scale.ScaleX = 0.9;
        _scale.ScaleY = 0.9;
        _card.Opacity = 0;

        PlacePx(x, y, wPx, hPx);
        if (!IsVisible) Show();
        PlacePx(x, y, wPx, hPx);

        // It falls out from behind the bar's bottom edge: the window's top edge is that edge, so what is above it is cut off.
        _translate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-(_cardHeight + 6), 0, TimeSpan.FromMilliseconds(520)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 } });
        var scaleEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.9, 1.0, TimeSpan.FromMilliseconds(440)) { EasingFunction = scaleEase });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.9, 1.0, TimeSpan.FromMilliseconds(440)) { EasingFunction = scaleEase });
        _card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));

        _retractTimer.Stop();
        _retractTimer.Start();
    }

    private void Retract()
    {
        _retractTimer.Stop();
        if (!IsVisible) return;

        int gen = ++_generation;
        var yAnim = new DoubleAnimation(0, -(_cardHeight + 6), TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        yAnim.Completed += (_, _) =>
        {
            if (gen != _generation) return;
            try { Close(); } catch { }
        };
        _translate.BeginAnimation(TranslateTransform.YProperty, yAnim);
        _card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)));
    }
}
