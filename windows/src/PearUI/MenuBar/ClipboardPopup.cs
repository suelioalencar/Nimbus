using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PearUI.Core;
using PearUI.Shell;

namespace PearUI.MenuBar;

/// <summary>Maccy-style clipboard history: type to search, click or press Enter / Ctrl+1…9 to paste.
/// All / Text / Links / Images narrow the list (Ctrl+Tab and Ctrl+Shift+Tab switch between them).</summary>
public sealed class ClipboardPopup : BarPopup
{
    private const double ThumbSize = 40;     // legacy small size (kept for decoding fallbacks)
    private const double PreviewH = 110;     // image rows show the picture itself, this tall (DIPs)
    private const double PreviewMaxW = 270;
    private static readonly string Times = ((char)0xD7).ToString(); // the multiplication sign, as in 1920x1080
    private static readonly string PhotoGlyph = ((char)0xE91B).ToString(); // Segoe Fluent Icons "Photo", while a thumbnail loads

    private readonly IntPtr _target; // window that had focus before the popup opened
    private readonly TextBox _search = new();
    private readonly StackPanel _list = new();
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 330 };
    private readonly List<(Border Row, ClipEntry Entry)> _rows = new();
    private readonly List<(RadioButton Button, ClipKind? Kind)> _filters = new();
    // Thumbnails decoded for this popup, by image id. Dropped when it closes, so no bitmap outlives the popup.
    private readonly Dictionary<string, Task<BitmapSource>> _thumbs = new();
    private ClipKind? _filter; // null = All
    private bool _closed;
    private int _hot = -1;

    public ClipboardPopup(IntPtr target) : base(380)
    {
        _target = target;
        FallbackCornerRadius = 10;

        _search.FontSize = 13;
        _search.Padding = new Thickness(8, 4, 8, 4);
        _search.BorderThickness = new Thickness(0);
        _search.VerticalContentAlignment = VerticalAlignment.Center;
        _search.SetResourceReference(Control.BackgroundProperty, "Brush.Field");
        _search.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        _search.SetResourceReference(TextBox.CaretBrushProperty, "Brush.Text");
        AutomationProperties.SetName(_search, Loc.T("Search clipboard history")); // the hint below is not its label
        var searchBox = new Border { CornerRadius = new CornerRadius(6), Margin = new Thickness(8, 8, 8, 4) };
        searchBox.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
        var hint = new TextBlock
        {
            Text = "Type to search…", Opacity = 0.45, FontSize = 13, IsHitTestVisible = false,
            Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        var field = new Grid();
        field.Children.Add(_search);
        field.Children.Add(hint);
        searchBox.Child = field;
        _search.TextChanged += (_, _) => { hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Rebuild(); };

        _scroll.Content = _list;
        var sep = new Border { Height = 1, Margin = new Thickness(12, 4, 12, 4) };
        sep.SetResourceReference(Border.BackgroundProperty, "Brush.Separator");

        var footer = new StackPanel { Margin = new Thickness(0, 0, 0, 5) };
        footer.Children.Add(MakeRow("Clear History (keeps pinned)", null, () => { ClipboardHistory.Instance.Clear(); Rebuild(); }, isAction: true));

        var root = new StackPanel();
        root.Children.Add(searchBox);
        root.Children.Add(BuildFilters());
        root.Children.Add(new Border { Height = 4 });
        root.Children.Add(_scroll);
        root.Children.Add(sep);
        root.Children.Add(footer);
        Content = root;

        PreviewKeyDown += OnKey;
        Rebuild();
    }

    protected override void OnShown() => Dispatcher.BeginInvoke(() => _search.Focus(), System.Windows.Threading.DispatcherPriority.Input);

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _thumbs.Clear();
        _rows.Clear();
        _list.Children.Clear(); // lets the thumbnails go with the rows
        base.OnClosed(e);
    }

    // ---------- filters ----------
    /// <summary>
    /// All / Text / Links / Images as one segmented control under the search box (Images only while copied images are
    /// kept). The segments never take focus, so typing stays in the search box; Ctrl+Tab and Ctrl+Shift+Tab move along.
    /// </summary>
    private Border BuildFilters()
    {
        bool images = SettingsStore.Current.ClipboardImages;
        var bar = new UniformGrid { Rows = 1, Columns = images ? 4 : 3 };
        AddFilter(bar, Loc.T("All"), null);
        AddFilter(bar, Loc.T("Text"), ClipKind.Text);
        AddFilter(bar, Loc.T("Links"), ClipKind.Link);
        if (images) AddFilter(bar, Loc.T("Images"), ClipKind.Image);
        UpdateFilterLook();
        var box = new Border { Child = bar, CornerRadius = new CornerRadius(6), Padding = new Thickness(2), Margin = new Thickness(8, 2, 8, 2) };
        box.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
        return box;
    }

    private void AddFilter(Panel bar, string label, ClipKind? kind)
    {
        var button = new RadioButton
        {
            Content = label, Template = FilterTemplate, Focusable = false, FontSize = 12, MinHeight = 24,
            Padding = new Thickness(8, 3, 8, 4), Cursor = Cursors.Hand, Background = Brushes.Transparent,
            IsChecked = kind == _filter, // set before Checked is hooked: the first list is built by the constructor
        };
        AutomationProperties.SetName(button, label);
        button.Checked += (_, _) => { _filter = kind; UpdateFilterLook(); Rebuild(); };
        button.MouseEnter += (_, _) => UpdateFilterLook();
        button.MouseLeave += (_, _) => UpdateFilterLook();
        _filters.Add((button, kind));
        bar.Children.Add(button);
    }

    /// <summary>The chosen filter is filled with the accent colour and bold, so colour is not the only sign.</summary>
    private void UpdateFilterLook()
    {
        foreach (var (button, _) in _filters)
        {
            bool on = button.IsChecked == true;
            if (on) button.SetResourceReference(Control.BackgroundProperty, "Brush.Accent");
            else if (button.IsMouseOver) button.SetResourceReference(Control.BackgroundProperty, "Brush.Hover");
            else button.Background = Brushes.Transparent;
            button.SetResourceReference(Control.ForegroundProperty, on ? "Brush.AccentText" : "Brush.Text");
            button.FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private void CycleFilter(int delta)
    {
        int i = _filters.FindIndex(f => f.Button.IsChecked == true);
        _filters[(Math.Max(i, 0) + delta + _filters.Count) % _filters.Count].Button.IsChecked = true; // Checked rebuilds
    }

    private static readonly ControlTemplate FilterTemplate = MakeFilterTemplate();

    private static ControlTemplate MakeFilterTemplate()
    {
        var t = new ControlTemplate(typeof(RadioButton));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        t.VisualTree = bd;
        return t;
    }

    private string EmptyText() => _filter switch
    {
        ClipKind.Text => Loc.T("No text copied yet"),
        ClipKind.Link => Loc.T("No links copied yet"),
        ClipKind.Image => Loc.T("No images copied yet"),
        _ => "Nothing copied yet",
    };

    private void Rebuild()
    {
        double offset = _scroll.VerticalOffset;
        _list.Children.Clear();
        _rows.Clear();
        _hot = -1;
        string q = _search.Text.Trim();
        var items = ClipboardHistory.Instance.Items
            .Where(t => _filter == null || t.Kind == _filter)
            .Where(t => q.Length == 0 || (!t.IsImage && t.Text.Contains(q, StringComparison.CurrentCultureIgnoreCase))) // search reads text only
            .ToList();

        if (items.Count == 0)
        {
            _list.Children.Add(new TextBlock
            {
                Text = q.Length == 0 ? EmptyText() : "No matches", Opacity = 0.5, FontSize = 13,
                Margin = new Thickness(14, 8, 14, 8),
            });
            return;
        }

        bool lastPinned = false;
        for (int i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (lastPinned && !entry.Pinned) // thin line between pinned and the rest
            {
                var line = new Border { Height = 1, Margin = new Thickness(12, 3, 12, 3) };
                line.SetResourceReference(Border.BackgroundProperty, "Brush.Separator");
                _list.Children.Add(line);
            }
            lastPinned = entry.Pinned;
            var row = MakeClipRow(entry, i < 9 ? $"Ctrl+{i + 1}" : null);
            _rows.Add((row, entry));
            _list.Children.Add(row);
        }
        SetHot(0);
        _scroll.UpdateLayout();
        if (offset > 0) _scroll.ScrollToVerticalOffset(offset);
    }

    private TextBlock IconButton(string glyph, string tip, Action click)
    {
        var tb = new TextBlock
        {
            Text = glyph, FontSize = 12, Width = 22, Height = 20, TextAlignment = TextAlignment.Center, Padding = new Thickness(0, 2, 0, 0),
            Cursor = Cursors.Hand, ToolTip = tip, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        tb.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        tb.MouseLeftButtonDown += (_, e) => e.Handled = true;
        return tb;
    }

    private Border MakeClipRow(ClipEntry entry, string hint)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // pin marker
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // text
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // shortcut hint
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // pin / delete buttons

        var marker = new TextBlock { Text = entry.Pinned ? "\uE840" : "", FontSize = 11, Width = entry.Pinned ? 18 : 0, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.9 };
        marker.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        FrameworkElement text = entry.IsImage
            ? MakeImageContent(entry)
            : new TextBlock { Text = Preview(entry.Text), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = Tip(entry.Text) };
        var g = new TextBlock { Text = hint ?? "", FontSize = 12, Opacity = 0.5, Margin = new Thickness(12, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
        buttons.Children.Add(IconButton(entry.Pinned ? "\uE77A" : "\uE718", entry.Pinned ? "Unpin" : "Pin to the top", () =>
        {
            ClipboardHistory.Instance.TogglePin(entry); Rebuild();
        }));
        buttons.Children.Add(IconButton("\uE711", "Delete", () =>
        {
            ClipboardHistory.Instance.Remove(entry); Rebuild();
        }));

        Grid.SetColumn(text, 1);
        Grid.SetColumn(g, 2);
        Grid.SetColumn(buttons, 3);
        grid.Children.Add(marker);
        grid.Children.Add(text);
        grid.Children.Add(g);
        grid.Children.Add(buttons);

        var row = new ClipRow(() => Paste(entry))
        {
            Child = grid, CornerRadius = new CornerRadius(5), Margin = new Thickness(5, 0, 5, 0),
            Padding = new Thickness(9, 3, 6, 3), Background = Brushes.Transparent, MinHeight = 28,
        };
        AutomationProperties.SetName(row, entry.Kind switch
        {
            ClipKind.Image => Loc.F("Image, {0} by {1} pixels", entry.Width, entry.Height),
            ClipKind.Link => Loc.F("Link, {0}", Preview(entry.Text)),
            _ => Preview(entry.Text),
        });
        row.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.Text");
        row.MouseEnter += (_, _) => { int i = _rows.FindIndex(x => x.Row == row); if (i >= 0) SetHot(i); };
        row.MouseLeftButtonUp += (_, _) => Paste(entry);
        return row;
    }

    /// <summary>A thumbnail (decoded off the UI thread, small) and "Image 1920x1080".</summary>
    private FrameworkElement MakeImageContent(ClipEntry entry)
    {
        // DownOnly: a small image (an icon) stays sharp at its own size instead of being blown up to the box.
        double aspect = entry.Height > 0 ? entry.Width / (double)entry.Height : 1.6;
        double boxW = Math.Clamp(PreviewH * aspect, 60, PreviewMaxW);
        double boxH = Math.Min(PreviewH, boxW / Math.Max(0.1, aspect));
        var picture = new Image { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxWidth = boxW, MaxHeight = boxH };
        var placeholder = new TextBlock { Text = PhotoGlyph, FontSize = 16, Opacity = 0.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        placeholder.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var frame = new Grid();
        frame.Children.Add(placeholder);
        frame.Children.Add(picture);
        var thumb = new Border { Width = boxW, Height = boxH, CornerRadius = new CornerRadius(7), ClipToBounds = true, Child = frame, HorizontalAlignment = HorizontalAlignment.Left };
        thumb.Clip = new RectangleGeometry(new Rect(0, 0, boxW, boxH), 7, 7);
        thumb.SetResourceReference(Border.BackgroundProperty, "Brush.Field");

        var label = new TextBlock
        {
            Text = Loc.F("Image {0}" + Times + "{1}", entry.Width, entry.Height), FontSize = 11, Opacity = 0.6, Margin = new Thickness(1, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 5, 0, 5) };
        panel.Children.Add(thumb);
        panel.Children.Add(label);
        _ = ShowThumbnailAsync(entry, picture, placeholder, boxW);
        return panel;
    }

    private async Task ShowThumbnailAsync(ClipEntry entry, Image picture, TextBlock placeholder, double boxW)
    {
        string id = entry.ImageId;
        if (!_thumbs.TryGetValue(id, out var load))
        {
            // Decode just enough pixels for the box on this screen: its longer side fills ThumbSize.
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double longer = Math.Max(1, Math.Max(entry.Width, entry.Height));
            int width = (int)Math.Ceiling(boxW * scale);
            width = Math.Clamp(width, 1, Math.Max(1, entry.Width));
            load = Task.Run(() => ClipImageStore.LoadThumbnail(id, width));
            _thumbs[id] = load;
        }
        var bitmap = await load;
        if (_closed || bitmap == null) return; // missing file: the placeholder glyph stays
        picture.Source = bitmap;
        placeholder.Visibility = Visibility.Collapsed;
    }

    private static string Tip(string text) => text.Length > 600 ? text[..600] + "…" : text;

    private static string Preview(string text)
    {
        var line = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        line = line.Replace('\t', ' ');
        return line.Length > 90 ? line[..90] + "…" : line;
    }

    private Border MakeRow(string header, string hint, Action action, bool isAction)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var h = new TextBlock { Text = header, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var g = new TextBlock { Text = hint ?? "", FontSize = 12, Opacity = 0.5, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(g, 1);
        grid.Children.Add(h);
        grid.Children.Add(g);
        var row = new Border
        {
            Child = grid, CornerRadius = new CornerRadius(5), Margin = new Thickness(5, 0, 5, 0),
            Padding = new Thickness(9, 4, 10, 5), Background = Brushes.Transparent,
        };
        row.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.Text");
        row.MouseEnter += (_, _) => { if (isAction) { SetHot(-1); Highlight(row, true); } };
        row.MouseLeave += (_, _) => { if (isAction) Highlight(row, false); };
        row.MouseLeftButtonUp += (_, _) => action();
        return row;
    }

    private static void Highlight(Border row, bool on)
    {
        if (on)
        {
            row.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
            row.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.AccentText");
        }
        else
        {
            row.Background = Brushes.Transparent;
            row.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.Text");
        }
    }

    private void SetHot(int index)
    {
        if (_hot >= 0 && _hot < _rows.Count) { Highlight(_rows[_hot].Row, false); ShowButtons(_rows[_hot].Row, false); }
        _hot = index;
        if (_hot >= 0 && _hot < _rows.Count)
        {
            Highlight(_rows[_hot].Row, true);
            ShowButtons(_rows[_hot].Row, true);
            _rows[_hot].Row.BringIntoView();
        }
    }

    private static void ShowButtons(Border row, bool on)
    {
        if (row.Child is Grid g && g.Children.Count > 3 && g.Children[3] is StackPanel sp)
            sp.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ctrl && e.Key == Key.Tab) // next / previous filter; focus stays in the search box
        {
            CycleFilter((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            int i = e.Key - Key.D1;
            if (i < _rows.Count) Paste(_rows[i].Entry);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Down when _rows.Count > 0: SetHot(Math.Min(_hot + 1, _rows.Count - 1)); break;
            case Key.Up when _rows.Count > 0: SetHot(Math.Max(_hot - 1, 0)); break;
            case Key.Enter when _hot >= 0 && _hot < _rows.Count: Paste(_rows[_hot].Entry); break;
            case Key.Delete when _hot >= 0 && _hot < _rows.Count && Keyboard.Modifiers == ModifierKeys.Shift:
                ClipboardHistory.Instance.Remove(_rows[_hot].Entry); Rebuild(); break;
            case Key.P when ctrl && _hot >= 0 && _hot < _rows.Count:
                ClipboardHistory.Instance.TogglePin(_rows[_hot].Entry); Rebuild(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Paste(ClipEntry entry)
    {
        CloseMenu();
        if (!ClipboardHistory.Instance.Restore(entry)) return;
        Keys.SendTo(_target, Keys.Ctrl, (byte)'V'); // back to the app you were in, then paste
    }

    /// <summary>A history row that screen readers can find and invoke: a plain Border has no automation peer, so its
    /// AutomationProperties.Name would never be read.</summary>
    private sealed class ClipRow : Border
    {
        public ClipRow(Action invoke) => Invoke = invoke;
        public Action Invoke { get; }
        protected override AutomationPeer OnCreateAutomationPeer() => new ClipRowPeer(this);
    }

    private sealed class ClipRowPeer : FrameworkElementAutomationPeer, IInvokeProvider
    {
        public ClipRowPeer(ClipRow owner) : base(owner) { }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override string GetClassNameCore() => "ClipboardHistoryRow";
        public override object GetPattern(PatternInterface pattern) => pattern == PatternInterface.Invoke ? this : base.GetPattern(pattern);
        void IInvokeProvider.Invoke() => ((ClipRow)Owner).Invoke();
    }
}
