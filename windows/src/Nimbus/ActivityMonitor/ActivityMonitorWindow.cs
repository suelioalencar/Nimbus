using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;
using Nimbus.Themes;

namespace Nimbus.ActivityMonitor;

/// <summary>One line of the process table.</summary>
internal sealed class ProcRow : INotifyPropertyChanged
{
    public int Pid { get; init; }
    public string Name { get; set; } = "";
    public string Path { get; set; }
    public double Cpu, Energy, EnergyAvg;
    public long CpuTime100ns, Mem, RealMem, Commit, ReadBytes, WriteBytes, ReadOps, WriteOps;
    public int Threads, Handles, Established, Listening;
    public double Gpu;
    public long GpuMem, GpuShared;
    public string GpuEngine = "";

    public string[] Cells { get; private set; } = new string[6];
    private ImageSource _icon;
    public ImageSource Icon { get => _icon; set { _icon = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon))); } }

    public event PropertyChangedEventHandler PropertyChanged;
    public void SetCells(string[] cells) { Cells = cells; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cells))); }
}

/// <summary>
/// Activity Monitor, styled after the macOS app and opened in place of the Windows Task Manager: every process with its CPU, memory,
/// energy, disk and network use, a live graph under the list, a search box, and a button to quit the selected process.
///
/// What Windows cannot tell an ordinary program is left out rather than invented: per-process network traffic needs administrator
/// rights and a trace session, so the Network tab shows each process's connections and the traffic of the whole machine. "Energy
/// impact" is an estimate from CPU and disk use.
/// </summary>
internal sealed class ActivityMonitorWindow : OverlayWindow
{
    private static ActivityMonitorWindow _current;

    public static void ShowWindow()
    {
        if (_current != null)
        {
            if (_current.WindowState == WindowState.Minimized) _current.WindowState = WindowState.Normal;
            _current.Activate();
            return;
        }
        _current = new ActivityMonitorWindow();
        _current.Show();
        _current.Activate();
    }

    // ---------------------------------------------------------------- the tabs
    private sealed record Col(string Title, double Width, Func<ProcRow, string> Text, Func<ProcRow, double> Key);
    private sealed record TabDef(string Name, Col[] Cols, int SortCol, bool Descending);

    private static string Bytes(long b)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double v = b; int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{b:N0} bytes" : v.ToString(v >= 100 ? "0" : "0.0", CultureInfo.CurrentCulture) + " " + units[u];
    }
    private static string Num(long n) => n.ToString("N0", CultureInfo.CurrentCulture);
    private static string Time(long t100ns)
    {
        var t = TimeSpan.FromTicks(t100ns);
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    private static readonly TabDef[] Tabs =
    {
        new("CPU", new Col[]
        {
            new("% CPU", 80, r => r.Cpu.ToString("0.0", CultureInfo.CurrentCulture), r => r.Cpu),
            new("CPU Time", 100, r => Time(r.CpuTime100ns), r => r.CpuTime100ns),
            new("Threads", 80, r => Num(r.Threads), r => r.Threads),
            new("Handles", 80, r => Num(r.Handles), r => r.Handles),
            new("PID", 70, r => r.Pid.ToString(), r => r.Pid),
        }, 0, true),
        new("GPU", new Col[]
        {
            new("% GPU", 80, r => r.Gpu.ToString("0.0", CultureInfo.CurrentCulture), r => r.Gpu),
            new("GPU Memory", 110, r => Bytes(r.GpuMem), r => r.GpuMem),
            new("Shared GPU Memory", 150, r => Bytes(r.GpuShared), r => r.GpuShared),
            new("Engine", 110, r => r.GpuEngine, r => r.Gpu),
            new("PID", 70, r => r.Pid.ToString(), r => r.Pid),
        }, 0, true),
        new("Memory", new Col[]
        {
            new("Memory", 100, r => Bytes(r.Mem), r => r.Mem),
            new("Real Mem", 100, r => Bytes(r.RealMem), r => r.RealMem),
            new("Commit", 100, r => Bytes(r.Commit), r => r.Commit),
            new("Threads", 80, r => Num(r.Threads), r => r.Threads),
            new("PID", 70, r => r.Pid.ToString(), r => r.Pid),
        }, 0, true),
        new("Energy", new Col[]
        {
            new("Energy Impact", 110, r => r.Energy.ToString("0.0", CultureInfo.CurrentCulture), r => r.Energy),
            new("Avg Energy Impact", 130, r => r.EnergyAvg.ToString("0.0", CultureInfo.CurrentCulture), r => r.EnergyAvg),
            new("Threads", 80, r => Num(r.Threads), r => r.Threads),
            new("PID", 70, r => r.Pid.ToString(), r => r.Pid),
        }, 0, true),
        new("Disk", new Col[]
        {
            new("Bytes Written", 110, r => Bytes(r.WriteBytes), r => r.WriteBytes),
            new("Bytes Read", 110, r => Bytes(r.ReadBytes), r => r.ReadBytes),
            new("Writes", 90, r => Num(r.WriteOps), r => r.WriteOps),
            new("Reads", 90, r => Num(r.ReadOps), r => r.ReadOps),
            new("PID", 70, r => r.Pid.ToString(), r => r.Pid),
        }, 0, true),
        new("Network", new Col[]
        {
            new("Connections", 100, r => Num(r.Established), r => r.Established),
            new("Listening Ports", 120, r => Num(r.Listening), r => r.Listening),
            new("PID", 70, r => r.Pid.ToString(), r => r.Pid),
        }, 0, true),
    };

    // ---------------------------------------------------------------- state
    private readonly Dictionary<int, ProcRow> _rows = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<ProcRow> _items = new();
    private readonly ListCollectionView _view;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private readonly ListBox _list = new();
    private readonly Grid _header = new();
    private readonly TextBox _search = new();
    private readonly StackPanel _tabBar = new() { Orientation = Orientation.Horizontal };
    private readonly List<(Border Pill, TextBlock Label)> _pills = new();
    private readonly StackPanel _left = new(), _right = new();
    private readonly TextBlock _graphTitle = new();
    private readonly GraphView _graph = new();
    private TabDef _tab = Tabs[0];
    private int _sortCol;
    private bool _desc = true;

    private Dictionary<int, ProcSample> _prev = new();
    private DateTime _prevAt;
    private (long Idle, long Kernel, long User) _prevCpu;
    private NetTotals _prevNet;
    private bool _havePrev, _busy;
    private long _diskRead, _diskWritten;
    private double _cpuUser, _cpuSystem, _cpuIdle, _netInRate, _netOutRate, _diskReadRate, _diskWriteRate, _energySum;
    private readonly GpuSampler _gpu = new();
    private double _gpuTotal;
    private long _gpuDedicated, _gpuShared;
    private MemoryInfo _mem;
    private NetTotals _net;

    private static bool Dark => ThemeManager.IsDark;
    private static Brush Soft(double darkAlpha, double lightAlpha) =>
        new SolidColorBrush(Dark ? Color.FromArgb((byte)(255 * darkAlpha), 255, 255, 255) : Color.FromArgb((byte)(255 * lightAlpha), 0, 0, 0));

    protected override Color GlassTint => ThemeManager.ReadableGlassTint;

    // ---------------------------------------------------------------- the window
    private ActivityMonitorWindow() : base(SurfaceKind.Popup, noActivate: false)
    {
        Title = "Activity Monitor";
        FallbackCornerRadius = 12;
        Topmost = false;
        ShowInTaskbar = true;
        ToolWindow = false;
        OwnAppWindow.Track(this, "Activity Monitor");   // so it can be found again from the Dock and Alt+Tab
        Width = 1060;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_items);
        _view.Filter = o => Matches((ProcRow)o);
        _list.ItemsSource = _view;

        var root = new Grid { Background = Brushes.Transparent };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var top = BuildTopBar();
        Grid.SetRow(_header, 1);
        Grid.SetRow(_list, 2);
        var bottom = BuildBottomPanel();
        Grid.SetRow(bottom, 3);
        root.Children.Add(top);
        root.Children.Add(_header);
        root.Children.Add(_list);
        root.Children.Add(bottom);
        Content = root;

        _list.SetResourceReference(ForegroundProperty, "Brush.Text");
        _list.Background = Brushes.Transparent;
        _list.BorderThickness = new Thickness(0);
        _list.AlternationCount = 2;
        _list.SelectionMode = SelectionMode.Single;
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        _list.ItemContainerStyle = (Style)XamlReader.Parse(
            "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ListBoxItem'>" +
            "<Setter Property='Padding' Value='0'/><Setter Property='Margin' Value='0'/><Setter Property='HorizontalContentAlignment' Value='Stretch'/>" +
            "<Setter Property='Foreground' Value='{DynamicResource Brush.Text}'/>" +
            "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ListBoxItem'><Border x:Name='Bd' Background='{TemplateBinding Background}'><ContentPresenter/></Border>" +
            "<ControlTemplate.Triggers><Trigger Property='IsSelected' Value='True'><Setter TargetName='Bd' Property='Background' Value='#990A84FF'/></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>" +
            "<Style.Triggers><Trigger Property='ItemsControl.AlternationIndex' Value='1'><Setter Property='Background' Value='#14808080'/></Trigger></Style.Triggers></Style>");

        // drag the window by any empty part of it
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed || e.OriginalSource is not DependencyObject src || IsInteractive(src)) return;
            try { DragMove(); } catch { }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_search.IsKeyboardFocused) { Close(); e.Handled = true; }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { _search.Focus(); e.Handled = true; }
        };
        Closed += (_, _) => { _timer.Stop(); _current = null; };

        SelectTab(Tabs[0]);
        _timer.Tick += (_, _) => Tick();
        Loaded += (_, _) => { Tick(); _timer.Start(); };
    }

    private static bool IsInteractive(DependencyObject d)
    {
        while (d != null)
        {
            if (d is FrameworkElement fe && (fe.Tag as string == "nodrag" || fe is TextBox || fe is ListBoxItem || fe is System.Windows.Controls.Primitives.ScrollBar)) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    // ---------------------------------------------------------------- the top bar
    private UIElement BuildTopBar()
    {
        var top = new Grid { Height = 56 };
        bool lightsRight = SettingsStore.Current.WindowControlsPosition != "Left";
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lightsRight ? 180 : 230) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lightsRight ? 84 : 0) });   // room for the buttons on the right

        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(lightsRight ? 20 : 92, 0, 0, 0) };
        title.Children.Add(new TextBlock { Text = "Activity Monitor", FontWeight = FontWeights.SemiBold, FontSize = 14 });
        title.Children.Add(new TextBlock { Text = "All Processes", FontSize = 11.5, Opacity = 0.6 });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        buttons.Children.Add(ToolButton("", "Quit the selected process", QuitSelected));
        buttons.Children.Add(ToolButton("", "Show details of the selected process", InspectSelected));
        Grid.SetColumn(buttons, 1);

        var segmented = new Border { Child = _tabBar, CornerRadius = new CornerRadius(8), Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center,
                                     HorizontalAlignment = HorizontalAlignment.Center, Background = Soft(0.07, 0.05), Tag = "nodrag" };
        foreach (var tab in Tabs)
        {
            var label = new TextBlock { Text = tab.Name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            var pill = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(11, 4, 11, 4), Child = label, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            var t = tab;
            pill.MouseLeftButtonUp += (_, _) => SelectTab(t);
            _pills.Add((pill, label));
            _tabBar.Children.Add(pill);
        }
        Grid.SetColumn(segmented, 2);

        _search.Height = 26;
        _search.Margin = new Thickness(0, 0, 14, 0);
        _search.VerticalContentAlignment = VerticalAlignment.Center;
        _search.Padding = new Thickness(6, 0, 6, 0);
        _search.BorderThickness = new Thickness(0);
        _search.Background = Soft(0.10, 0.06);
        _search.SetResourceReference(ForegroundProperty, "Brush.Text");
        _search.CaretBrush = Dark ? Brushes.White : Brushes.Black;
        _search.ToolTip = "Search (Ctrl+F)";
        _search.TextChanged += (_, _) => _view.Refresh();
        var placeholder = new TextBlock { Text = "Search", FontSize = 12, Opacity = 0.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        _search.TextChanged += (_, _) => placeholder.Visibility = string.IsNullOrEmpty(_search.Text) ? Visibility.Visible : Visibility.Collapsed;
        var searchGrid = new Grid();
        searchGrid.Children.Add(_search);
        searchGrid.Children.Add(placeholder);
        var searchBox = new Border { CornerRadius = new CornerRadius(6), Background = Soft(0.10, 0.06), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Child = searchGrid };
        _search.Background = Brushes.Transparent;
        Grid.SetColumn(searchBox, 3);

        var lights = new StackPanel();   // the red, yellow and green buttons, top left
        GlassChrome.AddCaptionButtons(lights, this);
        Grid.SetColumnSpan(lights, 5);   // over the whole row, so it can sit on either side

        top.Children.Add(title); top.Children.Add(buttons); top.Children.Add(segmented); top.Children.Add(searchBox); top.Children.Add(lights);
        return top;
    }

    private Border ToolButton(string glyph, string tip, Action click)
    {
        var icon = new TextBlock { Text = glyph, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        var b = new Border { Width = 30, Height = 28, CornerRadius = new CornerRadius(6), Child = icon, ToolTip = tip, Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = "nodrag", Margin = new Thickness(0, 0, 2, 0) };
        b.MouseEnter += (_, _) => b.Background = Soft(0.12, 0.08);
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    // ---------------------------------------------------------------- the bottom panel
    private UIElement BuildBottomPanel()
    {
        var grid = new Grid { Height = 124, Margin = new Thickness(14, 8, 14, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _graphTitle.FontSize = 10.5; _graphTitle.FontWeight = FontWeights.SemiBold; _graphTitle.Opacity = 0.7;
        _graphTitle.HorizontalAlignment = HorizontalAlignment.Center; _graphTitle.Margin = new Thickness(0, 0, 0, 4);
        var middle = new DockPanel { Margin = new Thickness(8, 0, 8, 0) };
        DockPanel.SetDock(_graphTitle, System.Windows.Controls.Dock.Top);
        middle.Children.Add(_graphTitle);
        middle.Children.Add(new Border { Child = _graph, BorderThickness = new Thickness(1), BorderBrush = Soft(0.2, 0.15), CornerRadius = new CornerRadius(3) });

        Grid.SetColumn(_left, 0); Grid.SetColumn(middle, 1); Grid.SetColumn(_right, 2);
        grid.Children.Add(_left); grid.Children.Add(middle); grid.Children.Add(_right);
        return new Border { Child = grid, BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = Soft(0.15, 0.12) };
    }

    private static void Rows(StackPanel panel, params (string Label, string Value, Brush Color)[] rows)
    {
        panel.Children.Clear();
        panel.VerticalAlignment = VerticalAlignment.Center;
        foreach (var (label, value, color) in rows)
        {
            var line = new Grid { Margin = new Thickness(6, 2, 6, 2) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var l = new TextBlock { Text = Loc.T(label), FontSize = 12, Opacity = 0.75 };
            var v = new TextBlock { Text = value, FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, Foreground = color };
            if (color == null) v.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            l.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            Grid.SetColumn(v, 1);
            line.Children.Add(l); line.Children.Add(v);
            panel.Children.Add(line);
        }
    }

    private static readonly Brush Blue = new SolidColorBrush(Color.FromRgb(0x4F, 0xA3, 0xFF)), Red = new SolidColorBrush(Color.FromRgb(0xFF, 0x5F, 0x57)),
                                  Green = new SolidColorBrush(Color.FromRgb(0x32, 0xD7, 0x4B));

    private void UpdateBottom()
    {
        string pct(double v) => v.ToString("0.00", CultureInfo.CurrentCulture) + "%";
        switch (_tab.Name)
        {
            case "CPU":
                Rows(_left, ("System:", pct(_cpuSystem), Red), ("User:", pct(_cpuUser), Blue), ("Idle:", pct(_cpuIdle), null));
                Rows(_right, ("Threads:", Num(_mem.Threads), null), ("Processes:", Num(_mem.Processes), null));
                break;
            case "GPU":
                Rows(_left, ("GPU Load:", pct(_gpuTotal), null), ("Dedicated Memory Used:", Bytes(_gpuDedicated), null));
                Rows(_right, ("Shared Memory Used:", Bytes(_gpuShared), null));
                break;
            case "Memory":
            {
                long used = _mem.PhysicalTotal - _mem.PhysicalAvailable;
                Rows(_left, ("Physical Memory:", Bytes(_mem.PhysicalTotal), null), ("Memory Used:", Bytes(used), null), ("Cached Files:", Bytes(_mem.Cached), null));
                Rows(_right, ("Committed:", Bytes(_mem.CommitTotal), null), ("Commit Limit:", Bytes(_mem.CommitLimit), null));
                break;
            }
            case "Energy":
            {
                var power = System.Windows.Forms.SystemInformation.PowerStatus;
                string battery = power.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) ? Loc.T("No battery")
                               : $"{Math.Round(power.BatteryLifePercent * 100)}%";
                Rows(_left, ("Total Energy Impact:", _energySum.ToString("0.0", CultureInfo.CurrentCulture), null), ("Estimated from CPU and disk use", "", null));
                Rows(_right, ("Battery:", battery, null),
                     ("Power Source:", power.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online ? Loc.T("AC Power") : Loc.T("Battery"), null));
                break;
            }
            case "Disk":
                Rows(_left, ("Reads/sec:", Bytes((long)_diskReadRate), Blue), ("Writes/sec:", Bytes((long)_diskWriteRate), Red));
                Rows(_right, ("Data read:", Bytes(_diskRead), null), ("Data written:", Bytes(_diskWritten), null));
                break;
            default:
                Rows(_left, ("Packets in:", Num(_net.PacketsIn), null), ("Packets out:", Num(_net.PacketsOut), Red));
                Rows(_right, ("Data received:", Bytes(_net.BytesIn), null), ("Data sent:", Bytes(_net.BytesOut), null),
                     ("Data received/sec:", Bytes((long)_netInRate), Blue), ("Data sent/sec:", Bytes((long)_netOutRate), Red));
                break;
        }
    }

    private void ResetGraph()
    {
        switch (_tab.Name)
        {
            case "CPU": _graphTitle.Text = Loc.T("CPU LOAD"); _graph.Setup(100, Color.FromRgb(0xFF, 0x5F, 0x57), Color.FromRgb(0x4F, 0xA3, 0xFF)); break;
            case "GPU": _graphTitle.Text = Loc.T("GPU LOAD"); _graph.Setup(100, Color.FromRgb(0xFF, 0x9F, 0x0A)); break;
            case "Memory": _graphTitle.Text = Loc.T("MEMORY PRESSURE"); _graph.Setup(100, Color.FromRgb(0x32, 0xD7, 0x4B)); break;
            case "Energy": _graphTitle.Text = Loc.T("ENERGY IMPACT"); _graph.Setup(0, Color.FromRgb(0x32, 0xD7, 0x4B)); break;
            case "Disk": _graphTitle.Text = Loc.T("I/O PER SECOND"); _graph.Setup(0, Color.FromRgb(0x4F, 0xA3, 0xFF), Color.FromRgb(0xFF, 0x5F, 0x57)); break;
            default: _graphTitle.Text = Loc.T("DATA PER SECOND"); _graph.Setup(0, Color.FromRgb(0x4F, 0xA3, 0xFF), Color.FromRgb(0xFF, 0x5F, 0x57)); break;
        }
    }

    // ---------------------------------------------------------------- tabs, sorting, filtering
    private void SelectTab(TabDef tab)
    {
        _tab = tab;
        _sortCol = tab.SortCol;
        _desc = tab.Descending;
        for (int i = 0; i < Tabs.Length; i++)
        {
            bool on = Tabs[i] == tab;
            _pills[i].Pill.Background = on ? (Dark ? new SolidColorBrush(Color.FromArgb(0x38, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(0xFF, 255, 255, 255))) : Brushes.Transparent;
            _pills[i].Label.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        // The columns of this tab: the same widths in the header and in every row.
        var cols = new StringBuilder();
        cols.Append("<ColumnDefinition Width='*' MinWidth='200'/>");
        foreach (var c in tab.Cols) cols.Append($"<ColumnDefinition Width='{c.Width.ToString(CultureInfo.InvariantCulture)}'/>");
        var xaml = new StringBuilder("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Grid Height='26' Background='Transparent'><Grid.ColumnDefinitions>");
        xaml.Append(cols).Append("</Grid.ColumnDefinitions>");
        xaml.Append("<StackPanel Orientation='Horizontal' Margin='14,0,0,0'><Image Width='16' Height='16' Margin='0,0,8,0' Source='{Binding Icon}'/><TextBlock Text='{Binding Name}' VerticalAlignment='Center' TextTrimming='CharacterEllipsis'/></StackPanel>");
        for (int i = 0; i < tab.Cols.Length; i++)
            xaml.Append($"<TextBlock Grid.Column='{i + 1}' Text='{{Binding Cells[{i}]}}' HorizontalAlignment='Right' VerticalAlignment='Center' Margin='0,0,14,0'/>");
        xaml.Append("</Grid></DataTemplate>");
        _list.ItemTemplate = (DataTemplate)XamlReader.Parse(xaml.ToString());

        _header.Children.Clear();
        _header.ColumnDefinitions.Clear();
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 });
        foreach (var c in tab.Cols) _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(c.Width) });
        AddHeaderCell(0, "Process Name", false);
        for (int i = 0; i < tab.Cols.Length; i++) AddHeaderCell(i + 1, tab.Cols[i].Title, true);
        _header.Margin = new Thickness(0, 0, 8, 0);   // keeps the header over the columns when the list has a scroll bar

        ResetGraph();
        foreach (var row in _items) UpdateCells(row);
        Sort();
        UpdateBottom();
    }

    private void AddHeaderCell(int index, string title, bool right)
    {
        var text = new TextBlock { Text = Loc.T(title) + (index - 1 == _sortCol && right || index == 0 && _sortCol == -1 ? (_desc ? "  ▾" : "  ▴") : ""), FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                                   VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(index == 0 ? 14 : 0, 0, 14, 0),
                                   HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left, Opacity = 0.8 };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        var cell = new Border { Height = 26, Background = Brushes.Transparent, Child = text, Cursor = Cursors.Hand, Tag = "nodrag",
                                BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Soft(0.15, 0.12) };
        int col = index - 1;   // -1 = the name
        cell.MouseLeftButtonUp += (_, _) =>
        {
            if (_sortCol == col) _desc = !_desc; else { _sortCol = col; _desc = col >= 0; }
            SelectSortOnly();
        };
        Grid.SetColumn(cell, index);
        _header.Children.Add(cell);
    }

    private void SelectSortOnly()
    {
        // rebuild the header so the arrow moves
        var tab = _tab;
        int col = _sortCol; bool desc = _desc;
        SelectTab(tab);
        _sortCol = col; _desc = desc;
        _header.Children.Clear();
        AddHeaderCell(0, "Process Name", false);
        for (int i = 0; i < tab.Cols.Length; i++) AddHeaderCell(i + 1, tab.Cols[i].Title, true);
        Sort();
    }

    private sealed class RowComparer : System.Collections.IComparer
    {
        private readonly int _col; private readonly bool _desc; private readonly TabDef _tab;
        public RowComparer(TabDef tab, int col, bool desc) { _tab = tab; _col = col; _desc = desc; }
        public int Compare(object x, object y)
        {
            var a = (ProcRow)x; var b = (ProcRow)y;
            int r = _col < 0 ? string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase)
                             : _tab.Cols[_col].Key(a).CompareTo(_tab.Cols[_col].Key(b));
            if (r == 0) r = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            return _desc ? -r : r;
        }
    }

    private void Sort() => _view.CustomSort = new RowComparer(_tab, _sortCol, _desc);

    private bool Matches(ProcRow r)
    {
        string q = _search.Text?.Trim();
        return string.IsNullOrEmpty(q) || r.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || r.Pid.ToString() == q;
    }

    private void UpdateCells(ProcRow row)
    {
        var cells = new string[_tab.Cols.Length];
        for (int i = 0; i < cells.Length; i++) cells[i] = _tab.Cols[i].Text(row);
        row.SetCells(cells);
    }

    // ---------------------------------------------------------------- sampling
    private sealed record Snapshot(List<ProcSample> Processes, (long Idle, long Kernel, long User) Cpu, MemoryInfo Memory, NetTotals Net,
                                   Dictionary<int, (int Established, int Listening)> Tcp, GpuInfo Gpu, DateTime At);

    private async void Tick()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var snap = await Task.Run(() => new Snapshot(SystemProcesses.Read(), SystemProcesses.CpuTimes(), SystemProcesses.Memory(),
                                                          SystemProcesses.Network(), SystemProcesses.TcpByProcess(), _gpu.Read(), DateTime.UtcNow));
            Apply(snap);
        }
        catch { }
        finally { _busy = false; }
    }

    private void Apply(Snapshot s)
    {
        double dt = _havePrev ? Math.Max(0.2, (s.At - _prevAt).TotalSeconds) : 0;
        var seen = new HashSet<int>();
        double energySum = 0, readRate = 0, writeRate = 0;

        foreach (var p in s.Processes)
        {
            if (p.Pid == 0) continue;   // "System Idle Process" is the CPU doing nothing: it would sit at the top of the list with the unused cores
            seen.Add(p.Pid);
            if (!_rows.TryGetValue(p.Pid, out var row))
            {
                row = new ProcRow { Pid = p.Pid, Name = p.Name };
                if (p.Pid > 4) row.Path = Win32.GetProcessPath((uint)p.Pid);
                _rows[p.Pid] = row;
                _items.Add(row);
                LoadIcon(row);
            }
            row.Name = p.Pid == 0 ? "System Idle Process" : p.Name;
            row.Threads = p.Threads; row.Handles = p.Handles;
            row.Mem = p.PrivateWs > 0 ? p.PrivateWs : p.WorkingSet; row.RealMem = p.WorkingSet; row.Commit = p.Commit;
            row.CpuTime100ns = p.Cpu100ns; row.ReadBytes = p.ReadBytes; row.WriteBytes = p.WriteBytes; row.ReadOps = p.ReadOps; row.WriteOps = p.WriteOps;
            if (s.Tcp.TryGetValue(p.Pid, out var tcp)) { row.Established = tcp.Established; row.Listening = tcp.Listening; } else { row.Established = 0; row.Listening = 0; }

            if (_havePrev && _prev.TryGetValue(p.Pid, out var old) && p.Pid != 0)
            {
                row.Cpu = Math.Max(0, (p.Cpu100ns - old.Cpu100ns) / (dt * 1e7) * 100);
                double rr = Math.Max(0, p.ReadBytes - old.ReadBytes) / dt, wr = Math.Max(0, p.WriteBytes - old.WriteBytes) / dt;
                readRate += rr; writeRate += wr;
                row.Energy = row.Cpu + (rr + wr) / (1024 * 1024) * 1.5;
                row.EnergyAvg = row.EnergyAvg * 0.9 + row.Energy * 0.1;
                energySum += row.Energy;
            }
            else if (p.Pid == 0 && _havePrev && _prev.TryGetValue(0, out var idle0))
            {
                row.Cpu = Math.Max(0, (p.Cpu100ns - idle0.Cpu100ns) / (dt * 1e7) * 100);
            }
            if (s.Gpu.Busy.TryGetValue(p.Pid, out var busy)) { row.Gpu = busy.Percent; row.GpuEngine = busy.Engine; } else { row.Gpu = 0; row.GpuEngine = ""; }
            if (s.Gpu.Memory.TryGetValue(p.Pid, out var gm)) { row.GpuMem = gm.Dedicated; row.GpuShared = gm.Shared; } else { row.GpuMem = 0; row.GpuShared = 0; }
            UpdateCells(row);
        }
        foreach (var pid in _rows.Keys.Where(k => !seen.Contains(k)).ToList()) { _items.Remove(_rows[pid]); _rows.Remove(pid); }

        // machine-wide numbers
        _mem = s.Memory; _net = s.Net;
        _gpuTotal = s.Gpu.Total; _gpuDedicated = s.Gpu.DedicatedUsed; _gpuShared = s.Gpu.SharedUsed;
        if (_havePrev)
        {
            long dTotal = (s.Cpu.Kernel + s.Cpu.User) - (_prevCpu.Kernel + _prevCpu.User);
            if (dTotal > 0)
            {
                long dIdle = s.Cpu.Idle - _prevCpu.Idle, dUser = s.Cpu.User - _prevCpu.User, dKernel = s.Cpu.Kernel - _prevCpu.Kernel;
                _cpuIdle = 100.0 * dIdle / dTotal; _cpuUser = 100.0 * dUser / dTotal; _cpuSystem = Math.Max(0, 100.0 * (dKernel - dIdle) / dTotal);
            }
            _netInRate = Math.Max(0, s.Net.BytesIn - _prevNet.BytesIn) / dt; _netOutRate = Math.Max(0, s.Net.BytesOut - _prevNet.BytesOut) / dt;
            _diskReadRate = readRate; _diskWriteRate = writeRate;
            _diskRead += (long)(readRate * dt); _diskWritten += (long)(writeRate * dt);
            _energySum = energySum;
            _graph.Add(_tab.Name switch
            {
                "CPU" => new[] { _cpuSystem, _cpuUser },
                "GPU" => new[] { _gpuTotal },
                "Memory" => new[] { 100.0 * (_mem.PhysicalTotal - _mem.PhysicalAvailable) / Math.Max(1, _mem.PhysicalTotal) },
                "Energy" => new[] { _energySum },
                "Disk" => new[] { _diskReadRate, _diskWriteRate },
                _ => new[] { _netInRate, _netOutRate },
            });
        }
        _prev = s.Processes.ToDictionary(p => p.Pid);
        _prevAt = s.At; _prevCpu = s.Cpu; _prevNet = s.Net; _havePrev = true;

        _view.Refresh();
        UpdateBottom();
    }

    private static void LoadIcon(ProcRow row)
    {
        string path = row.Path;
        if (string.IsNullOrEmpty(path)) return;
        var cached = ShellIcons.TryGetCached(path, 32);
        if (cached != null) { row.Icon = cached; return; }
        _ = ShellIcons.GetAsync(path, 32).ContinueWith(t =>
        {
            if (t.Status == TaskStatus.RanToCompletion && t.Result != null) Application.Current?.Dispatcher.BeginInvoke(() => row.Icon = t.Result);
        });
    }

    // ---------------------------------------------------------------- actions
    private ProcRow Selected => _list.SelectedItem as ProcRow;

    private void QuitSelected()
    {
        var row = Selected;
        if (row == null) return;
        if (row.Pid <= 4) { MessageBox.Show(Loc.T("This is part of Windows and cannot be quit."), Loc.T("Activity Monitor"), MessageBoxButton.OK, MessageBoxImage.Information); return; }

        var answer = AskQuit(row);
        if (answer == QuitChoice.Cancel) return;
        try
        {
            using var proc = Process.GetProcessById(row.Pid);
            if (answer == QuitChoice.Quit && proc.MainWindowHandle != IntPtr.Zero) { proc.CloseMainWindow(); return; }
            proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
        {
            MessageBox.Show(Loc.F("\"{0}\" could not be quit: {1}\n\nPrograms that run as administrator can only be quit by an administrator.", row.Name, ex.Message),
                            Loc.T("Activity Monitor"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private enum QuitChoice { Quit, ForceQuit, Cancel }

    private QuitChoice AskQuit(ProcRow row)
    {
        var result = QuitChoice.Cancel;
        var dialog = new Window
        {
            Title = "Activity Monitor", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Background = new SolidColorBrush(Dark ? Color.FromRgb(0x2B, 0x2B, 0x2E) : Color.FromRgb(0xF3, 0xF3, 0xF5)),
        };
        dialog.SetResourceReference(Window.ForegroundProperty, "Brush.Text");
        var stack = new StackPanel { Margin = new Thickness(24), MinWidth = 340 };
        stack.Children.Add(new TextBlock { Text = $"Are you sure you want to quit this process?", FontWeight = FontWeights.SemiBold, FontSize = 14 });
        stack.Children.Add(new TextBlock { Text = $"\"{row.Name}\" (PID {row.Pid})", Margin = new Thickness(0, 6, 0, 4), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = "Force Quit ends it at once; any unsaved work in it is lost.", Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        Button Make(string text, QuitChoice choice, bool isDefault = false)
        {
            var b = new Button { Content = text, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0), IsDefault = isDefault, IsCancel = choice == QuitChoice.Cancel };
            b.Click += (_, _) => { result = choice; dialog.Close(); };
            return b;
        }
        buttons.Children.Add(Make("Cancel", QuitChoice.Cancel));
        buttons.Children.Add(Make("Force Quit", QuitChoice.ForceQuit));
        buttons.Children.Add(Make("Quit", QuitChoice.Quit, true));
        stack.Children.Add(buttons);
        dialog.Content = stack;
        dialog.ShowDialog();
        return result;
    }

    private void InspectSelected()
    {
        var row = Selected;
        if (row == null) return;
        var sb = new StringBuilder();
        sb.AppendLine(row.Name).AppendLine();
        sb.AppendLine(Loc.F("Process ID:  {0}", row.Pid));
        if (!string.IsNullOrEmpty(row.Path)) sb.AppendLine(Loc.F("Path:  {0}", row.Path));
        sb.AppendLine(Loc.F("CPU:  {0:0.0}%   (CPU time {1})", row.Cpu, Time(row.CpuTime100ns)));
        sb.AppendLine(Loc.F("Memory:  {0}   (working set {1}, commit {2})", Bytes(row.Mem), Bytes(row.RealMem), Bytes(row.Commit)));
        sb.AppendLine(Loc.F("Threads:  {0}     Handles:  {1}", row.Threads, row.Handles));
        sb.AppendLine(Loc.F("Disk:  {0} read, {1} written", Bytes(row.ReadBytes), Bytes(row.WriteBytes)));
        sb.AppendLine(Loc.F("Network:  {0} connections, {1} listening ports", row.Established, row.Listening));
        MessageBox.Show(sb.ToString(), Loc.T("Activity Monitor"), MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
