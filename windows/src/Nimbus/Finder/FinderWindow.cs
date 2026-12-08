using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;
using Nimbus.Themes;

namespace Nimbus.Finder;

/// <summary>One file, folder or drive in the Finder window.</summary>
internal sealed class FinderItem : INotifyPropertyChanged
{
    // Thumbnails are made on a few STA threads (the shell's thumbnail handlers want one), in the order the items were drawn: what is on screen first.
    private static readonly System.Collections.Concurrent.BlockingCollection<Action> ThumbQueue = new();
    private static int _thumbWorkers;

    private static void EnsureThumbWorkers()
    {
        if (Interlocked.Exchange(ref _thumbWorkers, 1) == 1) return;
        for (int i = 0; i < 3; i++)
        {
            var t = new Thread(() => { foreach (var job in ThumbQueue.GetConsumingEnumerable()) try { job(); } catch { } }) { IsBackground = true, Name = "Nimbus.Finder.Thumbs" + i };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }

    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDir { get; init; }
    public bool IsDrive { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string Kind { get; init; } = "";
    public string DateText { get; init; } = "";
    public string SizeText { get; init; } = "";
    /// <summary>Only for things in the Recycle Bin: where the item came from, and the bin's record of it (the $I file).</summary>
    public string OriginalPath { get; init; }
    public string MetaPath { get; init; }

    // Drives (in This PC): how full the drive is, as in Windows: a bar of the used part (red when nearly full) and "x free of y".
    public string UsageText { get; init; } = "";
    public double UsedFraction { get; init; }
    public double UsedWidthWide => 206 * Math.Clamp(UsedFraction, 0, 1);   // the bar in a drive's card
    public Visibility NonDriveVisibility => IsDrive ? Visibility.Collapsed : Visibility.Visible;
    public Brush UsedBrush => UsedFraction >= 0.9 ? RedBar : AccentBar;
    private static readonly Brush RedBar = Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)));
    private static readonly Brush AccentBar = Freeze(new SolidColorBrush(ThemeManager.Accent));
    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    // What shows in the icon slot: the file's own icon, the blue folder, or a drive.
    public Visibility FileIconVisibility => !IsDir && !IsDrive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FolderVisibility => IsDir && !IsDrive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DriveVisibility => IsDrive ? Visibility.Visible : Visibility.Collapsed;

    private ImageSource _icon;
    private bool _requested;

    /// <summary>The icon is asked for when the item is first drawn, so only what is on screen is loaded.</summary>
    public ImageSource Icon
    {
        get
        {
            if (!_requested && !IsDir && !IsDrive) { _requested = true; LoadIcon(); }
            return _icon;
        }
    }

    private void LoadIcon()
    {
        EnsureThumbWorkers();
        string path = Path;
        var ui = System.Windows.Application.Current.Dispatcher;
        ThumbQueue.Add(() =>
        {
            ImageSource img = null;
            // A picture of what is inside (photos, videos, PDFs, documents…) when Windows can make one, otherwise the file's icon.
            try { img = ShellIcons.GetPreview(path, 192); } catch { }
            if (img == null) try { img = ShellIcons.Get(path, 64); } catch { }
            if (img == null) return;
            if (img.CanFreeze && !img.IsFrozen) img.Freeze();
            ui.BeginInvoke(() => { _icon = img; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon))); });
        });
    }

    public event PropertyChangedEventHandler PropertyChanged;
}

/// <summary>
/// Finder: Nimbus's own file browser, styled after the Mac one and opened with Win+E in place of File Explorer (Settings → General).
/// A sidebar with Favorites and your drives, back and forward, icon and list views, a path bar at the bottom, search, Quick Look on
/// Space, and the usual file actions: open, rename, copy, paste, new folder, move to the Recycle Bin, drag and drop.
/// </summary>
internal sealed class FinderWindow : Window
{
    private static FinderWindow _instance;

    /// <summary>Opens Finder, or brings the open one to the front. <paramref name="path"/> is the folder to show (the last one by default).</summary>
    public static void ShowOrActivate(string path = null)
    {
        if (_instance == null) _instance = new FinderWindow(path);
        else if (!string.IsNullOrEmpty(path)) _instance.NavigateTo(path);
        if (!_instance.IsVisible) _instance.Show();
        if (_instance.WindowState == WindowState.Minimized)
        {
            // Out of the Dock with the genie; the animation brings the window to the front when it ends.
            Nimbus.WindowControls.WindowAnimator.Restore(_instance.Handle, activate: true);
            return;
        }
        Win32.ActivateWindow(_instance.Handle);
        _instance.Activate();
        _instance._list.Focus();
    }

    /// <summary>Opens a folder in Finder, or in File Explorer when Settings → General says Win+E is File Explorer's.</summary>
    public static void OpenFolder(string path)
    {
        if (SettingsStore.Current.FinderOnWinE) ShowOrActivate(path); else Launch.Open(path);
    }

    /// <summary>The Recycle Bin: Finder's own view of it, or Windows' when Finder is turned off.</summary>
    public static void OpenTrash()
    {
        if (SettingsStore.Current.FinderOnWinE) ShowOrActivate(TrashPath); else Launch.Open("shell:RecycleBinFolder");
    }

    /// <summary>What Finder's menus in the menu bar do. Runs on the window that is open (nothing when there is none).</summary>
    public static void Do(string command)
    {
        var f = _instance;
        if (f == null) return;
        switch (command)
        {
            case "newfolder": f.NewFolder(); break;
            case "open": f.OpenSelected(); break;
            case "info": f.GetInfo(); break;
            case "compress": f.CompressSelected(); break;
            case "close": f.Close(); break;
            case "copy": f.CopySelected(); break;
            case "copypath": f.CopyAsPath(); break;
            case "paste": f.Paste(); break;
            case "selectall": f._list.Focus(); f._list.SelectAll(); break;
            case "rename": f.RenameSelected(); break;
            case "trash": if (f.InTrash) f.DeleteNowSelected(); else f.TrashSelected(); break;
            case "find": f._search.Focus(); f._search.SelectAll(); break;
            case "quicklook": f.QuickLookSelected(); break;
            case "icons": f.SetViewMode(true); break;
            case "list": f.SetViewMode(false); break;
            case "hidden": f._showHidden = !f._showHidden; f.Reload(); break;
            case "refresh": f.Reload(); break;
            case "back": f.GoBack(); break;
            case "forward": f.GoForward(); break;
            case "up": f.GoUp(); break;
            case "sort:Name": case "sort:Modified": case "sort:Size": case "sort:Kind":
                string key = command.Substring(5);
                if (f._sortKey == key) f._sortAsc = !f._sortAsc; else { f._sortKey = key; f._sortAsc = true; }
                f.ApplySort(); f.UpdateHeader();
                break;
            case "trashbin": f.NavigateTo(TrashPath); break;
            case "thispc": f.NavigateTo(ThisPc); break;
            default:
                if (command.StartsWith("go:")) f.NavigateTo(command.Substring(3));
                break;
        }
    }

    /// <summary>A click on Finder's Dock icon: opens or shows it; when it is already the window in front, it goes into the Dock.</summary>
    public static void DockClick()
    {
        var f = _instance;
        if (f == null) _instance = f = new FinderWindow(null);
        if (!f.IsVisible) f.OpenWithGenie();
        else if (f.WindowState != WindowState.Minimized && (f.IsActive || Win32.GetForegroundWindow() == f.Handle))
            Nimbus.WindowControls.WindowAnimator.Minimize(f.Handle);
        else ShowOrActivate();
    }

    /// <summary>
    /// Opens the window out of its Dock icon: it is shown out of sight, photographed, and moved to its place as the genie ends.
    /// </summary>
    private void OpenWithGenie()
    {
        bool placed = !double.IsNaN(Left) && !double.IsNaN(Top) && Left > -10000;
        double l = Left, t = Top;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowActivated = false;
        Left = -20000; Top = 0;
        Show();
        var wait = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(120) };   // let it draw once
        wait.Tick += (_, _) =>
        {
            wait.Stop();
            var h = Handle;
            if (h == IntPtr.Zero || !IsVisible) return;
            Win32.GetWindowRect(h, out var wr);
            int tx, ty;
            if (placed) { double k = VisualTreeHelper.GetDpi(this).DpiScaleX; tx = (int)Math.Round(l * k); ty = (int)Math.Round(t * k); }
            else
            {
                var wa = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
                tx = wa.Left + (wa.Width - wr.Width) / 2; ty = wa.Top + (wa.Height - wr.Height) / 2;
            }
            Nimbus.WindowControls.WindowAnimator.Open(h, tx, ty, () =>
            {
                if (!IsVisible) return;
                Win32.SetWindowPos(h, IntPtr.Zero, tx, ty, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                ShowActivated = true;
                Win32.ActivateWindow(h);
                Activate();
                _list.Focus();
            });
        };
        wait.Start();
    }

    /// <summary>The Win+E behaviour: opens Finder, or hides it again when it is the window in front. A hidden Finder keeps its place.</summary>
    public static void Toggle()
    {
        if (_instance != null && _instance.IsVisible && _instance.IsActive && _instance.WindowState != WindowState.Minimized) _instance.Hide();
        else ShowOrActivate();
    }

    // ---------------------------------------------------------------- state
    private const string ThisPc = "";   // the "folder" that lists the drives
    /// <summary>The "folder" that lists the Recycle Bin (Finder's own view of it, in place of the one Windows shows).</summary>
    internal const string TrashPath = "::trash";

    private readonly ObservableCollection<FinderItem> _items = new();
    private ListCollectionView _view;
    private readonly ListBox _list = new();
    private readonly TextBox _search = new();
    private readonly StackPanel _sidebar = new();
    private readonly StackPanel _pathBar = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _countText = new() { FontSize = 11.5, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _titleText = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Grid _header = new() { Height = 26 };
    private readonly List<(Border Row, string Path, TextBlock Glyph)> _sidebarRows = new();
    private readonly List<string> _history = new();
    private int _at = -1;
    private string _path = ThisPc;
    private bool _icons = true, _showHidden;
    private string _sortKey = "Name";
    private bool _sortAsc = true;
    private Border _backBtn, _forwardBtn, _iconsBtn, _listBtn, _emptyBtn;
    private FileSystemWatcher _watcher;
    private readonly DispatcherTimer _reloadTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private int _loadId;
    private string _selectAfter;   // a folder just made or renamed: selected once the list has been read again
    private Point _dragStart;
    private readonly Border _mainSurface = new();
    private IntPtr _registered;   // the window's handle as given to WindowTracker
    private bool _maximized;
    private Rect _normalBounds;
    private readonly bool _lightsRight = SettingsStore.Current.WindowControlsPosition != "Left";
    private readonly bool _rightToLeft = Loc.Current == "he";

    private bool InTrash => _path == TrashPath;
    private bool IsVirtual => _path == ThisPc || _path == TrashPath;   // not a real folder: no new folders, no paste, no watching

    private static bool Dark => ThemeManager.IsDark;
    private IntPtr Handle => new WindowInteropHelper(this).Handle;
    private static Color Ink(double alpha) => Dark ? Color.FromArgb((byte)(alpha * 255), 255, 255, 255) : Color.FromArgb((byte)(alpha * 255), 0, 0, 0);
    private static Brush InkBrush(double alpha) => new SolidColorBrush(Ink(alpha));
    private static Brush TextBrush => new SolidColorBrush(Dark ? Color.FromRgb(0xF2, 0xF2, 0xF2) : Color.FromRgb(0x1D, 0x1D, 0x1F));

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int StrCmpLogicalW(string a, string b);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // ---------------------------------------------------------------- the window
    private FinderWindow(string path)
    {
        Title = "Finder";
        Width = 980;
        Height = 620;
        MinWidth = 640;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.Transparent;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = true;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(-1),
            UseAeroCaptionButtons = false, CornerRadius = new CornerRadius(0),
        });
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(FontFamilyProperty, "Font.UI");
        FontSize = 13;
        PearLogo.ApplyWindowIcon(this);

        var root = new Grid();
        int sidebarColumn = _rightToLeft ? 1 : 0;
        var sidebarWidth = new GridLength(204);
        var contentWidth = new GridLength(1, GridUnitType.Star);
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = _rightToLeft ? contentWidth : sidebarWidth });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = _rightToLeft ? sidebarWidth : contentWidth });

        var sidebarHost = new Border { Child = BuildSidebar() };
        Grid.SetColumn(sidebarHost, sidebarColumn);
        root.Children.Add(sidebarHost);

        // The empty strip above the sidebar moves the window too (the toolbar is not the only place to grab it).
        var sidebarTop = new Border { Height = 46, VerticalAlignment = VerticalAlignment.Top, Background = Brushes.Transparent };
        Grid.SetColumn(sidebarTop, sidebarColumn);
        root.Children.Add(sidebarTop);
        AttachDrag(sidebarTop);

        // The file area has a nearly solid surface of its own so it stays easy to read; the sidebar is left see-through, like Finder's.
        _mainSurface.Child = BuildMain();
        Grid.SetColumn(_mainSurface, 1 - sidebarColumn);
        root.Children.Add(_mainSurface);

        // The red, yellow and green buttons, over the top of the window on whichever side Settings → General says.
        var lights = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        GlassChrome.AddCaptionButtons(lights, this, ToggleMaximize);
        Grid.SetColumnSpan(lights, 2);
        root.Children.Add(lights);
        Content = root;

        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_items);
        _view.Filter = Matches;
        ApplySort();
        _list.ItemsSource = _view;

        // Finder counts as an app: it shows as running on the Dock's File Explorer icon, in Alt+Tab and in Mission Control, so it can be
        // found again after switching to another app.
        string explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        SourceInitialized += (_, _) => { ApplyLook(); _registered = Handle; WindowTracker.Instance.RegisterOwnWindow(_registered, explorer); };
        Loaded += (_, _) => _list.Focus();
        PreviewKeyDown += OnKey;
        Activated += (_, _) => WindowTracker.Instance.NotifyOwnActivated(Handle);   // the menu bar follows: "Finder" and its menus
        // The first Activated comes before the window has registered itself (see SourceInitialized): say it again once it is drawn.
        ContentRendered += (_, _) => { if (IsActive) WindowTracker.Instance.NotifyOwnActivated(Handle); };
        // Windows' own maximize (dragging the window to the top edge, or a snap) draws it under the menu bar, with the toolbar and the
        // buttons out of reach: Finder zooms itself into the usable part of the screen instead, which is what the green button does.
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Maximized) return;
            WindowState = WindowState.Normal;
            if (!_maximized) ToggleMaximize();
        };
        // The toolbar must never end up above the usable area, under the menu bar.
        LocationChanged += (_, _) =>
        {
            if (_maximized || _clampingTop || WindowState != WindowState.Normal || Handle == IntPtr.Zero) return;
            double top = System.Windows.Forms.Screen.FromHandle(Handle).WorkingArea.Top / Win32.GetScaleForWindow(Handle);
            if (Top >= top) return;
            _clampingTop = true;
            Top = top;
            _clampingTop = false;
        };
        _reloadTimer.Tick += (_, _) => { _reloadTimer.Stop(); Reload(); };
        Closed += (_, _) =>
        {
            WindowTracker.Instance.UnregisterOwnWindow(_registered);   // the handle is gone by now: the one noted when the window was made
            ThemeManager.ThemeChanged -= OnLookChanged;
            SettingsStore.Changed -= OnLookChanged;
            _reloadTimer.Stop();
            StopWatching();
            _instance = null;
        };
        ThemeManager.ThemeChanged += OnLookChanged;
        SettingsStore.Changed += OnLookChanged;

        SetViewMode(true);
        NavigateTo(string.IsNullOrEmpty(path) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : path);
    }

    private bool _clampingTop;

    /// <summary>Lets the window be dragged by the empty parts of <paramref name="area"/>; a double-click zooms it. A zoomed window is first
    /// given back its old size, under the pointer, so dragging it works as it does everywhere else.</summary>
    private void AttachDrag(FrameworkElement area)
    {
        area.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed || e.OriginalSource is not DependencyObject src || IsInteractiveForDrag(src)) return;
            if (e.ClickCount == 2) { ToggleMaximize(); return; }
            if (_maximized)
            {
                var pos = e.GetPosition(this);
                double fx = ActualWidth > 0 ? pos.X / ActualWidth : 0.5;
                var screen = PointToScreen(pos);
                double s = Win32.GetScaleForWindow(Handle);
                _maximized = false;
                Width = _normalBounds.Width; Height = _normalBounds.Height;
                Left = screen.X / s - fx * Width;
                Top = screen.Y / s - Math.Min(pos.Y, 24);
            }
            try { DragMove(); } catch { }
        };
    }

    private static bool IsInteractiveForDrag(DependencyObject d)
    {
        while (d != null)
        {
            if (d is ListBoxItem || d is System.Windows.Controls.Primitives.ButtonBase || d is TextBox || (d is FrameworkElement fe && fe.Tag as string == "nodrag")) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private void ToggleMaximize()
    {
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        if (!_maximized)
        {
            _normalBounds = new Rect(Left, Top, Width, Height);
            var wa = System.Windows.Forms.Screen.FromHandle(Handle).WorkingArea;
            double s = Win32.GetScaleForWindow(Handle);
            Left = wa.Left / s; Top = wa.Top / s; Width = wa.Width / s; Height = wa.Height / s;
            _maximized = true;
        }
        else
        {
            Left = _normalBounds.Left; Top = _normalBounds.Top; Width = _normalBounds.Width; Height = _normalBounds.Height;
            _maximized = false;
        }
    }

    // ---------------------------------------------------------------- the sidebar
    private UIElement BuildSidebar()
    {
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _sidebar, Margin = new Thickness(0, 46, 0, 0) };
        if (_rightToLeft) scroll.FlowDirection = FlowDirection.RightToLeft;
        BuildSidebarRows();
        return scroll;
    }

    private void BuildSidebarRows()
    {
        _sidebar.Children.Clear();
        _sidebarRows.Clear();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Known(Environment.SpecialFolder f, string fallback) { var p = Environment.GetFolderPath(f); return string.IsNullOrEmpty(p) ? Path.Combine(home, fallback) : p; }

        Section("Favorites");
        Row(Path.GetFileName(home.TrimEnd('\\')), home, "");
        Row("Desktop", Known(Environment.SpecialFolder.DesktopDirectory, "Desktop"), "");
        Row("Documents", Known(Environment.SpecialFolder.MyDocuments, "Documents"), "");
        Row("Downloads", Path.Combine(home, "Downloads"), "");
        Row("Pictures", Known(Environment.SpecialFolder.MyPictures, "Pictures"), "");
        Row("Music", Known(Environment.SpecialFolder.MyMusic, "Music"), "");
        Row("Videos", Known(Environment.SpecialFolder.MyVideos, "Videos"), "");

        string cloud = Environment.GetEnvironmentVariable("OneDrive") ?? Environment.GetEnvironmentVariable("OneDriveConsumer");
        if (!string.IsNullOrEmpty(cloud) && Directory.Exists(cloud))
        {
            Section("Cloud");
            Row("OneDrive", cloud, "");
        }

        Section("Locations");
        Row("This PC", ThisPc, "");
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady) continue;
                Row(DriveName(d), d.RootDirectory.FullName, d.DriveType == DriveType.Removable ? "" : "");
            }
        }
        catch { }
        Row("Recycle Bin", TrashPath, "");
        UpdateSidebarSelection();
    }

    private void Section(string title)
    {
        var t = new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.5, Margin = new Thickness(18, _sidebar.Children.Count == 0 ? 6 : 16, 8, 4) };
        _sidebar.Children.Add(t);
    }

    private void Row(string label, string path, string glyph, Action click = null)
    {
        var icon = new TextBlock { Text = glyph, FontSize = 15, Width = 22, FlowDirection = FlowDirection.LeftToRight, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(ThemeManager.Accent) };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var text = new TextBlock { Text = label, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(icon);
        line.Children.Add(text);
        var row = new Border { Child = line, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(8, 1, 8, 1), Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = "nodrag" };
        row.MouseEnter += (_, _) => { if (!IsCurrent(path)) row.Background = InkBrush(0.07); };
        row.MouseLeave += (_, _) => { if (!IsCurrent(path)) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonUp += (_, _) => { if (click != null) click(); else NavigateTo(path); };
        if (path == TrashPath)
        {
            row.AllowDrop = true;
            row.DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Move : DragDropEffects.None; e.Handled = true; };
            row.Drop += async (_, e) =>
            {
                if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
                await FileOps.RecycleAsync(files);
                Reload();
            };
        }
        _sidebar.Children.Add(row);
        if (path != null) _sidebarRows.Add((row, path, icon));
    }

    private bool IsCurrent(string path) => path != null && string.Equals(path.TrimEnd('\\'), _path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private void UpdateSidebarSelection()
    {
        foreach (var (row, path, _) in _sidebarRows)
            row.Background = IsCurrent(path) ? InkBrush(0.13) : Brushes.Transparent;
    }

    private static string DriveName(DriveInfo d)
    {
        string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? (d.DriveType == DriveType.Removable ? Loc.T("Removable Disk") : Loc.T("Local Disk")) : d.VolumeLabel;
        return label + " (" + d.Name.TrimEnd('\\') + ")";
    }

    // ---------------------------------------------------------------- the main area
    private UIElement BuildMain()
    {
        var main = new Grid();
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });

        var top = BuildToolbar();
        Grid.SetRow(top, 0);
        main.Children.Add(top);

        BuildHeader();
        Grid.SetRow(_header, 1);
        main.Children.Add(_header);

        ConfigureList();
        Grid.SetRow(_list, 2);
        main.Children.Add(_list);

        var bottom = new Grid { Margin = new Thickness(12, 0, 12, 0) };
        if (_rightToLeft) bottom.FlowDirection = FlowDirection.RightToLeft;
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pathScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _pathBar, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(pathScroll, 0);
        Grid.SetColumn(_countText, 1);
        bottom.Children.Add(pathScroll);
        bottom.Children.Add(_countText);
        Grid.SetRow(bottom, 3);
        main.Children.Add(bottom);
        return main;
    }

    private UIElement BuildToolbar()
    {
        var top = new Grid { Background = Brushes.Transparent };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // back, forward
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });   // title
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // view, sort
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });   // search
        // Only reserve space in the toolbar when the caption buttons sit over the file area.
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_lightsRight && !_rightToLeft ? 92 : 8) });

        var nav = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(_rightToLeft && !_lightsRight ? 92 : 12, 0, 6, 0) };
        _backBtn = ToolButton("", "Back (Alt+Left)", GoBack);
        _forwardBtn = ToolButton("", "Forward (Alt+Right)", GoForward);
        nav.Children.Add(_backBtn);
        nav.Children.Add(_forwardBtn);
        Grid.SetColumn(nav, 0);

        Grid.SetColumn(_titleText, 1);
        _titleText.Margin = new Thickness(6, 0, 6, 0);

        var views = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _iconsBtn = ToolButton("", "as Icons (Ctrl+1)", () => SetViewMode(true));
        _listBtn = ToolButton("", "as List (Ctrl+2)", () => SetViewMode(false));
        var sortBtn = ToolButton("", "Sort By", null);
        sortBtn.MouseLeftButtonUp += (_, _) => ShowMenu(sortBtn, BuildSortMenu());
        var emptyText = new TextBlock { Text = Loc.T("Empty"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        _emptyBtn = new Border
        {
            Child = emptyText, Height = 26, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(6), Background = InkBrush(0.09), Margin = new Thickness(0, 0, 8, 0),
            Cursor = Cursors.Hand, Tag = "nodrag", Visibility = Visibility.Collapsed, ToolTip = "Empty Recycle Bin",
        };
        _emptyBtn.MouseLeftButtonUp += (_, _) => EmptyBin();
        views.Children.Add(_emptyBtn);
        views.Children.Add(_iconsBtn);
        views.Children.Add(_listBtn);
        views.Children.Add(sortBtn);
        Grid.SetColumn(views, 2);

        _search.Height = 26;
        _search.VerticalContentAlignment = VerticalAlignment.Center;
        var searchInset = new Thickness(8, 0, 8, 0);
        _search.Padding = searchInset;
        _search.BorderThickness = new Thickness(0);
        _search.Background = Brushes.Transparent;
        _search.ToolTip = "Search (Ctrl+F)";
        _search.TextChanged += (_, _) => { _view?.Refresh(); UpdateCount(); };
        var placeholder = new TextBlock { Text = "Search", FontSize = 12, Opacity = 0.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = searchInset };
        _search.TextChanged += (_, _) => placeholder.Visibility = string.IsNullOrEmpty(_search.Text) ? Visibility.Visible : Visibility.Collapsed;
        var searchGrid = new Grid();
        if (_rightToLeft) searchGrid.FlowDirection = FlowDirection.RightToLeft;
        searchGrid.Children.Add(_search);
        searchGrid.Children.Add(placeholder);
        var searchBox = new Border { CornerRadius = new CornerRadius(6), Background = InkBrush(0.09), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Child = searchGrid, Tag = "search" };
        Grid.SetColumn(searchBox, 3);

        top.Children.Add(nav); top.Children.Add(_titleText); top.Children.Add(views); top.Children.Add(searchBox);
        AttachDrag(top);
        return top;
    }

    private Border ToolButton(string glyph, string tip, Action click)
    {
        var icon = new TextBlock { Text = glyph, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        var b = new Border { Width = 30, Height = 28, CornerRadius = new CornerRadius(6), Child = icon, ToolTip = tip, Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = "nodrag", Margin = new Thickness(0, 0, 2, 0) };
        b.MouseEnter += (_, _) => { if (b.Opacity > 0.5) b.Background = InkBrush(0.12); };
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        if (click != null) b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    private void BuildHeader()
    {
        _header.Visibility = Visibility.Collapsed;
        _header.Margin = new Thickness(12, 0, 22, 0);
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        string[] keys = { "Name", "Modified", "Size", "Kind" };
        string[] labels = { "Name", "Date Modified", "Size", "Kind" };
        for (int i = 0; i < 4; i++)
        {
            string key = keys[i];
            var t = new TextBlock { Text = labels[i], FontSize = 11.5, FontWeight = FontWeights.SemiBold, Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(i == 0 ? 30 : 0, 0, 0, 0), HorizontalAlignment = i == 2 ? HorizontalAlignment.Right : HorizontalAlignment.Left, Tag = "hdr" };
            if (i == 2) t.Margin = new Thickness(0, 0, 14, 0);
            var cell = new Border { Child = t, Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = "nodrag" };
            cell.MouseLeftButtonUp += (_, _) => { if (_sortKey == key) _sortAsc = !_sortAsc; else { _sortKey = key; _sortAsc = true; } ApplySort(); UpdateHeader(); };
            Grid.SetColumn(cell, i);
            _header.Children.Add(cell);
        }
        UpdateHeader();
    }

    private void UpdateHeader()
    {
        string[] keys = { "Name", "Modified", "Size", "Kind" };
        string[] labels = { "Name", InTrash ? "Date Deleted" : "Date Modified", "Size", "Kind" };
        for (int i = 0; i < _header.Children.Count; i++)
        {
            var t = (TextBlock)((Border)_header.Children[i]).Child;
            t.Text = Loc.T(labels[i]) + (keys[i] == _sortKey ? (_sortAsc ? "  ▲" : "  ▼") : "");
        }
    }

    // ---------------------------------------------------------------- the list (icons or rows)
    private const string Xmlns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    /// <summary>The blue folder: two shapes, a back with a tab and a lighter front, drawn at any size.</summary>
    private static string FolderArt(int size) =>
        $"<Viewbox Width='{size}' Height='{(int)Math.Round(size * 0.82)}' Visibility='{{Binding FolderVisibility}}' HorizontalAlignment='Center' VerticalAlignment='Center'><Canvas Width='64' Height='52'>" +
        "<Path Data='M4,2 H22 L29,9 H60 A4,4 0 0 1 64,13 V46 A4,4 0 0 1 60,50 H4 A4,4 0 0 1 0,46 V6 A4,4 0 0 1 4,2 Z' Fill='#3B93DC'/>" +
        "<Path Data='M0,17 A4,4 0 0 1 4,13 H60 A4,4 0 0 1 64,17 V46 A4,4 0 0 1 60,50 H4 A4,4 0 0 1 0,46 Z'><Path.Fill><LinearGradientBrush StartPoint='0,0' EndPoint='0,1'><GradientStop Color='#7CCBFF' Offset='0'/><GradientStop Color='#43A6F5' Offset='1'/></LinearGradientBrush></Path.Fill></Path>" +
        "</Canvas></Viewbox>";

    private static string Slot(int size, int glyph) =>
        $"<Grid Width='{size + 8}' Height='{size + 8}' FlowDirection='LeftToRight'>" +
        $"<Image Source='{{Binding Icon}}' Width='{size}' Height='{size}' Stretch='Uniform' Visibility='{{Binding FileIconVisibility}}' RenderOptions.BitmapScalingMode='HighQuality'/>" +
        FolderArt(size) +
        $"<TextBlock Text='&#xEDA2;' FontFamily='{{DynamicResource Font.Icons}}' FontSize='{glyph}' Foreground='{{DynamicResource Brush.Accent}}' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='{{Binding DriveVisibility}}'/>" +
        "</Grid>";

    private static DataTemplate IconTemplate() => (DataTemplate)XamlReader.Parse(
        $"<DataTemplate {Xmlns}><Grid Margin='4,4,4,2' Background='Transparent' ToolTip='{{Binding Name}}'>" +
        // Files and folders: the icon with its name under it.
        "<StackPanel Width='98' Visibility='{Binding NonDriveVisibility}'>" +
        Slot(56, 44).Replace("<Grid ", "<Grid HorizontalAlignment='Center' ") +
        "<TextBlock Text='{Binding Name}' TextAlignment='Center' TextWrapping='Wrap' TextTrimming='CharacterEllipsis' MaxHeight='34' FontSize='12' Margin='2,4,2,2'/>" +
        "</StackPanel>" +
        // A drive (in This PC): a wide card, as in Windows, that is just its name, a bar of how full it is, and "x free of y".
        "<Border Width='236' Padding='14,10,14,12' CornerRadius='9' Background='#14808080' Visibility='{Binding DriveVisibility}'><StackPanel>" +
        "<TextBlock Text='{Binding Name}' FontSize='13' FontWeight='SemiBold' TextTrimming='CharacterEllipsis'/>" +
        "<Grid Height='9' Margin='0,9,0,8' FlowDirection='LeftToRight'><Border CornerRadius='4.5' Background='#33808080'/>" +
        "<Border CornerRadius='4.5' HorizontalAlignment='Left' Width='{Binding UsedWidthWide}' Background='{Binding UsedBrush}'/></Grid>" +
        "<TextBlock Text='{Binding UsageText}' FontSize='11.5' Opacity='0.65'/>" +
        "</StackPanel></Border>" +
        "</Grid></DataTemplate>");

    private static DataTemplate RowTemplate() => (DataTemplate)XamlReader.Parse(
        $"<DataTemplate {Xmlns}><Grid Height='28' Background='Transparent'>" +
        "<Grid.ColumnDefinitions><ColumnDefinition Width='*'/><ColumnDefinition Width='168'/><ColumnDefinition Width='84'/><ColumnDefinition Width='150'/></Grid.ColumnDefinitions>" +
        "<Grid Margin='4,0,0,0'><Grid.ColumnDefinitions><ColumnDefinition Width='Auto'/><ColumnDefinition Width='*'/></Grid.ColumnDefinitions>" +
        Slot(18, 16) +
        "<TextBlock Grid.Column='1' Text='{Binding Name}' Margin='6,0,8,0' VerticalAlignment='Center' TextTrimming='CharacterEllipsis'/></Grid>" +
        "<TextBlock Grid.Column='1' Text='{Binding DateText}' Opacity='0.65' FontSize='12' VerticalAlignment='Center' TextTrimming='CharacterEllipsis'/>" +
        "<TextBlock Grid.Column='2' Text='{Binding SizeText}' Opacity='0.65' FontSize='12' VerticalAlignment='Center' HorizontalAlignment='Right' Margin='0,0,14,0'/>" +
        "<TextBlock Grid.Column='3' Text='{Binding Kind}' Opacity='0.65' FontSize='12' VerticalAlignment='Center' TextTrimming='CharacterEllipsis'/>" +
        "</Grid></DataTemplate>");

    private void ConfigureList()
    {
        _list.SetResourceReference(ForegroundProperty, "Brush.Text");
        _list.Background = Brushes.Transparent;
        _list.BorderThickness = new Thickness(0);
        _list.SelectionMode = SelectionMode.Extended;
        _list.AllowDrop = true;
        _list.Margin = new Thickness(6, 0, 6, 0);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.ItemContainerStyle = (Style)XamlReader.Parse(
            $"<Style {Xmlns} TargetType='ListBoxItem'>" +
            "<Setter Property='Padding' Value='0'/><Setter Property='Margin' Value='0'/><Setter Property='HorizontalContentAlignment' Value='Stretch'/>" +
            "<Setter Property='Foreground' Value='{DynamicResource Brush.Text}'/><Setter Property='FocusVisualStyle' Value='{x:Null}'/>" +
            "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ListBoxItem'>" +
            "<Border x:Name='Bd' CornerRadius='7' Background='Transparent'><ContentPresenter/></Border>" +
            "<ControlTemplate.Triggers>" +
            "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='#14808080'/></Trigger>" +
            "<Trigger Property='IsSelected' Value='True'><Setter TargetName='Bd' Property='Background' Value='#800A84FF'/></Trigger>" +
            "</ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>");

        _list.PreviewMouseLeftButtonDown += (_, e) => _dragStart = e.GetPosition(null);
        _list.PreviewMouseMove += OnListMouseMove;
        _list.MouseDoubleClick += (_, e) =>
        {
            if (ItemFrom(e.OriginalSource) is FinderItem it) { OpenItem(it); e.Handled = true; }
        };
        _list.PreviewMouseRightButtonDown += (_, e) =>
        {
            // Right-click on an item selects it first (unless it is already part of the selection), as in Finder.
            if (ContainerFrom(e.OriginalSource) is ListBoxItem c && !c.IsSelected) { _list.SelectedItems.Clear(); c.IsSelected = true; }
            else if (ContainerFrom(e.OriginalSource) == null) _list.SelectedItems.Clear();
        };
        _list.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            _list.ContextMenu = BuildContextMenu();
            _list.ContextMenu.PlacementTarget = _list;
            _list.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _list.ContextMenu.IsOpen = true;
        };
        _list.DragOver += (_, e) =>
        {
            e.Effects = !IsVirtual && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? ((e.KeyStates & DragDropKeyStates.ShiftKey) != 0 ? DragDropEffects.Move : DragDropEffects.Copy) : DragDropEffects.None;
            e.Handled = true;
        };
        _list.Drop += async (_, e) =>
        {
            if (IsVirtual || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
            string target = _path;
            if (files.All(f => string.Equals(Path.GetDirectoryName(f), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return;   // dropped back where it came from
            if ((e.KeyStates & DragDropKeyStates.ShiftKey) != 0) await FileOps.MoveAsync(files, target); else await FileOps.CopyAsync(files, target);
            Reload();
        };
    }

    private void SetViewMode(bool icons)
    {
        _icons = icons;
        _list.FlowDirection = _rightToLeft && icons ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _list.ItemTemplate = icons ? IconTemplate() : RowTemplate();
        _list.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(icons ? typeof(WrapPanel) : typeof(VirtualizingStackPanel)));
        _header.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
        if (_iconsBtn != null) _iconsBtn.Background = icons ? InkBrush(0.16) : Brushes.Transparent;
        if (_listBtn != null) _listBtn.Background = icons ? Brushes.Transparent : InkBrush(0.16);
        if (_iconsBtn != null) { _iconsBtn.Tag = "nodrag"; }
    }

    private static DependencyObject Ancestor<T>(object o) where T : DependencyObject
    {
        var d = o as DependencyObject;
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d;
    }
    private static ListBoxItem ContainerFrom(object source) => Ancestor<ListBoxItem>(source) as ListBoxItem;
    private static FinderItem ItemFrom(object source) => ContainerFrom(source)?.DataContext as FinderItem;

    private IEnumerable<FinderItem> Selected => _list.SelectedItems.Cast<FinderItem>().ToList();

    // ---------------------------------------------------------------- showing a folder
    private void NavigateTo(string path, bool remember = true)
    {
        if (path == null) return;
        if (path != ThisPc && path != TrashPath && !Directory.Exists(path))
        {
            // A file: open it; anything else that is not there: say so quietly and stay.
            if (File.Exists(path)) Launch.Open(path);
            return;
        }
        if (remember)
        {
            if (_at < _history.Count - 1) _history.RemoveRange(_at + 1, _history.Count - _at - 1);
            if (_history.Count == 0 || !string.Equals(_history[^1], path, StringComparison.OrdinalIgnoreCase)) _history.Add(path);
            _at = _history.Count - 1;
        }
        _path = path;
        _search.Text = "";
        Watch(path);
        Reload();
        string name = path == ThisPc ? "This PC" : path == TrashPath ? "Recycle Bin" : (Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path.TrimEnd('\\'));
        _titleText.Text = Loc.T(name);
        Title = name;
        UpdateSidebarSelection();
        BuildPathBar();
        UpdateNavButtons();
        if (_emptyBtn != null) _emptyBtn.Visibility = InTrash ? Visibility.Visible : Visibility.Collapsed;
        UpdateHeader();
    }

    private void GoBack() { if (_at > 0) { _at--; NavigateTo(_history[_at], false); } }
    private void GoForward() { if (_at < _history.Count - 1) { _at++; NavigateTo(_history[_at], false); } }
    private void GoUp()
    {
        if (IsVirtual) return;
        var parent = Directory.GetParent(_path.TrimEnd('\\'));
        NavigateTo(parent?.FullName ?? ThisPc);
    }

    private void UpdateNavButtons()
    {
        if (_backBtn != null) _backBtn.Opacity = _at > 0 ? 1 : 0.35;
        if (_forwardBtn != null) _forwardBtn.Opacity = _at < _history.Count - 1 ? 1 : 0.35;
    }

    /// <summary>Reads the folder on a worker thread and shows it; the selection is kept for the items that are still there.</summary>
    private async void Reload()
    {
        int id = ++_loadId;
        string path = _path;
        bool hidden = _showHidden;
        var keep = new HashSet<string>(Selected.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
        List<FinderItem> list;
        try { list = await Task.Run(() => Read(path, hidden)); }
        catch { list = new List<FinderItem>(); }
        if (id != _loadId || _instance != this) return;   // another folder was asked for meanwhile

        _items.Clear();
        foreach (var it in list) _items.Add(it);
        // A very big folder is only practical as rows: the icon view draws every item.
        if (_icons && list.Count > 2500) SetViewMode(false);
        if (_selectAfter != null)
        {
            var made = _items.FirstOrDefault(i => string.Equals(i.Path, _selectAfter, StringComparison.OrdinalIgnoreCase));
            _selectAfter = null;
            if (made != null) { _list.SelectedItems.Clear(); _list.SelectedItems.Add(made); _list.ScrollIntoView(made); }
        }
        else if (keep.Count > 0)
            foreach (var it in _items) if (keep.Contains(it.Path)) _list.SelectedItems.Add(it);
        UpdateCount();
    }

    private static List<FinderItem> Read(string dir, bool hidden)
    {
        var result = new List<FinderItem>();
        var culture = CultureInfo.CurrentCulture;
        if (dir == TrashPath) return ReadTrash();
        if (dir == ThisPc)
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    long total = d.TotalSize, free = d.AvailableFreeSpace;
                    string usage = Loc.F("{0} free of {1}", DriveBytes(free), DriveBytes(total));
                    result.Add(new FinderItem
                    {
                        Name = DriveName(d), Path = d.RootDirectory.FullName, IsDir = true, IsDrive = true, Kind = Loc.T("Drive"),
                        Size = total, SizeText = DriveBytes(total), UsageText = usage, DateText = usage,   // in the list view the usage fills the date column
                        UsedFraction = total > 0 ? (double)(total - free) / total : 0,
                    });
                }
                catch { }
            }
            return result;
        }
        foreach (var fi in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            try
            {
                var a = fi.Attributes;
                // Like Finder, files whose name starts with a dot are hidden too (the Hidden attribute alone misses them on Windows).
                if (!hidden && ((a & (FileAttributes.Hidden | FileAttributes.System)) != 0 || fi.Name.StartsWith('.'))) continue;
                bool isDir = (a & FileAttributes.Directory) != 0;
                long size = isDir ? 0 : ((FileInfo)fi).Length;
                string ext = isDir ? "" : fi.Extension;
                result.Add(new FinderItem
                {
                    Name = fi.Name, Path = fi.FullName, IsDir = isDir, Size = size, Modified = fi.LastWriteTime,
                    Kind = isDir ? Loc.T("Folder") : (string.IsNullOrEmpty(ext) ? Loc.T("Document") : Loc.F("{0} File", ext.TrimStart('.').ToUpperInvariant())),
                    DateText = fi.LastWriteTime.ToString("g", culture),
                    SizeText = isDir ? "--" : Bytes(size),
                });
            }
            catch { }
        }
        return result;
    }

    /// <summary>
    /// What is in the Recycle Bin, read from the bin itself: for each deleted item Windows keeps the item ($R…) and a small record ($I…)
    /// with where it came from, its size and when it was deleted. Only the current user's part of each drive's bin is looked at.
    /// </summary>
    private static List<FinderItem> ReadTrash()
    {
        var result = new List<FinderItem>();
        string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        if (sid == null) return result;
        var culture = CultureInfo.CurrentCulture;
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.Network) continue;
                string dir = Path.Combine(d.RootDirectory.FullName, "$Recycle.Bin", sid);
                if (!Directory.Exists(dir)) continue;
                foreach (var meta in Directory.EnumerateFiles(dir, "$I*"))
                {
                    try
                    {
                        byte[] b = File.ReadAllBytes(meta);
                        if (b.Length < 28) continue;
                        long version = BitConverter.ToInt64(b, 0), size = BitConverter.ToInt64(b, 8), stamp = BitConverter.ToInt64(b, 16);
                        // Version 2 (Windows 10 and later) stores the length of the path, version 1 a fixed 520 bytes.
                        string original = version >= 2
                            ? System.Text.Encoding.Unicode.GetString(b, 28, Math.Max(0, Math.Min(BitConverter.ToInt32(b, 24) * 2, b.Length - 28))).TrimEnd('\0')
                            : System.Text.Encoding.Unicode.GetString(b, 24, b.Length - 24).TrimEnd('\0');
                        string rPath = Path.Combine(dir, "$R" + Path.GetFileName(meta).Substring(2));
                        bool isDir = Directory.Exists(rPath);
                        if (!isDir && !File.Exists(rPath)) continue;   // the record of something already gone
                        string name = Path.GetFileName(original.TrimEnd('\\'));
                        if (string.IsNullOrEmpty(name)) name = Path.GetFileName(rPath);
                        DateTime deleted = stamp > 0 ? DateTime.FromFileTime(stamp) : File.GetLastWriteTime(meta);
                        string ext = isDir ? "" : Path.GetExtension(name);
                        result.Add(new FinderItem
                        {
                            Name = name, Path = rPath, IsDir = isDir, Size = size, Modified = deleted, OriginalPath = original, MetaPath = meta,
                            Kind = isDir ? Loc.T("Folder") : (string.IsNullOrEmpty(ext) ? Loc.T("Document") : Loc.F("{0} File", ext.TrimStart('.').ToUpperInvariant())),
                            DateText = deleted.ToString("g", culture), SizeText = isDir ? "--" : Bytes(size),
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }
        return result;
    }

    /// <summary>Drive sizes the way Windows writes them (1 GB = 1024 MB), so they match what This PC shows there.</summary>
    private static string DriveBytes(long b)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double v = b; int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{b} bytes" : (v >= 100 ? $"{v:0}" : $"{v:0.#}") + " " + units[u];   // no break between the number and its unit
    }

    private static string Bytes(long b)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double v = b; int u = 0;
        while (v >= 1000 && u < units.Length - 1) { v /= 1000; u++; }
        return u == 0 ? $"{b} bytes" : $"{v:0.#} {units[u]}";
    }

    private bool Matches(object o)
    {
        string q = _search.Text?.Trim();
        return string.IsNullOrEmpty(q) || ((FinderItem)o).Name.Contains(q, StringComparison.CurrentCultureIgnoreCase);
    }

    private void UpdateCount()
    {
        int shown = _view?.Count ?? 0;
        _countText.Text = shown == 1 ? Loc.T("1 item") : Loc.F("{0} items", shown);
    }

    // ---------------------------------------------------------------- sorting
    private sealed class ItemComparer : System.Collections.IComparer
    {
        public string Key = "Name";
        public bool Asc = true;
        public int Compare(object a, object b)
        {
            var x = (FinderItem)a; var y = (FinderItem)b;
            if (x.IsDrive && y.IsDrive) return string.Compare(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);   // drives in letter order: C: then D:
            if (x.IsDir != y.IsDir) return x.IsDir ? -1 : 1;   // folders first
            int r = Key switch
            {
                "Modified" => x.Modified.CompareTo(y.Modified),
                "Size" => x.Size.CompareTo(y.Size),
                "Kind" => string.Compare(x.Kind, y.Kind, StringComparison.CurrentCultureIgnoreCase),
                _ => StrCmpLogicalW(x.Name, y.Name),
            };
            if (r == 0) r = StrCmpLogicalW(x.Name, y.Name);
            return Asc ? r : -r;
        }
    }

    private void ApplySort() { if (_view != null) _view.CustomSort = new ItemComparer { Key = _sortKey, Asc = _sortAsc }; }

    // ---------------------------------------------------------------- watching the folder
    private void Watch(string path)
    {
        StopWatching();
        if (path == ThisPc || path == TrashPath) return;
        try
        {
            _watcher = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            FileSystemEventHandler h = (_, _) => Dispatcher.BeginInvoke(() => { _reloadTimer.Stop(); _reloadTimer.Start(); });
            _watcher.Created += h; _watcher.Deleted += h; _watcher.Changed += h;
            _watcher.Renamed += (_, _) => Dispatcher.BeginInvoke(() => { _reloadTimer.Stop(); _reloadTimer.Start(); });
            _watcher.EnableRaisingEvents = true;
        }
        catch { _watcher = null; }
    }

    private void StopWatching()
    {
        if (_watcher == null) return;
        try { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); } catch { }
        _watcher = null;
    }

    // ---------------------------------------------------------------- the path bar
    private void BuildPathBar()
    {
        _pathBar.Children.Clear();
        void Crumb(string text, string target, string glyph)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var g = new TextBlock { Text = glyph, FontSize = 12, FlowDirection = FlowDirection.LeftToRight, Foreground = new SolidColorBrush(ThemeManager.Accent), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
            g.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
            line.Children.Add(g);
            line.Children.Add(new TextBlock { Text = Loc.T(text), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 });
            var b = new Border { Child = line, Padding = new Thickness(4, 2, 4, 2), CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, Cursor = Cursors.Hand };
            b.MouseEnter += (_, _) => b.Background = InkBrush(0.1);
            b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
            b.MouseLeftButtonUp += (_, _) => NavigateTo(target);
            if (_pathBar.Children.Count > 0)
                _pathBar.Children.Add(new TextBlock { Text = _rightToLeft ? "‹" : "›", FlowDirection = FlowDirection.LeftToRight, Opacity = 0.45, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            _pathBar.Children.Add(b);
        }
        if (_path == ThisPc) { Crumb("This PC", ThisPc, ""); return; }
        if (_path == TrashPath) { Crumb("Recycle Bin", TrashPath, ""); return; }

        string root = Path.GetPathRoot(_path) ?? "";
        string rootLabel = root.TrimEnd('\\');
        try { rootLabel = DriveName(new DriveInfo(root)); } catch { }
        Crumb("This PC", ThisPc, "");
        Crumb(rootLabel, root, "");
        string acc = root;
        foreach (var part in _path.Substring(root.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            acc = Path.Combine(acc, part);
            Crumb(part, acc, "");
        }
    }

    // ---------------------------------------------------------------- opening and file actions
    private static readonly string[] ArchiveExts = { ".zip", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".7z", ".rar" };
    private static bool IsArchive(FinderItem it) =>
        it != null && !it.IsDir && !it.IsDrive && ArchiveExts.Contains(Path.GetExtension(it.Path), StringComparer.OrdinalIgnoreCase);

    private void OpenItem(FinderItem it)
    {
        if (it.IsDir) NavigateTo(it.Path);
        else if (IsArchive(it)) ExtractArchive(it.Path);   // like Finder: opening an archive unpacks it next to the archive
        else Launch.Open(it.Path);
    }

    private void OpenSelected()
    {
        var sel = Selected.ToList();
        if (sel.Count == 1 && sel[0].IsDir) { NavigateTo(sel[0].Path); return; }
        foreach (var it in sel) { if (it.IsDir) Launch.RevealInExplorer(it.Path); else OpenItem(it); }
    }

    private void QuickLookSelected()
    {
        var it = Selected.FirstOrDefault();
        if (it == null || it.IsDrive) return;
        if (Nimbus.Shell.QliteBridge.Preview(it.Path)) return;
        try { new QuickLookWindow(it.Path, Handle).ShowPreview(); } catch { }
    }

    private async void TrashSelected()
    {
        var paths = Selected.Where(i => !i.IsDrive).Select(i => i.Path).ToList();
        if (paths.Count == 0) return;
        await FileOps.RecycleAsync(paths);
        Reload();
    }

    private void CopySelected()
    {
        var paths = Selected.Where(i => !i.IsDrive).Select(i => i.Path).ToList();
        if (paths.Count == 0) return;
        var sc = new StringCollection();
        sc.AddRange(paths.ToArray());
        try { Clipboard.SetFileDropList(sc); } catch { }
    }

    private async void Paste()
    {
        if (IsVirtual) return;
        try
        {
            if (!Clipboard.ContainsFileDropList()) return;
            var files = Clipboard.GetFileDropList().Cast<string>().ToList();
            if (files.Count == 0) return;
            await FileOps.CopyAsync(files, _path);
            Reload();
        }
        catch { }
    }

    private void CopyAsPath()
    {
        var paths = Selected.Select(i => "\"" + i.Path + "\"").ToList();
        if (paths.Count == 0 && !IsVirtual) paths.Add("\"" + _path.TrimEnd('\\') + "\"");
        if (paths.Count > 0) try { Clipboard.SetText(string.Join(Environment.NewLine, paths)); } catch { }
    }

    private void NewFolder()
    {
        if (IsVirtual) return;
        try
        {
            string name = "untitled folder", full = Path.Combine(_path, name);
            for (int n = 2; Directory.Exists(full) || File.Exists(full); n++) { name = "untitled folder " + n; full = Path.Combine(_path, name); }
            Directory.CreateDirectory(full);
            Reload();
            Rename(full);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Finder"); }
    }

    private static string UniquePath(string folder, string name, string extension = "")
    {
        string full = Path.Combine(folder, name + extension);
        for (int n = 2; Directory.Exists(full) || File.Exists(full); n++) full = Path.Combine(folder, $"{name} {n}{extension}");
        return full;
    }

    /// <summary>
    /// Unpacks an archive next to itself, the way Finder does: a folder named after the archive, or, when the archive holds a single
    /// item, that item itself. Done in a hidden scratch folder first, so a failed unpack leaves nothing half-made.
    /// </summary>
    private async void ExtractArchive(string archive)
    {
        string parent = Path.GetDirectoryName(archive);
        string baseName = Path.GetFileNameWithoutExtension(archive);
        if (baseName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) baseName = Path.GetFileNameWithoutExtension(baseName);   // name.tar.gz
        string scratch = Path.Combine(parent, ".extracting-" + Guid.NewGuid().ToString("N")[..8]);
        _countText.Text = Loc.F("Extracting “{0}”…", Path.GetFileName(archive));
        string error = null, result = null;
        try
        {
            result = await Task.Run(() =>
            {
                Directory.CreateDirectory(scratch);
                File.SetAttributes(scratch, FileAttributes.Directory | FileAttributes.Hidden);
                if (string.Equals(Path.GetExtension(archive), ".zip", StringComparison.OrdinalIgnoreCase))
                    System.IO.Compression.ZipFile.ExtractToDirectory(archive, scratch, overwriteFiles: false);
                else
                {
                    // Windows' own tar reads tar, gz, bz2, xz, 7z and rar archives.
                    string tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
                    if (!File.Exists(tar)) throw new InvalidOperationException(Loc.T("This kind of archive can't be opened here."));
                    var psi = new System.Diagnostics.ProcessStartInfo(tar) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true };
                    psi.ArgumentList.Add("-xf"); psi.ArgumentList.Add(archive); psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(scratch);
                    using var proc = System.Diagnostics.Process.Start(psi);
                    string err = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    if (proc.ExitCode != 0) throw new IOException(string.IsNullOrWhiteSpace(err) ? Loc.T("The archive could not be unpacked.") : err.Trim());
                }
                var entries = new DirectoryInfo(scratch).GetFileSystemInfos();
                string target = UniquePath(parent, entries.Length == 1 ? entries[0].Name : baseName);
                if (entries.Length == 1)
                {
                    if (entries[0] is DirectoryInfo d) d.MoveTo(target); else ((FileInfo)entries[0]).MoveTo(target);
                    Directory.Delete(scratch, true);
                }
                else Directory.Move(scratch, target);
                if (Directory.Exists(target)) File.SetAttributes(target, FileAttributes.Directory);
                return target;
            });
        }
        catch (Exception ex) { error = ex.Message; }
        try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
        if (error != null) MessageBox.Show(this, error, "Finder");
        else if (result != null && string.Equals(Path.GetDirectoryName(result), _path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) _selectAfter = result;
        Reload();
    }

    /// <summary>Packs the selection into a zip next to it: "Name.zip" for one item, "Archive.zip" for several.</summary>
    private async void CompressSelected()
    {
        var items = Selected.Where(i => !i.IsDrive).ToList();
        if (items.Count == 0 || IsVirtual) return;
        string zip = UniquePath(_path, items.Count == 1 ? items[0].Name : "Archive", ".zip");
        _countText.Text = Loc.F("Compressing “{0}”…", Path.GetFileName(zip));
        string error = null;
        try
        {
            await Task.Run(() =>
            {
                using var fs = new FileStream(zip, FileMode.CreateNew);
                using var archive = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);
                foreach (var it in items)
                {
                    if (it.IsDir) AddFolder(archive, it.Path, it.Name);
                    else System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, it.Path, it.Name, System.IO.Compression.CompressionLevel.Optimal);
                }
            });
        }
        catch (Exception ex) { error = ex.Message; try { File.Delete(zip); } catch { } }
        if (error != null) MessageBox.Show(this, error, "Finder"); else _selectAfter = zip;
        Reload();
    }

    private static void AddFolder(System.IO.Compression.ZipArchive archive, string folder, string entryRoot)
    {
        bool any = false;
        foreach (var f in Directory.EnumerateFileSystemEntries(folder))
        {
            any = true;
            string entry = entryRoot + "/" + Path.GetFileName(f);
            if (Directory.Exists(f)) AddFolder(archive, f, entry);
            else System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, f, entry, System.IO.Compression.CompressionLevel.Optimal);
        }
        if (!any) archive.CreateEntry(entryRoot + "/");   // an empty folder stays a folder
    }

    // ---------------------------------------------------------------- the Recycle Bin
    /// <summary>Puts the selected items back where they were deleted from (under a new name when something is there now).</summary>
    private async void PutBackSelected()
    {
        var items = Selected.Where(i => i.MetaPath != null && !string.IsNullOrEmpty(i.OriginalPath)).ToList();
        if (items.Count == 0) return;
        string error = null;
        await Task.Run(() =>
        {
            foreach (var it in items)
            {
                try
                {
                    string target = it.OriginalPath;
                    string folder = Path.GetDirectoryName(target);
                    Directory.CreateDirectory(folder);
                    if (File.Exists(target) || Directory.Exists(target))
                        target = it.IsDir ? UniquePath(folder, Path.GetFileName(target)) : UniquePath(folder, Path.GetFileNameWithoutExtension(target), Path.GetExtension(target));
                    if (it.IsDir) Directory.Move(it.Path, target); else File.Move(it.Path, target);
                    File.Delete(it.MetaPath);
                }
                catch (Exception ex) { error = ex.Message; }
            }
        });
        if (error != null) MessageBox.Show(this, error, "Finder");
        Reload();
    }

    /// <summary>Deletes the selected items for good, after asking.</summary>
    private async void DeleteNowSelected()
    {
        var items = Selected.Where(i => i.MetaPath != null).ToList();
        if (items.Count == 0) return;
        string question = items.Count == 1 ? Loc.F("Delete “{0}” permanently? This can't be undone.", items[0].Name) : Loc.F("Delete {0} items permanently? This can't be undone.", items.Count);
        if (MessageBox.Show(this, question, "Finder", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        string error = null;
        await Task.Run(() =>
        {
            foreach (var it in items)
            {
                try
                {
                    if (it.IsDir) Directory.Delete(it.Path, true);
                    else { File.SetAttributes(it.Path, FileAttributes.Normal); File.Delete(it.Path); }
                    File.Delete(it.MetaPath);
                }
                catch (Exception ex) { error = ex.Message; }
            }
        });
        if (error != null) MessageBox.Show(this, error, "Finder");
        Reload();
    }

    private async void EmptyBin()
    {
        if (_items.Count == 0) return;
        if (MessageBox.Show(this, Loc.T("Delete everything in the Recycle Bin permanently? This can't be undone."), "Finder", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        // No Windows confirmation and no progress box: the question has been asked.
        await Task.Run(() => Win32.SHEmptyRecycleBin(IntPtr.Zero, null, 0x7));
        Reload();
    }

    private void RenameSelected()
    {
        var it = Selected.FirstOrDefault();
        if (it != null && !it.IsDrive) Rename(it.Path);
    }

    private void Rename(string path)
    {
        bool dir = Directory.Exists(path);
        string old = Path.GetFileName(path.TrimEnd('\\'));
        string name = Ask(Loc.T("Rename"), old, dir ? old.Length : Path.GetFileNameWithoutExtension(old).Length);
        if (string.IsNullOrWhiteSpace(name) || name == old) return;
        try
        {
            string target = Path.Combine(Path.GetDirectoryName(path.TrimEnd('\\')) ?? "", name);
            if (dir) Directory.Move(path, target); else File.Move(path, target);
            _selectAfter = target;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Finder"); }
        Reload();
    }

    /// <summary>A small box asking for a name; null when cancelled.</summary>
    private string Ask(string title, string initial, int selectLength)
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 10, 0, 14), Padding = new Thickness(6, 4, 6, 4), Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
        var ok = new Button { Content = Loc.T("OK"), Width = 80, IsDefault = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(0, 4, 0, 4) };
        var cancel = new Button { Content = Loc.T("Cancel"), Width = 80, IsCancel = true, Padding = new Thickness(0, 4, 0, 4) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel); buttons.Children.Add(ok);
        var body = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        body.Children.Add(box);
        body.Children.Add(buttons);
        var win = new Window
        {
            Title = title, Content = body, Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = new SolidColorBrush(Dark ? Color.FromRgb(0x2B, 0x2B, 0x2E) : Color.FromRgb(0xF3, 0xF3, 0xF5)), Foreground = TextBrush,
        };
        win.SetResourceReference(FontFamilyProperty, "Font.UI");
        ok.Click += (_, _) => win.DialogResult = true;
        win.Loaded += (_, _) => { box.Focus(); box.Select(0, Math.Min(selectLength, box.Text.Length)); };
        return win.ShowDialog() == true ? box.Text.Trim() : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize; public uint fMask; public IntPtr hwnd; public string lpVerb, lpFile, lpParameters, lpDirectory;
        public int nShow; public IntPtr hInstApp, lpIDList; public string lpClass; public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon, hProcess;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

    /// <summary>Windows' own Properties box (the nearest thing to Get Info).</summary>
    private void GetInfo()
    {
        string path = Selected.FirstOrDefault()?.Path ?? (IsVirtual ? null : _path);
        if (path == null) return;
        var info = new SHELLEXECUTEINFO { cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(), fMask = 0x0000000C, lpVerb = "properties", lpFile = path, nShow = 1, hwnd = Handle };
        ShellExecuteEx(ref info);
    }

    // ---------------------------------------------------------------- dragging files out
    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || InTrash) return;
        var p = e.GetPosition(null);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (ContainerFrom(e.OriginalSource) == null) return;
        var paths = Selected.Where(i => !i.IsDrive).Select(i => i.Path).ToArray();
        if (paths.Length == 0) return;
        var data = new DataObject(DataFormats.FileDrop, paths);
        DragDrop.DoDragDrop(_list, data, DragDropEffects.Copy | DragDropEffects.Move);
    }

    // ---------------------------------------------------------------- menus
    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        var sel = Selected.ToList();
        MenuItem Item(string header, Action act, string gesture = null, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = enabled };
            mi.Click += (_, _) => act();
            return mi;
        }
        if (InTrash)
        {
            if (sel.Count > 0)
            {
                menu.Items.Add(Item("Put Back", PutBackSelected));
                menu.Items.Add(Item("Delete Immediately", DeleteNowSelected, "Delete"));
                menu.Items.Add(new Separator());
                if (sel.Count == 1) menu.Items.Add(Item("Quick Look", QuickLookSelected, "Space"));
            }
            else
            {
                menu.Items.Add(Item("Empty Recycle Bin", EmptyBin, null, _items.Count > 0));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Refresh", Reload, "F5"));
            }
            return menu;
        }
        if (sel.Count > 0)
        {
            menu.Items.Add(Item("Open", OpenSelected, "Enter"));
            if (sel.Count == 1 && !sel[0].IsDrive) menu.Items.Add(Item("Quick Look", QuickLookSelected, "Space"));
            if (sel.Count == 1 && sel[0].IsDir) menu.Items.Add(Item("Open in Terminal", () => Launch.Terminal(true, sel[0].Path)));
            if (sel.Count == 1 && IsArchive(sel[0])) menu.Items.Add(Item("Extract", () => ExtractArchive(sel[0].Path)));
            if (!sel.Any(i => i.IsDrive) && !IsVirtual)
                menu.Items.Add(Item(sel.Count == 1 ? Loc.F("Compress “{0}”", sel[0].Name) : Loc.F("Compress {0} Items", sel.Count), CompressSelected));
            menu.Items.Add(new Separator());
            if (!sel.Any(i => i.IsDrive))
            {
                menu.Items.Add(Item("Copy", CopySelected, "Ctrl+C"));
                menu.Items.Add(Item("Copy as Path", CopyAsPath));
                if (sel.Count == 1) menu.Items.Add(Item("Rename", RenameSelected, "F2"));
                menu.Items.Add(Item("Move to Trash", TrashSelected, "Delete"));
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(Item("Show in File Explorer", () => Launch.RevealInExplorer(sel[0].Path)));
            menu.Items.Add(Item("Get Info", GetInfo));
        }
        else
        {
            bool real = !IsVirtual;
            menu.Items.Add(Item("New Folder", NewFolder, "Ctrl+Shift+N", real));
            menu.Items.Add(Item("Paste", Paste, "Ctrl+V", real && SafeHasFiles()));
            menu.Items.Add(new Separator());
            var view = new MenuItem { Header = "View" };
            view.Items.Add(new MenuItem { Header = "as Icons", IsChecked = _icons, InputGestureText = "Ctrl+1" });
            view.Items.Add(new MenuItem { Header = "as List", IsChecked = !_icons, InputGestureText = "Ctrl+2" });
            ((MenuItem)view.Items[0]).Click += (_, _) => SetViewMode(true);
            ((MenuItem)view.Items[1]).Click += (_, _) => SetViewMode(false);
            view.Items.Add(new Separator());
            var hid = new MenuItem { Header = "Show Hidden Files", IsChecked = _showHidden, InputGestureText = "Ctrl+Shift+." };
            hid.Click += (_, _) => { _showHidden = !_showHidden; Reload(); };
            view.Items.Add(hid);
            menu.Items.Add(view);
            menu.Items.Add(BuildSortMenuItem());
            menu.Items.Add(new Separator());
            if (real) menu.Items.Add(Item("Open in Terminal", () => Launch.Terminal(true, _path)));
            if (real) menu.Items.Add(Item("Show in File Explorer", () => Launch.RevealInExplorer(_path)));
            menu.Items.Add(Item("Refresh", Reload, "F5"));
            if (real) menu.Items.Add(Item("Get Info", GetInfo));
        }
        return menu;
    }

    private static bool SafeHasFiles() { try { return Clipboard.ContainsFileDropList(); } catch { return false; } }

    private MenuItem BuildSortMenuItem()
    {
        var sort = new MenuItem { Header = "Sort By" };
        foreach (var (key, label) in new[] { ("Name", "Name"), ("Modified", "Date Modified"), ("Size", "Size"), ("Kind", "Kind") })
        {
            var mi = new MenuItem { Header = label, IsChecked = _sortKey == key };
            string k = key;
            mi.Click += (_, _) => { if (_sortKey == k) _sortAsc = !_sortAsc; else { _sortKey = k; _sortAsc = true; } ApplySort(); UpdateHeader(); };
            sort.Items.Add(mi);
        }
        return sort;
    }

    private ContextMenu BuildSortMenu()
    {
        var m = new ContextMenu();
        // The four choices as a flat list under the toolbar button.
        foreach (var (key, label) in new[] { ("Name", "Name"), ("Modified", "Date Modified"), ("Size", "Size"), ("Kind", "Kind") })
        {
            string k = key;
            var mi = new MenuItem { Header = label, IsChecked = _sortKey == k };
            mi.Click += (_, _) => { if (_sortKey == k) _sortAsc = !_sortAsc; else { _sortKey = k; _sortAsc = true; } ApplySort(); UpdateHeader(); };
            m.Items.Add(mi);
        }
        m.Items.Add(new Separator());
        var asc = new MenuItem { Header = "Ascending", IsChecked = _sortAsc };
        asc.Click += (_, _) => { _sortAsc = true; ApplySort(); UpdateHeader(); };
        var desc = new MenuItem { Header = "Descending", IsChecked = !_sortAsc };
        desc.Click += (_, _) => { _sortAsc = false; ApplySort(); UpdateHeader(); };
        m.Items.Add(asc); m.Items.Add(desc);
        return m;
    }

    private static void ShowMenu(FrameworkElement anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ---------------------------------------------------------------- the keyboard
    private void OnKey(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0, shift = (mods & ModifierKeys.Shift) != 0, alt = (mods & ModifierKeys.Alt) != 0;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (ctrl && key == Key.F) { _search.Focus(); _search.SelectAll(); e.Handled = true; return; }
        if (_search.IsKeyboardFocused)
        {
            if (key == Key.Escape) { _search.Text = ""; _list.Focus(); e.Handled = true; }
            else if (key is Key.Down or Key.Enter) { _list.Focus(); if (_list.SelectedItem == null && _view.Count > 0) _list.SelectedIndex = 0; e.Handled = true; }
            return;
        }

        if (alt && key == Key.Left) { GoBack(); e.Handled = true; }
        else if (alt && key == Key.Right) { GoForward(); e.Handled = true; }
        else if ((alt && key == Key.Up) || key == Key.Back || (ctrl && key == Key.Up)) { GoUp(); e.Handled = true; }
        else if (ctrl && key == Key.D1) { SetViewMode(true); e.Handled = true; }
        else if (ctrl && key == Key.D2) { SetViewMode(false); e.Handled = true; }
        else if (ctrl && shift && key == Key.OemPeriod) { _showHidden = !_showHidden; Reload(); e.Handled = true; }
        else if (ctrl && shift && key == Key.N) { NewFolder(); e.Handled = true; }
        else if (ctrl && key == Key.W) { Close(); e.Handled = true; }
        else if (ctrl && key == Key.A) { _list.SelectAll(); e.Handled = true; }
        else if (ctrl && key == Key.C) { CopySelected(); e.Handled = true; }
        else if (ctrl && key == Key.V) { Paste(); e.Handled = true; }
        else if (key == Key.Enter) { OpenSelected(); e.Handled = true; }
        else if (key == Key.Space && !ctrl) { QuickLookSelected(); e.Handled = true; }
        else if (key == Key.F2) { RenameSelected(); e.Handled = true; }
        else if (key == Key.F5) { Reload(); e.Handled = true; }
        else if (key == Key.Delete) { if (InTrash) DeleteNowSelected(); else TrashSelected(); e.Handled = true; }
        else if (key == Key.Escape) { if (_list.SelectedItems.Count > 0) _list.SelectedItems.Clear(); else Hide(); e.Handled = true; }
    }

    // ---------------------------------------------------------------- the look
    private void OnLookChanged() => Dispatcher.BeginInvoke(() => { ApplyLook(); BuildSidebarRows(); BuildPathBar(); });

    private void ApplyLook()
    {
        var h = Handle;
        if (h == IntPtr.Zero) return;
        Backdrop.SetDarkFrame(h, Dark);
        if (Backdrop.BlurAvailable)
        {
            // Frosted glass: the wallpaper blurred behind the window, tinted to the theme (a little more solid than Terminal so lists stay readable).
            Win32.RemoveExStyle(h, Win32.WS_EX_LAYERED);
            var src = HwndSource.FromHwnd(h);
            if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
            var m = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Win32.DwmExtendFrameIntoClientArea(h, ref m);
            // A light tint: this is what shows through the sidebar (the file area has its own surface on top).
            var tint = Dark ? Color.FromArgb(0x5A, 0x1C, 0x1C, 0x20) : Color.FromArgb(0x8A, 0xF7, 0xF7, 0xF9);
            if (Environment.OSVersion.Version.Build >= 22621)
            {
                int acrylic = 3; // DWMSBT_TRANSIENTWINDOW
                DwmSetWindowAttribute(h, 38 /*DWMWA_SYSTEMBACKDROP_TYPE*/, ref acrylic, 4);
                Background = new SolidColorBrush(tint);
            }
            else
            {
                Background = Brushes.Transparent;
                Backdrop.EnableBlur(h, tint);
            }
        }
        else
        {
            if (!Dark)
            {
                int none = 1; // DWMSBT_NONE
                DwmSetWindowAttribute(h, 38, ref none, 4);
                var m = new Win32.MARGINS();
                Win32.DwmExtendFrameIntoClientArea(h, ref m);
            }
            Background = new SolidColorBrush(Dark ? Color.FromRgb(0x1C, 0x1C, 0x20) : Color.FromRgb(0xF7, 0xF7, 0xF8));
        }
        Backdrop.SetCorners(h, true, ThemeManager.PopupBorderColor);
        Foreground = TextBrush;
        _search.Foreground = TextBrush;
        _search.CaretBrush = TextBrush;
        if (_iconsBtn != null) { _iconsBtn.Background = _icons ? InkBrush(0.16) : Brushes.Transparent; _listBtn.Background = _icons ? Brushes.Transparent : InkBrush(0.16); }
        if (_sidebar.Parent is ScrollViewer sv && sv.Parent is Border sb) sb.Background = Brushes.Transparent;
        _mainSurface.Background = new SolidColorBrush(Dark ? Color.FromArgb(0xF0, 0x1C, 0x1C, 0x20) : Color.FromArgb(0xF2, 0xF9, 0xF9, 0xFA));
    }
}
