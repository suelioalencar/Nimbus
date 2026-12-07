using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;
using Nimbus.Themes;
using Forms = System.Windows.Forms;

namespace Nimbus.Dock;

/// <summary>The dock: pinned + running apps, Downloads and Recycle Bin, with magnification and bounce.</summary>
public partial class DockWindow : OverlayWindow
{
    private enum Kind { App, Separator, Downloads, Trash, AllApps, MissionControl, Window }

    private sealed class Item
    {
        public Kind Kind;
        public string Key;
        public string Name;
        public PinnedApp Pin;
        public RunningApp Running;
        public string LaunchTarget; // for background apps that are not pinned
        public string IconSource;
        public ItemView View;
        public double Size;
        public double Velocity; // for the spring that drives Size
        public double X;          // the slot this item belongs in
        public double ShownX = double.NaN;   // where it is drawn: slides to the slot, or follows the pointer while dragged
        public double ShownY = double.NaN;   // vertical drawn position when Dock is Left/Right
        public double SlideV;     // speed of that slide
        public double Top;
        public double Aspect = 1;   // width / height of the slot when laid out horizontally (1 for icons, ~1.6 for window tiles)
        public IntPtr Hwnd;         // Kind.Window: the window this tile shows
        public bool Minimized;
    }

    private sealed class ItemView
    {
        public Grid Root;
        public Image Image;
        public TranslateTransform Bounce;
        public Ellipse Dot;
        public Rectangle Line; // separators only
        // window tiles only
        public Border Card;
        public Image Badge, Fallback;
        public double LastW, LastH;
        public bool Active;
    }

    // Dragging an icon to rearrange: it follows the pointer while the others slide out of its way (like macOS).
    private string _dragKey;
    private double _dragGrab, _dragPointerX, _dragPointerY;
    private DateTime _slideUntil = DateTime.MinValue;

    private const double Pad = 6;
    private const double EdgeMargin = 6;
    private const double DotSpace = 5;
    private const double TipRoom = 44;
    private const double VerticalTipRoom = 180;
    private const string TrashParsingName = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    private static readonly string DownloadsPath =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private readonly Forms.Screen _screen;
    private static double ConfiguredRadius => SettingsStore.Current.DockCornerRadius;
    // Windows rounds the blur by a fixed 8 DIP and cannot clip it to another shape, so the blur only fits the default plate
    // (or Full-Edge mode where corners are square).
    private static bool BlurFitsRadius => ConfiguredRadius < 0 || S.DockFullEdge;
    private readonly DockBackdropWindow _backdrop = Backdrop.BlurAvailable && BlurFitsRadius ? new DockBackdropWindow(!S.DockFullEdge) : null;
    private readonly Dictionary<string, ItemView> _views = new();
    private List<Item> _items = new();
    private AppBar _appBar;

    private bool _mouseInside;
    private double _mouseX, _mouseY;
    private DateTime _lastInside = DateTime.MinValue;
    private bool _menuOpen;
    private Item _hovered;
    private WindowPreviewPopup _preview;
    private Item _previewFor;
    private DateTime _hoverSince = DateTime.MinValue, _previewLeftAt = DateTime.MinValue;
    private bool _rendering;
    private DateTime _animateUntil;
    private bool _concealed;
    private bool _fullScreenHidden;
    private const double RevealBandDip = 8;
    private double _scale = 1;
    private int _winLeftPx, _winTopPx;
    private long _trashCount = -1;

    private readonly DispatcherTimer _edgeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _slowTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private static AppSettings S => SettingsStore.Current;
    private string Edge => S.DockPosition ?? "Right";
    private bool IsVertical => Edge is "Right" or "Left";
    private bool IsRight => Edge == "Right";
    private bool IsLeft => Edge == "Left";
    private bool IsFullEdge => S.DockFullEdge;

    private static double IconSize => Math.Clamp(S.DockIconSize, 24, 128);
    private static double MagSize => S.DockMagnification ? Math.Clamp(Math.Max(S.DockMagnifiedSize, IconSize), 24, 160) : IconSize;
    private static double Gap => Math.Round(IconSize * 0.14);
    private static double PlateThickness => IconSize + Pad * 2 + DotSpace;
    private double WindowHeightDip => MagSize + Pad * 2 + DotSpace + (IsFullEdge ? 0 : EdgeMargin) + TipRoom;
    private double WindowThicknessDip => (IsFullEdge && !S.DockMagnification ? PlateThickness : MagSize + Pad * 2 + DotSpace)
                                         + (IsFullEdge ? 0 : EdgeMargin) + VerticalTipRoom;
    private double ConcealOffset => PlateThickness + (IsFullEdge ? 0 : EdgeMargin) + 12;

    public DockWindow(Forms.Screen screen)
    {
        _screen = screen;
        InitializeComponent();
        Action reloadIcons = () => Dispatcher.BeginInvoke(() =>
        {
            foreach (var i in _items)
            {
                if (i.Kind == Kind.AllApps && i.View?.Image != null) i.View.Image.Source = AllAppsPicture();
                else if (i.Kind == Kind.Trash && i.View?.Image != null) LoadIconAsync(i.View.Image, TrashParsingName, useCache: false);
            }
            foreach (var i in _items)
                if (i.View?.Image != null && i.IconSource != null && i.Kind is Kind.App or Kind.Downloads)
                    LoadIconAsync(i.View.Image, AppCatalog.Instance.IconFor(i.IconSource));
            ReloadTileIcons();
        });
        MacIcons.IconsChanged += reloadIcons;
        Closed += (_, _) => MacIcons.IconsChanged -= reloadIcons;

        MouseMove += OnMouseMove;
        MouseLeave += OnMouseLeave;
        // Files dragged from File Explorer (or the Downloads stack) can be dropped on Dock items.
        AllowDrop = true;
        DragEnter += OnDragOver;
        DragOver += OnDragOver;
        DragLeave += OnDragLeave;
        Drop += OnDrop;
        Loaded += OnLoaded;
        Closed += OnClosed;
        _edgeTimer.Tick += (_, _) => EdgeTick();
        _slowTimer.Tick += (_, _) => SlowTick();
        ThemeManager.ThemeChanged += OnThemeChanged;
        if (_backdrop == null && Backdrop.BlurAvailable)
        {
            // A chosen corner radius: no blur window behind the plate, so the plate is the glass itself (see ThemeManager).
            Plate.SetResourceReference(Border.BackgroundProperty, "Brush.DockPlateGlass");
        }
    }

    /// <summary>Shows the blurred backdrop and the dock above it.</summary>
    public void ShowDock()
    {
        if (_backdrop != null)
        {
            _backdrop.Show();
            Owner = _backdrop; // owned windows always stay above their owner
        }
        Show();
    }

    private int GetTopBarPx(double scale) =>
        S.MenuBarEnabled ? (int)Math.Ceiling(MenuBar.MenuBarWindow.BarHeight * scale) : 0;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        uint edge = IsRight ? Win32.ABE_RIGHT : IsLeft ? Win32.ABE_LEFT : Win32.ABE_BOTTOM;
        _appBar = new AppBar(this, edge,
            () =>
            {
                double s = Win32.GetScaleForScreen(_screen);
                int topOffset = IsVertical ? GetTopBarPx(s) : 0;
                return new Win32.RECT(_screen.Bounds.Left, _screen.Bounds.Top + topOffset, _screen.Bounds.Right, _screen.Bounds.Bottom);
            },
            () => (int)Math.Ceiling((PlateThickness + (IsFullEdge ? 0 : EdgeMargin)) * Win32.GetScaleForScreen(_screen)))
        {
            ReserveSpace = !S.DockAutoHide,
            PositionWindow = PositionFromReservedRect,
        };
        _appBar.FullScreenChanged += _ => SlowTick();
        _appBar.Attach();

        if (S.DockAutoHide)
        {
            _concealed = true;
            if (IsRight) HideOffset.X = ConcealOffset;
            else if (IsLeft) HideOffset.X = -ConcealOffset;
            else HideOffset.Y = ConcealOffset;
        }

        WindowTracker.Instance.AppsChanged += RebuildItems;
        WindowTracker.Instance.ForegroundChanged += OnForegroundForTiles;
        RebuildItems();
        _edgeTimer.Interval = Efficiency.Interval(Poll.DockEdge);
        _edgeTimer.Start();
        _slowTimer.Start();
        SlowTick();
        Efficiency.Changed += OnEfficiencyChanged;
    }

    private void OnEfficiencyChanged() => _edgeTimer.Interval = Efficiency.Interval(Poll.DockEdge);

    private void OnClosed(object sender, EventArgs e)
    {
        Efficiency.Changed -= OnEfficiencyChanged;
        WindowTracker.Instance.AppsChanged -= RebuildItems;
        WindowTracker.Instance.ForegroundChanged -= OnForegroundForTiles;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        StopRendering();
        _edgeTimer.Stop();
        _slowTimer.Stop();
        ClosePreview();
        _appBar?.Dispose();
        _backdrop?.Close();
    }

    private bool _tilesDark = ThemeManager.IsDark;   // the theme the icon tiles were last drawn for

    private void OnThemeChanged() => Dispatcher.BeginInvoke(() =>
    {
        foreach (var v in _views.Values)
        {
            v.Dot?.SetResourceReference(Shape.FillProperty, "Brush.DockIndicator");
        }
        // Icon tiles are drawn dark in the dark theme (and light in the light one): redraw them.
        if (_tilesDark == ThemeManager.IsDark) return;
        _tilesDark = ThemeManager.IsDark;
        ShellIcons.InvalidateAll();
        foreach (var i in _items)
        {
            if (i.View?.Image == null) continue;
            if (i.Kind == Kind.AllApps) i.View.Image.Source = AllAppsPicture();
            else if (i.Kind == Kind.Trash) LoadIconAsync(i.View.Image, TrashParsingName, useCache: false);
            else if (i.IconSource != null && i.Kind is Kind.App or Kind.Downloads)
                LoadIconAsync(i.View.Image, AppCatalog.Instance.IconFor(i.IconSource));
        }
        ReloadTileIcons();
    });

    // ===================== placement =====================
    private void PositionFromReservedRect(Win32.RECT rc)
    {
        _scale = Win32.GetScaleForScreen(_screen);
        if (IsVertical)
        {
            int top = _screen.Bounds.Top + GetTopBarPx(_scale);
            int hPx = Math.Max(1, _screen.Bounds.Bottom - top);
            double winW = WindowThicknessDip;
            int wPx = (int)Math.Ceiling(winW * _scale);
            int xPx = IsRight
                ? (S.DockAutoHide ? _screen.Bounds.Right : rc.Right) - wPx
                : (S.DockAutoHide ? _screen.Bounds.Left : rc.Left);
            _winLeftPx = xPx;
            _winTopPx = top;
            PlacePx(_winLeftPx, _winTopPx, wPx, hPx);
            Width = winW;
            Height = hPx / _scale;
        }
        else
        {
            int h = (int)Math.Ceiling(WindowHeightDip * _scale);
            int bottom = S.DockAutoHide ? _screen.Bounds.Bottom : rc.Bottom;
            _winLeftPx = _screen.Bounds.Left;
            _winTopPx = bottom - h;
            PlacePx(_winLeftPx, _winTopPx, _screen.Bounds.Width, h);
            Width = _screen.Bounds.Width / _scale;
            Height = WindowHeightDip;
        }
        Layout(false);
    }

    // ===================== items =====================
    /// <summary>The Dock's lowest window, so other topmost windows (the close/minimise animation) can sit just below it. Zero when hidden.</summary>
    public IntPtr ZAnchor()
    {
        try
        {
            if (_backdrop != null && _backdrop.IsVisible && _backdrop.Handle != IntPtr.Zero) return _backdrop.Handle;
            if (IsVisible && Handle != IntPtr.Zero) return Handle;
        }
        catch { }
        return IntPtr.Zero;
    }

    /// <summary>Screen position and visible width (pixels) of a window's Dock icon, for a minimised window to fly into.</summary>
    public bool TryGetIconCenter(IntPtr hwnd, out System.Windows.Point center, out double iconWidthPx)
    {
        center = default;
        iconWidthPx = 0;
        try
        {
            if (!IsVisible) return false;
            foreach (var it in _items)
            {
                // A window with its own tile flies into that tile.
                if (it.Kind != Kind.Window || it.Hwnd != hwnd || it.View?.Root == null || it.View.Root.ActualWidth <= 0) continue;
                center = it.View.Root.PointToScreen(new System.Windows.Point(it.View.Root.ActualWidth / 2, it.View.Root.ActualHeight / 2));
                iconWidthPx = Math.Max(20, it.View.Root.ActualWidth * _scale * 0.9);
                return true;
            }
            foreach (var it in _items)
            {
                if (it.Kind == Kind.Window) continue;
                if (it.Running == null || it.View?.Root == null || !it.Running.Windows.Any(w => w.Hwnd == hwnd)) continue;
                var root = it.View.Root;
                if (root.ActualWidth <= 0) return false;
                center = root.PointToScreen(new System.Windows.Point(root.ActualWidth / 2, root.ActualHeight / 2));
                iconWidthPx = Math.Max(20, it.Size * _scale * 0.72);   // the icon itself, narrower than its slot
                return true;
            }
        }
        catch { }
        return false;
    }

    private Dictionary<string, PinnedApp> _lastExtras = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Remembers unpinned apps that were just closed (macOS "recent apps") and returns the ones to show.</summary>
    private List<PinnedApp> UpdateRecentApps(List<RunningApp> extras)
    {
        var now = new Dictionary<string, PinnedApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in extras)
        {
            string target = !string.IsNullOrEmpty(a.Aumid) ? @"shell:AppsFolder\" + a.Aumid : a.ExePath;
            if (string.IsNullOrEmpty(target)) continue;
            now[target] = new PinnedApp { Name = a.Name, Target = target, ExePath = a.ExePath };
        }
        S.DockRecentApps ??= new List<PinnedApp>();
        bool changed = false;
        foreach (var (target, app) in _lastExtras)
        {
            if (now.ContainsKey(target)) continue;
            S.DockRecentApps.RemoveAll(r => string.Equals(r.Target, target, StringComparison.OrdinalIgnoreCase));
            S.DockRecentApps.Insert(0, app);
            changed = true;
        }
        int max = Math.Clamp(S.DockRecentAppsCount, 0, 10);
        if (S.DockRecentApps.Count > max) { S.DockRecentApps.RemoveRange(max, S.DockRecentApps.Count - max); changed = true; }
        _lastExtras = now;
        if (changed) { try { SettingsStore.Save(raiseEvent: false); } catch { } }

        if (!S.DockShowRecentApps) return new List<PinnedApp>();
        var pinned = new HashSet<string>((S.PinnedApps ?? new()).Select(p => p.Target ?? ""), StringComparer.OrdinalIgnoreCase);
        return S.DockRecentApps.Where(r => !now.ContainsKey(r.Target) && !pinned.Contains(r.Target)).ToList();
    }

    public void RebuildItems()
    {
        var apps = WindowTracker.Instance.Apps;
        var used = new HashSet<RunningApp>();
        var list = new List<Item>();

        foreach (var pin in S.PinnedApps ?? new List<PinnedApp>())
        {
            var run = apps.FirstOrDefault(a => !used.Contains(a) && WindowTracker.Matches(pin, a));
            if (run != null) used.Add(run);
            list.Add(new Item { Kind = Kind.App, Key = "pin:" + pin.Target, Name = DisplayName(pin), Pin = pin, Running = run, IconSource = pin.Target });
        }
        if (S.DockShowAllApps)
            list.Insert(Math.Min(1, list.Count), new Item { Kind = Kind.AllApps, Key = "allapps", Name = "All Apps" });
        if (S.DockShowMissionControl)
            list.Insert(Math.Min(S.DockShowAllApps ? 2 : 1, list.Count), new Item { Kind = Kind.MissionControl, Key = "missioncontrol", Name = "Mission Control" });

        // Open windows as live thumbnails (macOS-style): one tile per window, pinned apps' windows included.
        bool thumbs = S.DockWindowThumbnails;
        var extras = apps.Where(a => !used.Contains(a)).ToList();
        var recents = S.DockShowRunningApps ? UpdateRecentApps(extras) : new List<PinnedApp>();
        var tiles = thumbs ? BuildTileItems(apps, list, extras, recents.Count) : new List<Item>();
        bool showExtras = S.DockShowRunningApps && !thumbs;
        if (tiles.Count > 0 || (showExtras && extras.Count > 0) || recents.Count > 0)
        {
            list.Add(new Item { Kind = Kind.Separator, Key = "sep:running" });
            list.AddRange(tiles);
            if (showExtras)
                foreach (var a in extras)
                    list.Add(new Item { Kind = Kind.App, Key = "run:" + a.Key, Name = a.Name, Running = a, IconSource = a.IconSource });
            foreach (var r in recents)
                list.Add(new Item { Kind = Kind.App, Key = "recent:" + r.Target, Name = r.Name, LaunchTarget = r.Target, IconSource = r.Target });
        }

        list.Add(new Item { Kind = Kind.Separator, Key = "sep:system" });
        list.Add(new Item { Kind = Kind.Downloads, Key = "downloads", Name = "Downloads", IconSource = DownloadsPath });
        list.Add(new Item { Kind = Kind.Trash, Key = "trash", Name = "Recycle Bin", IconSource = TrashParsingName });

        var old = _items.ToDictionary(i => i.Key, i => i);
        IconLayer.Children.Clear();
        foreach (var it in list)
        {
            it.Size = old.TryGetValue(it.Key, out var o) ? o.Size : IconSize;
            it.View = GetView(it);
            if (it.View.Line != null) IconLayer.Children.Add(it.View.Line);
            else
            {
                IconLayer.Children.Add(it.View.Root);
                IconLayer.Children.Add(it.View.Dot);
                // The dot means "open on this desktop right now": the app has a window here. A program that only runs in the
                // background (closed to the tray) or has its windows on another desktop gets no dot.
                it.View.Dot.Visibility = it.Kind != Kind.Window && it.Running != null && it.Running.Windows.Count > 0 ? Visibility.Visible : Visibility.Hidden;
                if (it.Kind == Kind.Window) ApplyTileState(it);
            }
        }

        // Forget views of items that disappeared.
        foreach (var k in _views.Keys.Except(list.Select(i => i.Key)).ToList()) _views.Remove(k);

        _items = list;
        UpdateTileHighlights();
        PruneThumbnails();
        Layout(false);
        RefreshThumbnails();
    }

    /// <summary>The slot's length along the Dock's axis. Window tiles are wider than tall; on a vertical Dock the aspect applies across the axis.</summary>
    private double Along(Item it) => IsVertical ? it.Size / it.Aspect : it.Size * it.Aspect;

    private Item ItemAtY(double y) =>
        _items.FirstOrDefault(i => i.Kind != Kind.Separator && y >= i.Top - Gap / 2 && y < i.Top + Along(i) + Gap / 2);

    /// <summary>Moves a pinned app to where the pointer is while dragging it along the Dock.</summary>
    private void ReorderPinned(string key, double coord)
    {
        var cur = _items.FirstOrDefault(i => i.Key == key);
        var target = IsVertical ? ItemAtY(coord) : ItemAtX(coord);
        if (cur == null || target == null || target == cur || target.Kind != Kind.App || target.Pin == null) return;
        int from = _items.IndexOf(cur), to = _items.IndexOf(target);
        _items.RemoveAt(from);
        _items.Insert(to, cur);
        S.PinnedApps = _items.Where(i => i.Kind == Kind.App && i.Pin != null).Select(i => i.Pin).ToList();
        StartRendering(0.8);   // the render loop slides the others into their new places
    }

    private ItemView GetView(Item it)
    {
        if (_views.TryGetValue(it.Key, out var v)) return v;

        if (it.Kind == Kind.Separator)
        {
            var line = new Rectangle { Width = 1, IsHitTestVisible = false };
            line.SetResourceReference(Shape.FillProperty, "Brush.Separator");
            v = new ItemView { Line = line };
        }
        else
        {
            var bounce = new TranslateTransform();
            var img = new Image { Stretch = Stretch.Uniform, RenderTransform = bounce };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            var root = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Arrow };
            var dot = new Ellipse { Width = 3, Height = 3, IsHitTestVisible = false };
            dot.SetResourceReference(Shape.FillProperty, "Brush.DockIndicator");
            v = new ItemView { Root = root, Image = img, Bounce = bounce, Dot = dot };
            if (it.Kind == Kind.Window) BuildTileView(v, it);
            else root.Children.Add(img);

            string key = it.Key;
            Point? downAt = null;
            bool dragging = false;
            root.MouseLeftButtonDown += (_, e) => { img.Opacity = 0.65; downAt = e.GetPosition(Surface); e.Handled = true; };
            root.MouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || downAt == null) return;
                var pos = e.GetPosition(Surface);
                double axisPos = IsVertical ? pos.Y : pos.X;
                double axisDown = IsVertical ? downAt.Value.Y : downAt.Value.X;
                if (!dragging)
                {
                    if (Math.Abs(axisPos - axisDown) < 8) return;
                    var me = _items.FirstOrDefault(i => i.Key == key);
                    if (me?.Kind != Kind.App || me.Pin == null) { downAt = null; return; } // only pinned apps can be moved
                    dragging = true;
                    root.CaptureMouse();
                    img.Opacity = 0.92;
                    _dragKey = key;
                    double curSlot = IsVertical
                        ? (!double.IsNaN(me.ShownY) ? me.ShownY : me.Top)
                        : (!double.IsNaN(me.ShownX) ? me.ShownX : me.X);
                    _dragGrab = axisPos - curSlot;
                    ClosePreview();
                }
                _dragPointerX = pos.X;
                _dragPointerY = pos.Y;
                var dragged = _items.FirstOrDefault(i => i.Key == key);
                ReorderPinned(key, axisPos - _dragGrab + (dragged != null ? Along(dragged) : IconSize) / 2);
                StartRendering(0.6);
            };
            root.MouseLeftButtonUp += (_, e) =>
            {
                img.Opacity = 1;
                downAt = null;
                e.Handled = true;
                if (dragging)
                {
                    dragging = false;
                    _dragKey = null;   // it settles into its slot
                    _slideUntil = DateTime.Now.AddMilliseconds(450);
                    root.ReleaseMouseCapture();
                    SettingsStore.Save(raiseEvent: false);
                    StartRendering(0.8);
                    return;
                }
                var cur = _items.FirstOrDefault(i => i.Key == key);
                if (cur != null) Activate(cur);
            };
            root.LostMouseCapture += (_, _) => { if (dragging) { dragging = false; _dragKey = null; _slideUntil = DateTime.Now.AddMilliseconds(450); img.Opacity = 1; SettingsStore.Save(raiseEvent: false); StartRendering(0.8); } };
            root.MouseLeave += (_, _) => { if (!dragging) img.Opacity = 1; };
            root.MouseRightButtonUp += (_, e) =>
            {
                var cur = _items.FirstOrDefault(i => i.Key == key);
                if (cur != null) ShowItemMenu(cur, root);
                e.Handled = true;
            };
            root.MouseDown += (_, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                var cur = _items.FirstOrDefault(i => i.Key == key);
                if (cur != null) LaunchNew(cur);
            };

            if (it.Kind == Kind.AllApps) img.Source = AllAppsPicture();
            else if (it.Kind == Kind.MissionControl) img.Source = AllApps.MissionControlIcon.Create();
            else if (it.Kind == Kind.Window && !string.IsNullOrEmpty(it.IconSource))
            {
                // it.View is not set yet here: load straight into this view's badge and fallback.
                string tileIcon = AppCatalog.Instance.IconFor(it.IconSource);
                if (v.Badge != null) LoadIconAsync(v.Badge, tileIcon);
                if (v.Fallback != null) LoadIconAsync(v.Fallback, tileIcon);
            }
            else LoadIconAsync(img, AppCatalog.Instance.IconFor(it.IconSource)); // link-style apps (Steam games) have separate icon files
        }
        _views[it.Key] = v;
        return v;
    }

    /// <summary>The All Apps icon: the Dock's own drawing, or the WhiteSur picture when that style is chosen for it.</summary>
    private static ImageSource AllAppsPicture()
    {
        try
        {
            string picked = MacIcons.OverrideFor(IconStyles.AllAppsKey);
            string chosen = picked ?? (IconStyles.StyleFor(IconStyles.AllAppsKey) is IconStyles.WhiteSur or IconStyles.Mixed ? WhiteSurIcons.FileFor(IconStyles.AllAppsKey) : null);
            if (chosen != null)
            {
                string file = chosen;
                if (file != null)
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit(); bmp.UriSource = new Uri(file); bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze();
                    return ShellIcons.Normalize(bmp);
                }
            }
        }
        catch { }
        return AllApps.AllAppsIcon.Create();
    }

    private static void LoadIconAsync(Image img, string source, bool useCache = true)
    {
        ShellIcons.LoadInto(img, source, ShellIcons.PixelsFor(S.DockMagnifiedSize * 1.25), useCache);
    }

    // ===================== layout & magnification =====================
    private void StartRendering(double forSeconds = 0)
    {
        if (forSeconds > 0) _animateUntil = DateTime.Now.AddSeconds(forSeconds);
        if (_rendering) return;
        _rendering = true;
        _lastFrameTicks = 0;
        CompositionTarget.Rendering += OnRender;
    }

    private void StopRendering()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnRender;
    }

    private long _lastFrameTicks;
    private double _frameSeconds = 1 / 60.0;

    private void OnRender(object sender, EventArgs e)
    {
        // The icons ease toward their size by an amount of time, not "per frame", so the magnification feels the same on any display.
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _frameSeconds = _lastFrameTicks == 0 ? 1 / 60.0 : Math.Clamp((now - _lastFrameTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.001, 0.05);
        _lastFrameTicks = now;
        bool settled = Layout(true);
        if (settled && !_mouseInside && DateTime.Now > _animateUntil) StopRendering();
    }

    /// <summary>Positions everything. Returns true when all icons reached their target size.</summary>
    private bool Layout(bool animate)
    {
        if (_items.Count == 0) return true;
        return IsVertical ? LayoutVertical(animate) : LayoutHorizontal(animate);
    }

    private double ComputePlateRadius(double plateThick)
    {
        if (IsFullEdge) return 0;
        return ConfiguredRadius < 0
            ? (_backdrop != null ? DockBackdropWindow.PlateRadius : Math.Min(18, plateThick * 0.3))
            : Math.Min(ConfiguredRadius, plateThick / 2);
    }

    private static double SpringSize(Item it, double target, bool animate, double smoothTime, double frameSeconds, ref bool settled)
    {
        if (!animate) { it.Size = target; it.Velocity = 0; return target; }
        double omega = 2 / smoothTime, k = omega * frameSeconds;
        double decay = 1 / (1 + k + 0.48 * k * k + 0.235 * k * k * k);
        double change = it.Size - target;
        double temp = (it.Velocity + omega * change) * frameSeconds;
        it.Velocity = (it.Velocity - omega * temp) * decay;
        double next = target + (change + temp) * decay;
        if (Math.Abs(target - next) < 0.08 && Math.Abs(it.Velocity) < 0.6) { next = target; it.Velocity = 0; }
        else settled = false;
        it.Size = next;
        return next;
    }

    private double SpringSlide(double current, double target, ref double velocity, bool slideReorder, bool animate, ref bool settled)
    {
        if (!slideReorder || double.IsNaN(current) || !animate) { velocity = 0; return target; }
        const double slideTime = 0.085;
        double omega = 2 / slideTime, k = omega * _frameSeconds;
        double decay = 1 / (1 + k + 0.48 * k * k + 0.235 * k * k * k);
        double change = current - target;
        double temp = (velocity + omega * change) * _frameSeconds;
        velocity = (velocity - omega * temp) * decay;
        double next = target + (change + temp) * decay;
        if (Math.Abs(target - next) < 0.2 && Math.Abs(velocity) < 1) { next = target; velocity = 0; }
        else settled = false;
        return next;
    }

    private bool LayoutHorizontal(bool animate)
    {
        double W = _screen.Bounds.Width / _scale;
        double H = WindowHeightDip;
        double b = IconSize, gap = Gap, mag = MagSize;
        double edgeMargin = IsFullEdge ? 0 : EdgeMargin;
        double plateThick = PlateThickness;
        const double sepW = 1;

        double GapFor(double size) => gap + Math.Max(0, size - b) * 0.06;

        var targets = new double[_items.Count];
        var refCenter = new double[_items.Count];
        for (int i = 0; i < _items.Count; i++) targets[i] = _items[i].Kind == Kind.Separator ? sepW : b;

        const double range = 3.1;
        int passes = (_mouseInside && mag > b && _dragKey == null) ? 3 : 1;
        for (int pass = 0; pass < passes; pass++)
        {
            double span = Pad * 2;
            for (int i = 0; i < _items.Count; i++)
                span += targets[i] * _items[i].Aspect + (_items[i].Kind == Kind.Separator ? gap : GapFor(targets[i]));
            span -= _items[^1].Kind == Kind.Separator ? gap : GapFor(targets[^1]);

            double rx = (W - span) / 2 + Pad;
            for (int i = 0; i < _items.Count; i++)
            {
                double w = targets[i] * _items[i].Aspect;
                refCenter[i] = rx + w / 2;
                rx += w + (_items[i].Kind == Kind.Separator ? gap : GapFor(w));
            }

            if (!(_mouseInside && mag > b && _dragKey == null)) break;
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Kind == Kind.Separator) continue;
                double d = Math.Abs(_mouseX - refCenter[i]) / (b + gap);
                if (d < range)
                {
                    double bell = (Math.Cos(Math.PI * d / range) + 1) * 0.5;
                    targets[i] = b + (mag - b) * Math.Pow(bell, 1.15);
                }
                else targets[i] = b;
            }
        }

        bool settled = true;
        double smoothTime = _mouseInside ? 0.032 : 0.055;
        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i].Kind == Kind.Separator) continue;
            SpringSize(_items[i], targets[i], animate, smoothTime, _frameSeconds, ref settled);
        }

        double total = Pad * 2;
        foreach (var it in _items) total += (it.Kind == Kind.Separator ? sepW + gap : it.Size * it.Aspect + GapFor(it.Size));
        total -= _items[^1].Kind == Kind.Separator ? gap : GapFor(_items[^1].Size);
        double x0 = (W - total) / 2;
        double plateBottom = H - edgeMargin;
        double plateTop = plateBottom - plateThick;

        double plateLeft = IsFullEdge ? 0 : x0;
        double plateWidth = IsFullEdge ? W : total;
        Canvas.SetLeft(Plate, plateLeft);
        Canvas.SetTop(Plate, plateTop);
        Plate.Width = plateWidth;
        Plate.Height = plateThick;
        Plate.CornerRadius = new CornerRadius(ComputePlateRadius(plateThick));

        double zoneTop = plateBottom - (mag + Pad * 2 + DotSpace) - 8;
        Canvas.SetLeft(HoverZone, x0 - 24);
        Canvas.SetTop(HoverZone, zoneTop);
        HoverZone.Width = total + 48;
        HoverZone.Height = H - zoneTop;

        bool slideReorder = _dragKey != null || DateTime.Now < _slideUntil;
        double x = x0 + Pad;
        Item hovered = null;
        foreach (var it in _items)
        {
            if (it.Kind == Kind.Separator)
            {
                var line = it.View.Line;
                line.Width = 1;
                line.Height = plateThick - 18;
                Canvas.SetLeft(line, x);
                Canvas.SetTop(line, plateTop + 9);
                x += sepW + gap;
                continue;
            }
            double s = it.Size;
            double w = s * it.Aspect;
            double itemGap = GapFor(s);
            it.X = x;
            it.Top = plateBottom - Pad - DotSpace - s;
            var v = it.View;
            v.Root.Width = w;
            v.Root.Height = s;
            if (it.Kind == Kind.Window) SizeTile(v, w, s);

            double shownX = x;
            bool isDragged = _dragKey != null && _dragKey == it.Key;
            if (isDragged)
            {
                shownX = Math.Clamp(_dragPointerX - _dragGrab, x0 + Pad, Math.Max(x0 + Pad, x0 + total - Pad - w));
                it.ShownX = shownX;
                it.SlideV = 0;
                settled = false;
            }
            else
            {
                shownX = SpringSlide(it.ShownX, x, ref it.SlideV, slideReorder, animate, ref settled);
                it.ShownX = shownX;
            }
            Panel.SetZIndex(v.Root, isDragged ? 500 : (int)Math.Round(s));
            Canvas.SetLeft(v.Root, shownX);
            Canvas.SetTop(v.Root, isDragged ? it.Top - 8 : it.Top);
            Canvas.SetLeft(v.Dot, shownX + w / 2 - 1.5);
            Canvas.SetTop(v.Dot, plateBottom - Pad - 1);
            if (_dragKey == null && _mouseInside && _mouseX >= x - itemGap / 2 && _mouseX < x + w + itemGap / 2) hovered = it;
            x += w + itemGap;
        }

        UpdateTooltip(hovered, plateLeft, plateLeft + plateWidth, H);
        UpdateBackdrop(plateLeft, plateTop, plateWidth, plateThick);
        return settled;
    }

    private bool LayoutVertical(bool animate)
    {
        double W = Width > 0 ? Width : WindowThicknessDip;
        double H = Height > 0 ? Height : Math.Max(1, (_screen.Bounds.Bottom - _winTopPx) / _scale);
        double edgeMargin = IsFullEdge ? 0 : EdgeMargin;
        double plateThick = PlateThickness;
        double plateLeft = IsRight ? W - edgeMargin - plateThick : edgeMargin;
        double plateRight = plateLeft + plateThick;
        double b = IconSize, gap = Gap, mag = MagSize;
        const double sepH = 1;

        var trashItem = IsFullEdge ? _items.FirstOrDefault(i => i.Kind == Kind.Trash) : null;
        var mainItems = trashItem != null ? _items.Where(i => i != trashItem).ToList() : _items;

        double bEff = b, gapEff = gap;
        if (IsFullEdge && mainItems.Count > 0)
        {
            double avail = Math.Max(40, H - b - 24 - 10);
            // appUnits counts a window tile as less than one icon: on this axis it is only 1/Aspect as long.
            double appUnits = mainItems.Where(i => i.Kind != Kind.Separator).Sum(i => 1 / i.Aspect);
            int sepCount = mainItems.Count(i => i.Kind == Kind.Separator);
            int slotGaps = Math.Max(0, mainItems.Count - 1);
            double unmagSpan = appUnits * b + sepCount * sepH + slotGaps * gap;
            if (unmagSpan > avail && slotGaps > 0)
            {
                gapEff = Math.Max(2, (avail - appUnits * b - sepCount * sepH) / slotGaps);
                unmagSpan = appUnits * b + sepCount * sepH + slotGaps * gapEff;
            }
            if (unmagSpan > avail && appUnits > 0)
                bEff = Math.Max(24, (avail - sepCount * sepH - slotGaps * gapEff) / appUnits);
        }

        double magEff = S.DockMagnification ? Math.Max(bEff, mag) : bEff;
        double GapFor(double size) => gapEff + Math.Max(0, size - bEff) * 0.06;

        var targets = new double[mainItems.Count];
        var refCenter = new double[mainItems.Count];
        for (int i = 0; i < mainItems.Count; i++) targets[i] = mainItems[i].Kind == Kind.Separator ? sepH : bEff;

        const double range = 3.1;
        int passes = (_mouseInside && magEff > bEff && _dragKey == null) ? 3 : 1;
        for (int pass = 0; pass < passes && mainItems.Count > 0; pass++)
        {
            double span = IsFullEdge ? 0 : Pad * 2;
            for (int i = 0; i < mainItems.Count; i++)
                span += targets[i] / mainItems[i].Aspect + (mainItems[i].Kind == Kind.Separator ? gapEff : GapFor(targets[i]));
            span -= mainItems[^1].Kind == Kind.Separator ? gapEff : GapFor(targets[^1]);

            double ry = IsFullEdge ? 10 : (H - span) / 2 + Pad;
            for (int i = 0; i < mainItems.Count; i++)
            {
                double h = targets[i] / mainItems[i].Aspect;
                refCenter[i] = ry + h / 2;
                ry += h + (mainItems[i].Kind == Kind.Separator ? gapEff : GapFor(h));
            }

            if (!(_mouseInside && magEff > bEff && _dragKey == null)) break;
            for (int i = 0; i < mainItems.Count; i++)
            {
                if (mainItems[i].Kind == Kind.Separator) continue;
                double d = Math.Abs(_mouseY - refCenter[i]) / (bEff + gapEff);
                if (d < range)
                {
                    double bell = (Math.Cos(Math.PI * d / range) + 1) * 0.5;
                    targets[i] = bEff + (magEff - bEff) * Math.Pow(bell, 1.15);
                }
                else targets[i] = bEff;
            }
        }

        double trashTarget = bEff;
        if (trashItem != null && _mouseInside && magEff > bEff && _dragKey == null)
        {
            double trashCenter = H - bEff / 2 - 12;
            double d = Math.Abs(_mouseY - trashCenter) / (bEff + gapEff);
            if (d < range)
            {
                double bell = (Math.Cos(Math.PI * d / range) + 1) * 0.5;
                trashTarget = bEff + (magEff - bEff) * Math.Pow(bell, 1.15);
            }
        }

        bool settled = true;
        double smoothTime = _mouseInside ? 0.032 : 0.055;
        for (int i = 0; i < mainItems.Count; i++)
        {
            if (mainItems[i].Kind == Kind.Separator) continue;
            SpringSize(mainItems[i], targets[i], animate, smoothTime, _frameSeconds, ref settled);
        }
        if (trashItem != null)
            SpringSize(trashItem, trashTarget, animate, smoothTime, _frameSeconds, ref settled);

        double total = mainItems.Count == 0 ? 0 : (IsFullEdge ? 0 : Pad * 2);
        foreach (var it in mainItems) total += (it.Kind == Kind.Separator ? sepH + gapEff : it.Size / it.Aspect + GapFor(it.Size));
        if (mainItems.Count > 0) total -= mainItems[^1].Kind == Kind.Separator ? gapEff : GapFor(mainItems[^1].Size);

        double plateTop = IsFullEdge ? 0 : Math.Max(0, (H - total) / 2);
        double plateHeight = IsFullEdge ? H : Math.Min(H, total);
        double y0 = IsFullEdge
            ? (trashItem != null ? Math.Min(10, Math.Max(4, H - trashItem.Size - 20 - total)) : 10)
            : plateTop + Pad;

        Canvas.SetLeft(Plate, plateLeft);
        Canvas.SetTop(Plate, plateTop);
        Plate.Width = plateThick;
        Plate.Height = plateHeight;
        Plate.CornerRadius = new CornerRadius(ComputePlateRadius(plateThick));

        double zoneTop = IsFullEdge ? 0 : Math.Max(0, plateTop - 24);
        double zoneHeight = IsFullEdge ? H : Math.Min(H - zoneTop, plateHeight + 48);
        if (IsRight)
        {
            double zoneLeft = Math.Max(0, plateRight - (magEff + Pad * 2 + DotSpace) - 8);
            Canvas.SetLeft(HoverZone, zoneLeft);
            Canvas.SetTop(HoverZone, zoneTop);
            HoverZone.Width = Math.Max(1, W - zoneLeft);
            HoverZone.Height = zoneHeight;
        }
        else
        {
            double zoneRight = Math.Min(W, plateLeft + (magEff + Pad * 2 + DotSpace) + 8);
            Canvas.SetLeft(HoverZone, 0);
            Canvas.SetTop(HoverZone, zoneTop);
            HoverZone.Width = Math.Max(1, zoneRight);
            HoverZone.Height = zoneHeight;
        }

        bool slideReorder = _dragKey != null || DateTime.Now < _slideUntil;
        double y = y0;
        Item hovered = null;
        foreach (var it in mainItems)
        {
            if (it.Kind == Kind.Separator)
            {
                var line = it.View.Line;
                line.Width = plateThick - 18;
                line.Height = 1;
                Canvas.SetLeft(line, plateLeft + 9);
                Canvas.SetTop(line, y);
                y += sepH + gapEff;
                continue;
            }
            double s = it.Size;
            double h = s / it.Aspect;
            double itemGap = GapFor(s);
            double iconX = IsRight ? (plateRight - Pad - DotSpace - s) : (plateLeft + Pad + DotSpace);
            // A window tile has no running dot: it takes that strip and most of the padding too, so it fills the plate's width.
            double tw = s;
            if (it.Kind == Kind.Window)
            {
                tw = s + DotSpace + Pad - 2;
                iconX = IsRight ? (plateRight - 2 - tw) : (plateLeft + 2);
            }
            it.X = iconX;
            it.Top = y;
            var v = it.View;
            v.Root.Width = tw;
            v.Root.Height = h;
            if (it.Kind == Kind.Window) SizeTile(v, tw, h);

            double shownY = y;
            bool isDragged = _dragKey != null && _dragKey == it.Key;
            if (isDragged)
            {
                double minY = IsFullEdge ? 10 : plateTop + Pad;
                double maxY = IsFullEdge
                    ? Math.Max(minY, H - (trashItem?.Size ?? bEff) - 24 - h)
                    : Math.Max(minY, plateTop + plateHeight - Pad - h);
                shownY = Math.Clamp(_dragPointerY - _dragGrab, minY, maxY);
                it.ShownY = shownY;
                it.SlideV = 0;
                settled = false;
            }
            else
            {
                shownY = SpringSlide(it.ShownY, y, ref it.SlideV, slideReorder, animate, ref settled);
                it.ShownY = shownY;
            }
            Panel.SetZIndex(v.Root, isDragged ? 500 : (int)Math.Round(s));
            Canvas.SetLeft(v.Root, isDragged ? (IsRight ? iconX - 8 : iconX + 8) : iconX);
            Canvas.SetTop(v.Root, shownY);
            Canvas.SetLeft(v.Dot, IsRight ? iconX + s + 2 : iconX - 5);
            Canvas.SetTop(v.Dot, shownY + h / 2 - 1.5);
            if (_dragKey == null && _mouseInside && _mouseY >= y - itemGap / 2 && _mouseY < y + h + itemGap / 2) hovered = it;
            y += h + itemGap;
        }

        if (trashItem != null)
        {
            double s = trashItem.Size;
            double iconX = IsRight ? (plateRight - Pad - DotSpace - s) : (plateLeft + Pad + DotSpace);
            double trashY = Math.Max(10, H - s - 12);
            trashItem.X = iconX;
            trashItem.Top = trashY;
            trashItem.ShownY = trashY;
            var v = trashItem.View;
            v.Root.Width = s;
            v.Root.Height = s;
            Panel.SetZIndex(v.Root, (int)Math.Round(s));
            Canvas.SetLeft(v.Root, iconX);
            Canvas.SetTop(v.Root, trashY);
            Canvas.SetLeft(v.Dot, IsRight ? iconX + s + 2 : iconX - 5);
            Canvas.SetTop(v.Dot, trashY + s / 2 - 1.5);
            if (_dragKey == null && _mouseInside && _mouseY >= trashY - gapEff / 2 && _mouseY < trashY + s + gapEff / 2)
                hovered = trashItem;
        }

        UpdateTooltip(hovered, plateLeft, plateRight, H);
        UpdateBackdrop(plateLeft, plateTop, plateThick, plateHeight);
        return settled;
    }

    private void UpdateTooltip(Item hovered, double plateLeft, double plateRight, double windowHeight)
    {
        if (hovered?.Key != _hovered?.Key || (hovered != null && _hoverSince == DateTime.MinValue))
            _hoverSince = DateTime.Now;
        _hovered = hovered;
        if (hovered == null || _menuOpen || (_preview != null && _previewFor?.Key == hovered.Key))
        {
            NameTip.Visibility = Visibility.Collapsed;
            return;
        }
        NameTipText.Text = hovered.Kind is Kind.AllApps or Kind.MissionControl or Kind.Downloads or Kind.Trash ? Loc.T(hovered.Name)
            : hovered.Kind == Kind.Window ? TileTitle(hovered) : hovered.Name;
        if (_dropHot != null && _dropHot == hovered) UpdateTooltipFor(hovered); // "Move to Recycle Bin" etc.
        NameTip.Visibility = Visibility.Visible;
        NameTip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var sz = NameTip.DesiredSize;
        if (IsRight)
        {
            double anchorLeft = Math.Min(plateLeft, hovered.X);
            Canvas.SetLeft(NameTip, Math.Round(anchorLeft - sz.Width - 10));
            Canvas.SetTop(NameTip, Math.Round(Math.Clamp(hovered.Top + Along(hovered) / 2 - sz.Height / 2, 4, Math.Max(4, windowHeight - sz.Height - 4))));
        }
        else if (IsLeft)
        {
            double anchorRight = Math.Max(plateRight, hovered.X + hovered.Size);
            Canvas.SetLeft(NameTip, Math.Round(anchorRight + 10));
            Canvas.SetTop(NameTip, Math.Round(Math.Clamp(hovered.Top + Along(hovered) / 2 - sz.Height / 2, 4, Math.Max(4, windowHeight - sz.Height - 4))));
        }
        else
        {
            Canvas.SetLeft(NameTip, Math.Round(hovered.X + Along(hovered) / 2 - sz.Width / 2));
            Canvas.SetTop(NameTip, Math.Round(hovered.Top - sz.Height - 8));
        }
    }

    private void UpdateBackdrop(double x, double y, double w, double h)
    {
        if (_backdrop == null || _backdrop.Handle == IntPtr.Zero) return;
        bool show = !_fullScreenHidden && IsVisible;
        double offsetX = HideOffset.X;
        double offsetY = HideOffset.Y;
        double inset = IsFullEdge ? 0 : DockBackdropWindow.Inset;
        int px = _winLeftPx + (int)Math.Round((x + inset + offsetX) * _scale);
        int py = _winTopPx + (int)Math.Round((y + inset + offsetY) * _scale);
        int pw = Math.Max(1, (int)Math.Round((w - inset * 2) * _scale));
        int ph = Math.Max(1, (int)Math.Round((h - inset * 2) * _scale));
        // Hide the blur when the dock is (almost) fully slid away.
        double activeOffset = IsVertical ? Math.Abs(offsetX) : Math.Abs(offsetY);
        if (activeOffset >= ConcealOffset - 1) show = false;

        if (!show)
        {
            if (_backdrop.IsVisible) _backdrop.Visibility = Visibility.Hidden;
            return;
        }
        if (!_backdrop.IsVisible) _backdrop.Visibility = Visibility.Visible;
        Win32.SetWindowPos(_backdrop.Handle, IntPtr.Zero, px, py, pw, ph,
            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER);
    }

    // ===================== mouse =====================
    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_concealed) return;
        var pos = e.GetPosition(Surface);
        _mouseX = pos.X;
        _mouseY = pos.Y;
        _lastInside = DateTime.Now;
        if (!_mouseInside)
        {
            _mouseInside = true;
            HoverZone.Fill = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        }
        StartRendering();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (_menuOpen) return;
        _mouseInside = false;
        _lastInside = DateTime.Now;
        HoverZone.Fill = null;
        StartRendering(0.5);
    }

    // ===================== auto-hide & full screen =====================
    // ===================== window previews =====================
    private void PreviewTick()
    {
        var h = _hovered;
        bool overPopup = false;
        if (_preview != null)
        {
            IntPtr ph = _preview.Handle;
            if (ph != IntPtr.Zero && Win32.GetCursorPos(out var pt) && Win32.GetWindowRect(ph, out var pr))
                overPopup = pt.X >= pr.Left && pt.X <= pr.Right && pt.Y >= pr.Top && pt.Y <= pr.Bottom;
        }
        if (overPopup) { _lastInside = DateTime.Now; _previewLeftAt = DateTime.Now; return; }

        bool wants = h?.Running != null && h.Running.Windows.Count > 0 && h.Kind == Kind.App && !_menuOpen && Mouse.LeftButton != MouseButtonState.Pressed;
        if (wants)
        {
            _previewLeftAt = DateTime.Now;
            if (_preview != null && _previewFor?.Key == h.Key) return;
            if (_preview != null || (DateTime.Now - _hoverSince).TotalMilliseconds >= 250) ShowPreview(h);
        }
        else if (_preview != null && (DateTime.Now - _previewLeftAt).TotalMilliseconds > 350) ClosePreview();
    }

    private void ShowPreview(Item it)
    {
        ClosePreview();
        try
        {
            var p = new WindowPreviewPopup(it.Running, it.Name);
            p.Closed += (_, _) => { if (ReferenceEquals(_preview, p)) { _preview = null; _previewFor = null; _lastInside = DateTime.Now; } };
            _preview = p;
            _previewFor = it;

            double plateLeftDip = Canvas.GetLeft(Plate);
            double plateRightDip = plateLeftDip + Plate.Width;
            double plateTopDip = Canvas.GetTop(Plate);

            if (IsRight)
            {
                int rightPx = _winLeftPx + (int)Math.Round((Math.Min(plateLeftDip, it.X) + HideOffset.X) * _scale) - 6;
                int cyPx = _winTopPx + (int)Math.Round((it.Top + Along(it) / 2) * _scale);
                p.ShowLeftOf(rightPx, cyPx, _screen);
            }
            else if (IsLeft)
            {
                int leftPx = _winLeftPx + (int)Math.Round((Math.Max(plateRightDip, it.X + it.Size) + HideOffset.X) * _scale) + 6;
                int cyPx = _winTopPx + (int)Math.Round((it.Top + Along(it) / 2) * _scale);
                p.ShowRightOf(leftPx, cyPx, _screen);
            }
            else
            {
                int cxPx = _winLeftPx + (int)Math.Round((it.X + Along(it) / 2) * _scale);
                int bottomPx = _winTopPx + (int)Math.Round((Math.Min(plateTopDip, it.Top) + HideOffset.Y) * _scale) - 6;
                p.ShowAbove(cxPx, bottomPx, _screen);
            }
        }
        catch { ClosePreview(); }
    }

    private void ClosePreview()
    {
        var p = _preview;
        _preview = null;
        _previewFor = null;
        try { p?.Close(); } catch { }
    }

    private void EdgeTick()
    {
        CheckFullScreen();
        PreviewTick();
        if (!S.DockAutoHide || _fullScreenHidden) return;
        Win32.GetCursorPos(out var p);
        int band = Math.Max(2, (int)Math.Round(RevealBandDip * _scale));
        int innerMarginPx = (int)Math.Ceiling((PlateThickness + (IsFullEdge ? 0 : EdgeMargin) + 20) * _scale);

        bool onScreen, atEdge, pastDock;
        int dockInnerPx;
        if (IsRight)
        {
            onScreen = p.Y >= _winTopPx && p.Y < _screen.Bounds.Bottom && p.X >= _screen.Bounds.Left && p.X <= _screen.Bounds.Right;
            atEdge = onScreen && p.X >= _screen.Bounds.Right - band;
            dockInnerPx = _screen.Bounds.Right - innerMarginPx;
            pastDock = p.X < dockInnerPx || !onScreen;
        }
        else if (IsLeft)
        {
            onScreen = p.Y >= _winTopPx && p.Y < _screen.Bounds.Bottom && p.X >= _screen.Bounds.Left && p.X < _screen.Bounds.Right;
            atEdge = onScreen && p.X < _screen.Bounds.Left + band;
            dockInnerPx = _screen.Bounds.Left + innerMarginPx;
            pastDock = p.X > dockInnerPx || !onScreen;
        }
        else
        {
            onScreen = p.X >= _screen.Bounds.Left && p.X < _screen.Bounds.Right;
            atEdge = onScreen && p.Y >= _screen.Bounds.Bottom - band;
            dockInnerPx = _winTopPx + (int)((WindowHeightDip - (IsFullEdge ? 0 : EdgeMargin) - PlateThickness - 20) * _scale);
            pastDock = p.Y < dockInnerPx || !onScreen;
        }

        // Nothing to make room for (empty desktop, everything minimized): keep the Dock showing.
        if (!AnyWindowUnderDock(dockInnerPx))
        {
            if (_concealed) SetConcealed(false);
            return;
        }

        if (_concealed && atEdge) { KeepOnTop(); SetConcealed(false); }
        else if (!_concealed && !_mouseInside && !_menuOpen && _preview == null &&
                 (DateTime.Now - _lastInside).TotalMilliseconds > 700 && pastDock)
            SetConcealed(true);
    }

    /// <summary>Does any visible app window on this display reach into the Dock's area?</summary>
    private bool AnyWindowUnderDock(int dockInnerPx)
    {
        if (IsVertical)
        {
            int top = _winTopPx + (int)(Canvas.GetTop(Plate) * _scale);
            int bottom = top + (int)(Plate.Height * _scale);
            foreach (var app in WindowTracker.Instance.Apps)
                foreach (var w in app.Windows)
                {
                    if (Win32.IsIconic(w.Hwnd) || !Win32.IsWindowVisible(w.Hwnd) || Win32.IsCloaked(w.Hwnd)) continue;
                    var f = Win32.GetFrameBounds(w.Hwnd);
                    if (IsRight)
                    {
                        if (f.Right > dockInnerPx && f.Left < _screen.Bounds.Right && f.Bottom > top && f.Top < bottom) return true;
                    }
                    else
                    {
                        if (f.Left < dockInnerPx && f.Right > _screen.Bounds.Left && f.Bottom > top && f.Top < bottom) return true;
                    }
                }
            return false;
        }

        int left = _winLeftPx + (int)(Canvas.GetLeft(Plate) * _scale);
        int right = left + (int)(Plate.Width * _scale);
        foreach (var app in WindowTracker.Instance.Apps)
            foreach (var w in app.Windows)
            {
                if (Win32.IsIconic(w.Hwnd) || !Win32.IsWindowVisible(w.Hwnd) || Win32.IsCloaked(w.Hwnd)) continue;
                var f = Win32.GetFrameBounds(w.Hwnd);
                if (f.Bottom > dockInnerPx && f.Top < _screen.Bounds.Bottom && f.Right > left && f.Left < right) return true;
            }
        return false;
    }

    private void SetConcealed(bool concealed)
    {
        if (_concealed == concealed) return;
        _concealed = concealed;
        if (!concealed) { _lastInside = DateTime.Now; Dispatcher.BeginInvoke(RefreshThumbnails); }
        double target = concealed ? (IsLeft ? -ConcealOffset : ConcealOffset) : 0;
        var prop = IsVertical ? TranslateTransform.XProperty : TranslateTransform.YProperty;
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(concealed ? 260 : 200))
        {
            EasingFunction = new CubicEase { EasingMode = concealed ? EasingMode.EaseIn : EasingMode.EaseOut },
        };
        HideOffset.BeginAnimation(prop, anim);
        StartRendering(0.35);
    }

    /// <summary>Hides the Dock while a full-screen app or game is in front. Checked every 100 ms: a window left over a game for a moment can knock it out.</summary>
    private DateTime _lastFullScreen = DateTime.MinValue;

    private void CheckFullScreen()
    {
        var mon = new Win32.RECT(_screen.Bounds.Left, _screen.Bounds.Top, _screen.Bounds.Right, _screen.Bounds.Bottom);
        bool full = WindowTracker.Instance.IsFullScreenOn(mon);
        if (full) { _lastFullScreen = DateTime.Now; _appBar?.Suspend(); }
        // Hide at once; come back only after a calm moment (focus flickers around game launches).
        if (!full && _fullScreenHidden && (DateTime.Now - _lastFullScreen).TotalMilliseconds < 700) return;
        if (!full) _appBar?.Resume();
        if (full != _fullScreenHidden)
        {
            _fullScreenHidden = full;
            if (full) { Hide(); if (_backdrop != null) _backdrop.Visibility = Visibility.Hidden; }
            else { Show(); Layout(false); }
        }
    }

    /// <summary>
    /// The Dock is a topmost window, but a normal window (a maximised browser, say) can still end up above it, and then the Dock slides up
    /// behind that window and never shows. Putting it on top again is what a switch of virtual desktop does by accident. Only done when a
    /// visible window that is not topmost really is above the Dock, so it never reshuffles the other topmost surfaces of Nimbus.
    /// </summary>
    private void KeepOnTop()
    {
        if (!IsVisible || _fullScreenHidden) return;
        // The blur window first, then the Dock: each goes just above the normal windows and no higher (see OverlayWindow.RaiseIfCovered).
        _backdrop?.RaiseIfCovered();
        RaiseIfCovered();
    }

    private void SlowTick()
    {
        CheckFullScreen();
        KeepOnTop();
        RefreshThumbnails();

        // Recycle Bin: switch between empty/full icons.
        var info = new Win32.SHQUERYRBINFO { cbSize = Marshal.SizeOf<Win32.SHQUERYRBINFO>() };
        if (Win32.SHQueryRecycleBin(null, ref info) == 0)
        {
            long count = info.i64NumItems;
            if ((count == 0) != (_trashCount == 0) || _trashCount < 0)
            {
                _trashCount = count;
                ShellIcons.TrashFull = count > 0;
                if (_views.TryGetValue("trash", out var tv)) LoadIconAsync(tv.Image, TrashParsingName, useCache: false);
            }
            _trashCount = count;
        }
    }

    // ===================== actions =====================
    /// <summary>The File Explorer icon is Finder while Win+E opens Finder (Settings → General).</summary>
    private static string DisplayName(PinnedApp pin) =>
        SettingsStore.Current.FinderOnWinE && pin.Target != null && string.Equals(System.IO.Path.GetFileName(pin.Target), "explorer.exe", StringComparison.OrdinalIgnoreCase)
            ? "Finder" : pin.Name;

    private void Activate(Item it)
    {
        ClosePreview();
        switch (it.Kind)
        {
            case Kind.Downloads: ToggleDownloadsStack(it); return;
            case Kind.Trash: Nimbus.Finder.FinderWindow.OpenTrash(); return;
            case Kind.AllApps: App.Instance.ToggleAllApps(); return;
            case Kind.MissionControl: Shell.Features.MissionControl(); return;
            case Kind.Window: ActivateTile(it); return;
        }

        // The File Explorer icon opens Finder while Win+E does (Settings → General).
        if (SettingsStore.Current.FinderOnWinE && it.Pin?.Target is { } pinTarget && string.Equals(System.IO.Path.GetFileName(pinTarget), "explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            Nimbus.Finder.FinderWindow.DockClick();
            return;
        }

        var run = it.Running;
        if (run != null && run.Windows.Count > 0)
        {
            IntPtr realFg = Win32.GetForegroundWindow();
            bool isReallyActive = run.Windows.Count == 1 && run.Windows[0].Hwnd == realFg && !Win32.IsIconic(realFg);
            if (isReallyActive)
            {
                WindowTracker.Minimize(run.Windows[0].Hwnd);
            }
            else if (run.Windows.Count > 1)
            {
                ShowPreview(it);
            }
            else
            {
                var hwnd = run.Windows[0].Hwnd;
                if (Win32.IsIconic(hwnd)) Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
                Win32.ActivateWindow(hwnd);
            }
            return;
        }
        LaunchNew(it);
    }

    private void LaunchNew(Item it)
    {
        string target = it.Pin?.Target ?? it.LaunchTarget ?? it.Running?.IconSource;
        if (target == null) return;
        // An app that closed to the tray is still running with no window to show: click its tray icon instead of starting it again.
        string exe = it.Pin?.ExePath ?? AppCatalog.ResolveAppsFolderPath(target);
        if (exe != null && TrayActivator.RestoreOrFallback(exe, () => Launch.Open(target))) { Bounce(it); return; }
        Launch.Open(target);
        Bounce(it);
    }

    private void Bounce(Item it)
    {
        double dir = IsLeft ? 1 : -1;
        double h = IconSize * 0.5 * dir;
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(720), RepeatBehavior = new RepeatBehavior(2) };
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(0)));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(h, KeyTime.FromPercent(0.45), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(0.9), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        it.View.Bounce.BeginAnimation(IsVertical ? TranslateTransform.XProperty : TranslateTransform.YProperty, a);
    }

    private void ShowItemMenu(Item it, FrameworkElement anchor, bool windowsOnly = false)
    {
        ClosePreview();
        var placement = IsRight ? System.Windows.Controls.Primitives.PlacementMode.Left
            : IsLeft ? System.Windows.Controls.Primitives.PlacementMode.Right
            : System.Windows.Controls.Primitives.PlacementMode.Top;
        var m = new ContextMenu { PlacementTarget = anchor, Placement = placement };

        MenuItem Add(string header, Action action, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            if (action != null) mi.Click += (_, _) => action();
            m.Items.Add(mi);
            return mi;
        }

        if (it.Kind == Kind.Window)
        {
            IntPtr winHwnd = it.Hwnd;
            Add(Win32.IsIconic(winHwnd) ? "Show Window" : "Show", () => ActivateTile(it, toggle: false));
            Add("Close Window", () => Win32.PostMessage(winHwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero));
            m.Items.Add(new Separator());
        }

        switch (it.Kind)
        {
            case Kind.Trash:
                Add("Open", () => Nimbus.Finder.FinderWindow.OpenTrash());
                m.Items.Add(new Separator());
                Add("Empty Recycle Bin", () =>
                {
                    Win32.SHEmptyRecycleBin(IntPtr.Zero, null, 0);
                    _trashCount = -1;
                    SlowTick();
                }, _trashCount != 0);
                IconStyles.AddMenuItems(m.Items, "Recycle Bin", null, IconStyles.BinSource);
                break;

            case Kind.AllApps:
                Add("Open", () => App.Instance.ToggleAllApps());
                m.Items.Add(new Separator());
                Add("Remove from Dock", () => { S.DockShowAllApps = false; SettingsStore.Save(); });
                IconStyles.AddMenuItems(m.Items, "All Apps", null, IconStyles.AllAppsKey);
                break;

            case Kind.MissionControl:
                Add("Open", () => Shell.Features.MissionControl());
                m.Items.Add(new Separator());
                Add("Remove from Dock", () => { S.DockShowMissionControl = false; SettingsStore.Save(); });
                break;

            case Kind.Downloads:
                Add("Open", () => Nimbus.Finder.FinderWindow.OpenFolder(DownloadsPath));
                foreach (var f in RecentDownloads())
                {
                    if (m.Items.Count == 1) m.Items.Add(new Separator());
                    string path = f;
                    Add(System.IO.Path.GetFileName(path), () => Launch.Open(path));
                }
                IconStyles.AddMenuItems(m.Items, "Downloads", null, IconStyles.DownloadsSource);
                break;

            default:
                var run = it.Running;
                if (run != null)
                {
                    foreach (var w in run.Windows.Take(12))
                    {
                        var hwnd = w.Hwnd;
                        string title = string.IsNullOrWhiteSpace(w.Title) ? it.Name : w.Title;
                        if (title.Length > 60) title = title[..57] + "…";
                        var mi = Add(title, () =>
                        {
                            if (Win32.IsIconic(hwnd)) Nimbus.WindowControls.WindowAnimator.Restore(hwnd, activate: true);
                            else Win32.ActivateWindow(hwnd);
                        });
                        if (hwnd == WindowTracker.Instance.ForegroundWindow) mi.IsChecked = true;
                    }
                    if (windowsOnly)
                    {
                        m.Items.Add(new Separator());
                        Add("Show All Windows", () =>
                        {
                            Nimbus.WindowControls.WindowAnimator.ShowApp(run);
                        });
                        break;
                    }
                    m.Items.Add(new Separator());
                }

                bool pinned = it.Pin != null;
                Add(pinned ? "Remove from Dock" : "Keep in Dock", () =>
                {
                    if (pinned) App.Instance.Unpin(it.Pin);
                    else if (run != null) App.Instance.PinApp(run);
                    else if (it.LaunchTarget != null)
                    {
                        (S.PinnedApps ??= new List<PinnedApp>()).Add(new PinnedApp { Name = it.Name, Target = it.LaunchTarget });
                        SettingsStore.Save();
                    }
                });
                string exe = run?.ExePath ?? it.Pin?.ExePath;
                if (exe != null) Add("Show in File Explorer", () => Launch.RevealInExplorer(exe));
                m.Items.Add(new Separator());
                Add(run != null ? "New Window" : "Open", () => LaunchNew(it));
                string adminExe = Launch.AdminExe(exe);
                if (adminExe != null) Add("Run as Administrator", () => Launch.RunAsAdmin(adminExe));
                if (run != null)
                {
                    Add("Hide", () => { foreach (var w in run.Windows) Nimbus.WindowControls.WindowAnimator.Minimize(w.Hwnd); });
                    Add("Quit", () => WindowTracker.QuitApp(run));
                    Add("Force Quit", () => WindowTracker.ForceQuitApp(run));
                }
                string iconSrc = !string.IsNullOrEmpty(it.IconSource) ? AppCatalog.Instance.IconFor(it.IconSource) : exe;
                if (!string.IsNullOrEmpty(iconSrc))
                    IconStyles.AddMenuItems(m.Items, it.Name, exe, iconSrc);
                break;
        }

        _menuOpen = true;
        NameTip.Visibility = Visibility.Collapsed;

        // The Dock never takes focus, so Windows doesn't tell the menu about clicks elsewhere. Watch the mouse buttons
        // ourselves: any click outside the menu closes it, and the click still goes through to whatever was clicked.
        var outsideWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        bool wasDown = true; // the right-click that opened the menu may still be held
        outsideWatch.Tick += (_, _) =>
        {
            bool down = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0 || (GetAsyncKeyState(0x04) & 0x8000) != 0;
            if (down && !wasDown && !CursorOverMenu(m)) m.IsOpen = false;
            wasDown = down;
        };
        outsideWatch.Start();

        m.Closed += (_, _) =>
        {
            outsideWatch.Stop();
            _menuOpen = false;
            _mouseInside = false;
            HoverZone.Fill = null;
            _lastInside = DateTime.Now;
            StartRendering(0.5);
        };
        m.IsOpen = true;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    /// <summary>True when the mouse pointer is over the (separate) popup window of an open context menu.</summary>
    private static bool CursorOverMenu(ContextMenu menu)
    {
        try
        {
            if (PresentationSource.FromVisual(menu) is not System.Windows.Interop.HwndSource src) return false;
            if (!Win32.GetWindowRect(src.Handle, out var r) || !Win32.GetCursorPos(out var p)) return false;
            return p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
        }
        catch { return false; }
    }

    private static IEnumerable<string> RecentDownloads()
    {
        try
        {
            return new DirectoryInfo(DownloadsPath).EnumerateFileSystemInfos()
                .Where(f => !f.Attributes.HasFlag(FileAttributes.Hidden))
                .OrderByDescending(f => f.LastWriteTime).Take(8).Select(f => f.FullName).ToList();
        }
        catch { return Array.Empty<string>(); }
    }
}

/// <summary>
/// A click-through, non-layered window that only provides the frosted glass behind the dock plate.
/// It is clipped to exactly the plate's rounded rectangle; the plate's anti-aliased border is drawn on top.
/// </summary>
internal sealed class DockBackdropWindow : OverlayWindow
{
    private readonly bool _round;

    public DockBackdropWindow(bool round = true) : base(SurfaceKind.Bar, noActivate: true, useChrome: false)
    {
        _round = round;
        WrapContent = false;
        Width = 10;
        Height = 10;
        Title = "Nimbus Dock Backdrop";
        SourceInitialized += (_, _) => Win32.AddExStyle(Handle, Win32.WS_EX_TRANSPARENT);
    }

    protected override Color GlassTint => ThemeManager.DockTint;

    /// <summary>
    /// Acrylic ignores SetWindowRgn, but it IS clipped by DWM's native rounded corners (8 DIP).
    /// The Dock plate uses a 12 DIP radius and this window is inset 1 DIP, which keeps the blur's
    /// corner arc inside the plate's arc: (12 - 8 - 1)·√2 + 8 ≈ 12.2 ≤ 12 + border.
    /// </summary>
    protected override void ApplyGlass()
    {
        base.ApplyGlass();
        Backdrop.SetCorners(Handle, round: _round, border: null);
    }

    public const double PlateRadius = 14;
    public const double Inset = 2;

}
