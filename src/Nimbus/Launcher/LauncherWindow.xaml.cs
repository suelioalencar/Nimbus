using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Forms = System.Windows.Forms;

namespace Nimbus.Launcher;

/// <summary>Universal Spotlight-style search window with list/grid zoom and live file preview.</summary>
public partial class LauncherWindow : Shell.OverlayWindow
{
    private const double ListBaseWidth = 740;
    private const double SplitBaseWidth = 1100;
    private const double GridZoomThreshold = 0.45;
    private const double SettleMs = 500;

    private static readonly HashSet<string> ThumbnailExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".gif", ".bmp", ".ico", ".tif", ".tiff", ".webp", ".heic", ".avif",
        ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".mkv", ".webm", ".mpg", ".mpeg", ".pdf"
    };

    public static readonly DependencyProperty ItemIconSizeProperty = DependencyProperty.Register(
        nameof(ItemIconSize), typeof(double), typeof(LauncherWindow), new PropertyMetadata(28.0));

    public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(
        nameof(TileWidth), typeof(double), typeof(LauncherWindow), new PropertyMetadata(100.0));

    public double ItemIconSize
    {
        get => (double)GetValue(ItemIconSizeProperty);
        set => SetValue(ItemIconSizeProperty, value);
    }

    public double TileWidth
    {
        get => (double)GetValue(TileWidthProperty);
        set => SetValue(TileWidthProperty, value);
    }

    private readonly ObservableCollection<SearchResult> _results = new();
    private readonly Dictionary<string, ImageSource> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _iconCacheOrder = new();
    private readonly DispatcherTimer _fileDebounce = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly DispatcherTimer _previewDebounce = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private readonly DispatcherTimer _indexPoll = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private CancellationTokenSource _fileCts;
    private DateTime _shownAt;
    private bool _isGridMode;
    private bool _contextMenuOpen;
    private bool _isDraggingOut;
    private bool _didDrag;
    private bool _suppressSelection;
    private string _lastPreviewPath;
    private Point _dragOrigin;
    private SearchResult _dragItem;
    private Forms.Screen _activeScreen;

    public LauncherWindow() : base(Shell.SurfaceKind.Popup, noActivate: false)
    {
        FallbackCornerRadius = 14;
        InitializeComponent();
        Results.ItemsSource = _results;

        Deactivated += (_, _) =>
        {
            if (PreviewPane.IsFullscreenOpen || _contextMenuOpen || _isDraggingOut) return;
            if ((DateTime.UtcNow - _shownAt).TotalMilliseconds > 150) HideLauncher();
        };

        PreviewKeyDown += Window_PreviewKeyDown;
        PreviewMouseWheel += Window_PreviewMouseWheel;

        PreviewPane.OpenRequested += path =>
        {
            HideLauncher();
            Launch.Open(path);
            Query.Clear();
        };
        PreviewPane.RevealRequested += path =>
        {
            HideLauncher();
            Launch.RevealInExplorer(path);
            Query.Clear();
        };
        PreviewPane.FullscreenChanged += () =>
        {
            if (!PreviewPane.IsFullscreenOpen && IsVisible)
            {
                Activate();
                Query.Focus();
            }
        };

        _fileDebounce.Tick += async (_, _) =>
        {
            _fileDebounce.Stop();
            await SearchFilesAsync(Query.Text);
        };

        _previewDebounce.Tick += (_, _) =>
        {
            _previewDebounce.Stop();
            SyncPreviewToSelection();
        };

        _indexPoll.Tick += (_, _) => UpdateIndexStatus();
        UniversalFileIndex.Instance.IndexUpdated += OnUniversalIndexUpdated;
        Closed += (_, _) => UniversalFileIndex.Instance.IndexUpdated -= OnUniversalIndexUpdated;

        ApplyZoom(SettingsStore.Current.LauncherZoom, persist: false, reloadIcons: false);
        UpdatePreviewToggleButton();
    }

    public void Toggle()
    {
        if (IsVisible)
        {
            if ((DateTime.UtcNow - _shownAt).TotalMilliseconds < SettleMs) return;
            HideLauncher();
        }
        else
        {
            ShowLauncher();
        }
    }

    public void ShowLauncher()
    {
        Win32.GetCursorPos(out var p);
        _activeScreen = Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));
        double s = Win32.GetScaleForScreen(_activeScreen);
        var b = _activeScreen.Bounds;

        _shownAt = DateTime.UtcNow;
        if (AppCatalog.Instance.Apps.Count == 0) _ = AppCatalog.Instance.LoadAsync(); else AppCatalog.Instance.RefreshIfStale(TimeSpan.FromSeconds(30));
        UniversalFileIndex.Instance.Start();
        UpdateIndexStatus();
        UpdatePreviewToggleButton();
        UpdateWindowGeometry(centerOnScreen: true);

        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        int w = (int)(Width * s);
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, b.Left + (b.Width - w) / 2, b.Top + (int)(b.Height * 0.16), 0, 0,
            Win32.SWP_NOSIZE);
        Activate();
        Win32.SetForegroundWindow(hwnd);
        Query.Focus();
        Keyboard.Focus(Query);
        Query.SelectAll();
        if (Query.Text.Length > 0) RunSearch();
    }

    public void HideLauncher()
    {
        _fileDebounce.Stop();
        _previewDebounce.Stop();
        _indexPoll.Stop();
        _fileCts?.Cancel();
        _lastPreviewPath = null;
        PreviewPane.Clear();
        Hide();
    }

    private void OnUniversalIndexUpdated()
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateIndexStatus();
            if (IsVisible && !string.IsNullOrWhiteSpace(Query.Text) && !_fileDebounce.IsEnabled)
                _ = SearchFilesAsync(Query.Text);
        });
    }

    private void UpdateIndexStatus()
    {
        bool indexing = UniversalFileIndex.Instance.IsIndexing;
        if (indexing)
        {
            IndexStatusText.Text = _results.Count == 0 && !string.IsNullOrWhiteSpace(Query.Text)
                ? "Indexing files…"
                : "Indexing…";
        }
        IndexStatusText.Visibility = indexing ? Visibility.Visible : Visibility.Collapsed;
        if (indexing && IsVisible)
        {
            if (!_indexPoll.IsEnabled) _indexPoll.Start();
        }
        else
        {
            _indexPoll.Stop();
        }
    }

    /// <summary>A result was chosen with the arrow keys since the last typing: Space then previews it instead of typing a space.</summary>
    private bool _pickedResult;
    /// <summary>A qlite preview was opened from here: it follows the selected result.</summary>
    private bool _qlitePreview;

    private void Query_TextChanged(object sender, TextChangedEventArgs e)
    {
        _pickedResult = false;
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RunSearch();
    }

    private void RunSearch()
    {
        string q = Query.Text;
        _fileCts?.Cancel();
        _fileDebounce.Stop();

        if (string.IsNullOrWhiteSpace(q))
        {
            _suppressSelection = true;
            _results.Clear();
            _suppressSelection = false;
            _lastPreviewPath = null;
            UpdateResultChrome();
            PreviewPane.Clear();
            UpdateIndexStatus();
            return;
        }

        // Preserve existing file results until the async universal search returns so there is no blank flicker.
        UpdateIndexStatus();
        _fileDebounce.Start();
    }

    private async Task SearchFilesAsync(string q)
    {
        _fileCts?.Cancel();
        var cts = new CancellationTokenSource();
        _fileCts = cts;
        var ct = cts.Token;

        List<SearchResult> files;
        try
        {
            files = await Task.Run(() => SearchProviders.UniversalFiles(q, 50, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || q != Query.Text) return;

        // Installed apps, the calculator, commands and settings pages come first, then the files.
        if (AppCatalog.Instance.Apps.Count == 0) _ = AppCatalog.Instance.LoadAsync(); else AppCatalog.Instance.RefreshIfStale(TimeSpan.FromSeconds(30));
        var instant = SearchProviders.Instant(q).OrderByDescending(r => r.Score).Take(8).ToList();
        var paths = new HashSet<string>(instant.Where(r => !string.IsNullOrEmpty(r.FullPath)).Select(r => r.FullPath), StringComparer.OrdinalIgnoreCase);
        ReplaceResults(instant.Concat(files.Where(f => string.IsNullOrEmpty(f.FullPath) || !paths.Contains(f.FullPath))).ToList());
        LoadIcons(_results.ToList());
        UpdateResultChrome();
        UpdateIndexStatus();
    }

    private int CurrentIconPixels()
    {
        double dipSize = ItemIconSize;
        return dipSize >= 64 ? 256 : dipSize >= 32 ? 128 : ShellIcons.PixelsFor(dipSize);
    }

    private void CacheIcon(string key, ImageSource img)
    {
        if (img == null) return;
        if (_iconCache.ContainsKey(key))
        {
            _iconCache[key] = img;
            return;
        }
        if (_iconCache.Count >= 500)
        {
            int toRemove = _iconCache.Count / 2;
            while (toRemove > 0 && _iconCacheOrder.Count > 0)
            {
                if (_iconCache.Remove(_iconCacheOrder.Dequeue()))
                    toRemove--;
            }
        }
        _iconCache[key] = img;
        _iconCacheOrder.Enqueue(key);
    }

    private bool TryApplyCachedIcon(SearchResult r, int reqPx)
    {
        if (r == null || string.IsNullOrEmpty(r.IconSource)) return false;
        if (r.Icon != null && r.LoadedIconPixels >= reqPx) return true;
        if (_iconCache.TryGetValue($"{reqPx}|{r.IconSource}", out var cached) && cached != null)
        {
            r.LoadedIconPixels = reqPx;
            r.Icon = cached;
            return true;
        }
        return false;
    }

    private void ApplyLoadedIcon(SearchResult item, int reqPx, ImageSource img)
    {
        if (img == null) return;
        if (!string.IsNullOrEmpty(item.IconSource))
            CacheIcon($"{reqPx}|{item.IconSource}", img);
        item.LoadedIconPixels = reqPx;
        item.Icon = img;
    }

    private void ReplaceResults(List<SearchResult> items)
    {
        int reqPx = CurrentIconPixels();
        foreach (var r in items)
            TryApplyCachedIcon(r, reqPx);

        if (items.Count == 0)
        {
            _suppressSelection = true;
            _results.Clear();
            _suppressSelection = false;
            return;
        }

        _suppressSelection = true;
        try
        {
            string prevPath = (Results.SelectedItem as SearchResult)?.FullPath;

            for (int i = 0; i < items.Count; i++)
            {
                var incoming = items[i];
                if (i < _results.Count)
                {
                    var existing = _results[i];
                    if (!string.IsNullOrEmpty(existing.FullPath) &&
                        string.Equals(existing.FullPath, incoming.FullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        // Keep existing SearchResult in place to avoid container rebuild and thumbnail flicker.
                        continue;
                    }
                    _results[i] = incoming;
                }
                else
                {
                    _results.Add(incoming);
                }
            }

            while (_results.Count > items.Count)
                _results.RemoveAt(_results.Count - 1);

            int targetIdx = 0;
            if (!string.IsNullOrEmpty(prevPath))
            {
                int limit = Math.Min(3, _results.Count);
                for (int i = 0; i < limit; i++)
                {
                    if (string.Equals(_results[i].FullPath, prevPath, StringComparison.OrdinalIgnoreCase))
                    {
                        targetIdx = i;
                        break;
                    }
                }
            }
            Results.SelectedIndex = targetIdx;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void UpdateResultChrome()
    {
        bool any = _results.Count > 0;
        BodyGrid.Visibility = Divider.Visibility = Footer.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        ZoomPanel.Visibility = any && _results.Any(r => r.IsFileResult) ? Visibility.Visible : Visibility.Collapsed;
        if (any && Results.SelectedIndex < 0) Results.SelectedIndex = 0;

        bool wasPreview = PreviewColumn.Visibility == Visibility.Visible;
        bool hasPreview = CanShowPreviewForSelection();
        if (hasPreview != wasPreview)
            UpdateWindowGeometry(centerOnScreen: false);

        SchedulePreviewSync();
    }

    private void LoadIcons(IEnumerable<SearchResult> items)
    {
        double dipSize = ItemIconSize;
        int reqPx = CurrentIconPixels();
        bool wantThumb = dipSize >= 32;
        var ui = TaskScheduler.FromCurrentSynchronizationContext();

        foreach (var r in items)
        {
            if (string.IsNullOrEmpty(r.IconSource)) continue;
            if (TryApplyCachedIcon(r, reqPx)) continue;

            var item = r;
            bool useThumb = wantThumb && item.IsFileResult && !item.IsDirectory && ThumbnailExts.Contains(Path.GetExtension(item.IconSource));

            Task<ImageSource> task = useThumb
                ? Task.Run(() => ShellIcons.GetPreview(item.IconSource, reqPx) ?? ShellIcons.GetThumbnail(item.IconSource, reqPx))
                : ShellIcons.GetAsync(item.IconSource, reqPx);

            task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                    ApplyLoadedIcon(item, reqPx, t.Result);
            }, ui);
        }
    }

    // ---------- Preview & Window Geometry ----------
    private void Results_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_qlitePreview && Results.SelectedItem is SearchResult fr && (fr.FullPath ?? fr.RevealPath) is string fp
            && (File.Exists(fp) || Directory.Exists(fp)))
        {
            if (Nimbus.Shell.QliteBridge.IsOpen) Nimbus.Shell.QliteBridge.Preview(fp, toggle: false);
            else _qlitePreview = false;
        }
        if (_suppressSelection) return;
        bool wasPreview = PreviewColumn.Visibility == Visibility.Visible;
        bool hasPreview = CanShowPreviewForSelection();
        if (hasPreview != wasPreview)
            UpdateWindowGeometry(centerOnScreen: false);
        SchedulePreviewSync();
    }

    private void SchedulePreviewSync()
    {
        _previewDebounce.Stop();
        if (!CanShowPreviewForSelection())
        {
            if (_lastPreviewPath != null)
            {
                _lastPreviewPath = null;
                PreviewPane.Clear();
            }
            return;
        }
        if (Results.SelectedItem is SearchResult sel &&
            string.Equals(_lastPreviewPath, sel.FullPath, StringComparison.OrdinalIgnoreCase) &&
            PreviewColumn.Visibility == Visibility.Visible)
        {
            return;
        }
        _previewDebounce.Start();
    }

    private void SyncPreviewToSelection()
    {
        if (!CanShowPreviewForSelection() || Results.SelectedItem is not SearchResult sel)
        {
            if (_lastPreviewPath != null)
            {
                _lastPreviewPath = null;
                PreviewPane.Clear();
            }
            return;
        }
        if (string.Equals(_lastPreviewPath, sel.FullPath, StringComparison.OrdinalIgnoreCase) &&
            PreviewColumn.Visibility == Visibility.Visible)
        {
            return;
        }
        _lastPreviewPath = sel.FullPath;
        PreviewPane.ShowFile(sel.FullPath);
    }

    private bool CanShowPreviewForSelection()
    {
        if (BodyGrid.Visibility != Visibility.Visible || !SettingsStore.Current.LauncherShowPreview) return false;
        if (Results.SelectedItem is not SearchResult sel || string.IsNullOrWhiteSpace(sel.FullPath)) return false;
        return File.Exists(sel.FullPath) || Directory.Exists(sel.FullPath);
    }

    private void UpdateWindowGeometry(bool centerOnScreen)
    {
        var screen = _activeScreen ?? Forms.Screen.PrimaryScreen;
        double s = Win32.GetScaleForScreen(screen);
        var wa = screen.WorkingArea;
        double maxWidth = (wa.Width / s) * 0.92;

        bool showPreview = CanShowPreviewForSelection();
        PreviewColumn.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;

        double targetWidth = Math.Min(showPreview ? SplitBaseWidth : ListBaseWidth, maxWidth);
        if (showPreview)
            PreviewPane.Width = targetWidth < SplitBaseWidth ? Math.Max(280, Math.Min(380, targetWidth * 0.36)) : 380;

        bool widthChanged = Math.Abs(Width - targetWidth) > 0.5;
        if (widthChanged) Width = targetWidth;

        if (!centerOnScreen && widthChanged && IsVisible)
        {
            double waLeft = wa.Left / s;
            double waRight = wa.Right / s;
            double idealLeft = waLeft + (wa.Width / s - Width) / 2;
            Left = Math.Clamp(idealLeft, waLeft + 8, Math.Max(waLeft + 8, waRight - Width - 8));
        }
    }

    private void TogglePreview()
    {
        SettingsStore.Current.LauncherShowPreview = !SettingsStore.Current.LauncherShowPreview;
        SettingsStore.Save(raiseEvent: false);
        UpdatePreviewToggleButton();
        UpdateWindowGeometry(centerOnScreen: false);
        if (SettingsStore.Current.LauncherShowPreview) SyncPreviewToSelection();
        else
        {
            _lastPreviewPath = null;
            PreviewPane.Clear();
        }
    }

    private void UpdatePreviewToggleButton()
    {
        bool on = SettingsStore.Current.LauncherShowPreview;
        PreviewToggleBtn.SetResourceReference(BackgroundProperty, on ? "Brush.Accent" : "Brush.Field");
        PreviewToggleBtn.SetResourceReference(ForegroundProperty, on ? "Brush.AccentText" : "Brush.Text");
        PreviewToggleGlyph.SetResourceReference(ForegroundProperty, on ? "Brush.AccentText" : "Brush.Text");
    }

    // ---------- Zoom & List/Grid View ----------
    private void ApplyZoom(double rawZoom, bool persist, bool reloadIcons)
    {
        double zoom = Math.Clamp(Math.Round(rawZoom, 2), 0.0, 1.0);
        if (persist)
        {
            SettingsStore.Current.LauncherZoom = zoom;
            SettingsStore.Save(raiseEvent: false);
        }

        bool gridMode = zoom >= GridZoomThreshold;
        double iconSize;
        if (!gridMode)
        {
            iconSize = Math.Round(22 + (zoom / GridZoomThreshold) * (52 - 22));
        }
        else
        {
            iconSize = Math.Round(64 + ((zoom - GridZoomThreshold) / (1.0 - GridZoomThreshold)) * (150 - 64));
        }

        ItemIconSize = iconSize;
        TileWidth = iconSize + 26;
        ZoomLabel.Text = $"{Math.Round(80 + zoom * 200):0}%";

        if (gridMode != _isGridMode)
        {
            _isGridMode = gridMode;
            Results.ItemsPanel = (ItemsPanelTemplate)Resources[gridMode ? "GridItemsPanel" : "ListItemsPanel"];
            Results.ItemTemplate = (DataTemplate)Resources[gridMode ? "GridResultTemplate" : "ListResultTemplate"];
        }

        if (reloadIcons && _results.Count > 0)
            LoadIcons(_results.ToList());
    }

    private void AdjustZoom(double delta) => ApplyZoom(SettingsStore.Current.LauncherZoom + delta, persist: true, reloadIcons: true);

    private void ZoomOutBtn_Click(object sender, RoutedEventArgs e) => AdjustZoom(-0.1);
    private void ZoomInBtn_Click(object sender, RoutedEventArgs e) => AdjustZoom(0.1);
    private void PreviewToggleBtn_Click(object sender, RoutedEventArgs e) => TogglePreview();

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        AdjustZoom(e.Delta > 0 ? 0.1 : -0.1);
        e.Handled = true;
    }

    // ---------- Keyboard Navigation ----------
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;

        if (e.Key == Key.Escape)
        {
            if (Query.Text.Length > 0) Query.Clear();
            else HideLauncher();
            e.Handled = true;
            return;
        }

        if ((ctrl && !alt && e.Key == Key.P) || (alt && !ctrl && e.Key == Key.P))
        {
            TogglePreview();
            e.Handled = true;
            return;
        }

        if (ctrl && !alt)
        {
            if (e.Key is Key.OemPlus or Key.Add)
            {
                AdjustZoom(0.1);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.OemMinus or Key.Subtract)
            {
                AdjustZoom(-0.1);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.D0 or Key.NumPad0)
            {
                ApplyZoom(0.1, persist: true, reloadIcons: true);
                e.Handled = true;
                return;
            }
            if (shift && e.Key == Key.C)
            {
                CopySelectedPath();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.MediaPlayPause && PreviewPane.IsMediaActive)
        {
            PreviewPane.ToggleMediaPlayPause();
            e.Handled = true;
        }
    }

    private void Query_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                _pickedResult = true;
                Move(1);
                e.Handled = true;
                break;
            case Key.Up:
                _pickedResult = true;
                Move(-1);
                e.Handled = true;
                break;
            case Key.PageDown:
                Move(6);
                e.Handled = true;
                break;
            case Key.PageUp:
                Move(-6);
                e.Handled = true;
                break;
            case Key.Tab:
                Cycle((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
                e.Handled = true;
                break;
            case Key.Space when _pickedResult || (Keyboard.Modifiers & ModifierKeys.Shift) != 0:
            case Key.Y when (Keyboard.Modifiers & ModifierKeys.Control) != 0:
                // Quick Look on the selected file (Shift+Space or Ctrl+Y): plain Space still types into the search box.
                if (Results.SelectedItem is SearchResult ql && (ql.FullPath ?? ql.RevealPath) is string qp
                    && (File.Exists(qp) || Directory.Exists(qp)))
                {
                    _qlitePreview = true;
                    if (!Nimbus.Shell.QliteBridge.Preview(qp))
                        try { new Nimbus.Shell.QuickLookWindow(qp, new System.Windows.Interop.WindowInteropHelper(this).Handle).ShowPreview(); } catch { }
                    e.Handled = true;
                }
                break;
            case Key.Enter:
                bool reveal = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                ExecuteSelected(reveal);
                e.Handled = true;
                break;
        }
    }

    private void Move(int delta)
    {
        if (_results.Count == 0) return;
        int i = Math.Clamp(Results.SelectedIndex + delta, 0, _results.Count - 1);
        Results.SelectedIndex = i;
        Results.ScrollIntoView(Results.SelectedItem);
    }

    private void Cycle(int delta)
    {
        if (_results.Count == 0) return;
        Results.SelectedIndex = ((Results.SelectedIndex < 0 ? 0 : Results.SelectedIndex) + delta + _results.Count) % _results.Count;
        Results.ScrollIntoView(Results.SelectedItem);
    }

    // ---------- Mouse, Drag & Drop, Context Menu ----------
    private void Results_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _didDrag = false;
        var container = ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container != null)
        {
            _dragOrigin = e.GetPosition(Results);
            _dragItem = container.DataContext as SearchResult;
        }
        else
        {
            _dragItem = null;
        }
    }

    private void Results_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null || _didDrag) return;
        Point current = e.GetPosition(Results);
        if ((current - _dragOrigin).Length < 6) return;

        string path = _dragItem.FullPath ?? _dragItem.RevealPath;
        if (string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path))) return;

        _didDrag = true;
        _isDraggingOut = true;
        try
        {
            DragDrop.DoDragDrop(Results, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy);
        }
        catch { }
        finally
        {
            _isDraggingOut = false;
            _dragItem = null;
        }
    }

    private void Results_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_didDrag)
        {
            _didDrag = false;
            _dragItem = null;
            return;
        }
        _dragItem = null;
        var container = ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container?.DataContext is SearchResult r)
        {
            Results.SelectedItem = r;
            ExecuteSelected(reveal: false);
        }
    }

    private void Results_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var container = ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container?.DataContext is not SearchResult item) return;

        Results.SelectedItem = item;
        string path = item.FullPath ?? item.RevealPath;
        bool hasReveal = !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path));

        var menu = new ContextMenu();
        menu.Opened += (_, _) => _contextMenuOpen = true;
        menu.Closed += (_, _) => _contextMenuOpen = false;

        var openItem = new MenuItem { Header = "Open" };
        openItem.Click += (_, _) => ExecuteSelected(reveal: false);
        menu.Items.Add(openItem);

        var revealItem = new MenuItem { Header = "Show in File Explorer", IsEnabled = hasReveal };
        revealItem.Click += (_, _) => ExecuteSelected(reveal: true);
        menu.Items.Add(revealItem);

        if (item.App is AppEntry app)
        {
            string adminExe = Launch.AdminExe(app.ExePath, app.Aumid);
            var adminItem = new MenuItem { Header = Loc.T("Run as administrator"), IsEnabled = adminExe != null };
            adminItem.Click += (_, _) => { HideLauncher(); Query.Clear(); Launch.RunAsAdmin(adminExe); };
            menu.Items.Add(adminItem);

            var uninstallItem = new MenuItem { Header = Loc.T("Uninstall") + "…" };
            uninstallItem.Click += (_, _) => { HideLauncher(); Query.Clear(); AppUninstaller.Uninstall(app); };
            menu.Items.Add(uninstallItem);
        }

        var previewItem = new MenuItem { Header = "Toggle Preview", IsChecked = SettingsStore.Current.LauncherShowPreview };
        previewItem.Click += (_, _) => TogglePreview();
        menu.Items.Add(previewItem);

        menu.Items.Add(new Separator());

        var copyFileItem = new MenuItem { Header = "Copy file", IsEnabled = hasReveal };
        copyFileItem.Click += (_, _) =>
        {
            try { Clipboard.SetFileDropList(new StringCollection { path }); } catch { }
        };
        menu.Items.Add(copyFileItem);

        var copyPathItem = new MenuItem { Header = "Copy path", IsEnabled = !string.IsNullOrEmpty(path) };
        copyPathItem.Click += (_, _) =>
        {
            try { Clipboard.SetText(path); } catch { }
        };
        menu.Items.Add(copyPathItem);

        container.ContextMenu = menu;
        menu.PlacementTarget = container;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void CopySelectedPath()
    {
        if (Results.SelectedItem is not SearchResult r) return;
        string path = r.FullPath ?? r.RevealPath;
        if (string.IsNullOrEmpty(path)) return;
        try { Clipboard.SetText(path); } catch { }
    }

    private void ExecuteSelected(bool reveal)
    {
        if (Results.SelectedItem is not SearchResult r) return;
        HideLauncher();
        if (reveal && (r.RevealPath ?? r.FullPath) is { Length: > 0 } revealPath)
            Launch.RevealInExplorer(revealPath);
        else
            r.Execute?.Invoke();
        Query.Clear();
    }
}
