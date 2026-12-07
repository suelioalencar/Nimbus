using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using GdiRect = System.Drawing.Rectangle;
using ImageLockMode = System.Drawing.Imaging.ImageLockMode;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Image = System.Windows.Controls.Image;
using Rectangle = System.Windows.Shapes.Rectangle;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using Nimbus.Core;
using Nimbus.Native;

namespace Nimbus.WindowControls;

/// <summary>
/// The close and minimise animations of the red and yellow buttons, and the genie back out of the Dock on restore.
/// The window is photographed and the picture is animated in a click-through overlay while the real close or minimise happens underneath,
/// with Windows' own transition switched off for that window. Anything that fails falls back to a plain close or minimise.
/// </summary>
public static class WindowAnimator
{
    private const int Rows = 120;   // mesh rows: enough for a smooth funnel edge
    private const double CloseMs = 170, MinimizeMs = 410, RestoreMs = 370;
    private static readonly HashSet<IntPtr> Busy = new();

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("user32.dll", EntryPoint = "GetWindowRect")] private static extern bool GetWindowRectNative(IntPtr hwnd, out Win32.RECT r);

    public static void Close(IntPtr hwnd) => Run(hwnd, minimize: false);
    public static void Minimize(IntPtr hwnd) => Run(hwnd, minimize: true);

    private static void Plain(IntPtr hwnd, bool minimize)
    {
        if (minimize) WindowTracker.Minimize(hwnd); else WindowTracker.Close(hwnd);
    }


    // ---------- the animation thread
    // Runs on its own thread: closing or minimising makes Nimbus's UI thread busy (the Dock, Stage Manager and menu bar refresh), which
    // would stall the frames.
    private static readonly object Gate = new();
    private static System.Windows.Threading.Dispatcher _disp;

    private static System.Windows.Threading.Dispatcher AnimDispatcher
    {
        get
        {
            lock (Gate)
            {
                if (_disp != null) return _disp;
                using var ready = new ManualResetEventSlim();
                var t = new Thread(() =>
                {
                    _disp = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                    ready.Set();
                    System.Windows.Threading.Dispatcher.Run();
                }) { IsBackground = true, Name = "Nimbus window animations" };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                ready.Wait();
                return _disp;
            }
        }
    }

    /// <summary>Starts the thread and warms up WPF on it, so the first animation is as quick as the others.</summary>
    public static void Warm()
    {
        try
        {
            AnimDispatcher.BeginInvoke(() =>
            {
                var w = new Window { Width = 1, Height = 1, WindowStyle = WindowStyle.None, AllowsTransparency = true, ShowInTaskbar = false };
                new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
                w.Close();
            });
        }
        catch { }
    }

    /// <summary>True while an animation is playing; Nimbus holds back its own window refresh until it ends.</summary>
    public static bool IsPlaying { get { lock (Busy) return Busy.Count > 0; } }

    private static void Release(IntPtr hwnd)
    {
        bool last;
        lock (Busy) { Busy.Remove(hwnd); last = Busy.Count == 0; }
        // The window list was not refreshed during the animation: catch up once.
        if (last) try { System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { WindowTracker.Instance.Refresh(); _primeTimer?.Stop(); _primeTimer?.Start(); }); } catch { }
    }

    // ---------- opening a minimised window again: the genie in reverse
    // A minimised window can't be photographed, so the picture from when it was minimised is kept and played backwards.
    private sealed record Snap(BitmapSource Picture, Win32.RECT Frame, DateTime At);
    private static readonly Dictionary<IntPtr, Snap> Snaps = new();
    private const int MaxPictures = 8;

    private static void Remember(IntPtr hwnd, BitmapSource picture, Win32.RECT frame)
    {
        lock (Snaps)
        {
            Snaps[hwnd] = new Snap(picture, frame, DateTime.Now);
            foreach (var gone in Snaps.Keys.Where(h => !Win32.IsWindow(h)).ToList()) Snaps.Remove(gone);
            // Pictures are big: keep a few. A window that is minimised is the one that will be needed, so those go last.
            while (Snaps.Count > MaxPictures)
            {
                var drop = Snaps.OrderBy(kv => Win32.IsIconic(kv.Key) ? 1 : 0).ThenBy(kv => kv.Value.At).First().Key;
                Snaps.Remove(drop);
            }
        }
    }

    // A window minimised any other way (its own button, Win+Down, a shortcut) is never photographed by Minimize above, so on opening it
    // again there is no picture to play and it just appears. Photograph the window in front once it has stayed there a moment, so there
    // is always a recent picture to play.
    private static System.Windows.Threading.DispatcherTimer _primeTimer;

    public static void StartPriming()
    {
        if (_primeTimer != null) return;
        _primeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _primeTimer.Tick += (_, _) => { _primeTimer.Stop(); Prime(WindowTracker.Instance.ForegroundWindow); };
        WindowTracker.Instance.ForegroundChanged += () =>
        {
            _primeTimer.Stop(); _primeTimer.Start();
            // A window minimised right after it came to the front must already have a picture.
            var fg = WindowTracker.Instance.ForegroundWindow;
            bool has; lock (Snaps) has = Snaps.ContainsKey(fg);
            if (!has) Prime(fg);
        };
        WindowTracker.Instance.ForegroundMoved += _ => { _primeTimer.Stop(); _primeTimer.Start(); };
        WindowTracker.Instance.AppsChanged += () => { try { PrimeMissing(); } catch { } };
        PrimeMissing();
    }

    /// <summary>Windows that were open before Nimbus started, or came up behind others, have never been in front: photograph a few.</summary>
    private static void PrimeMissing()
    {
        int room;
        lock (Snaps) room = MaxPictures - 2 - Snaps.Count;
        if (room <= 0) return;
        foreach (var app in WindowTracker.Instance.Apps.ToList())
            foreach (var w in app.Windows.ToList())
            {
                if (w.Minimized) continue;
                bool has; lock (Snaps) has = Snaps.ContainsKey(w.Hwnd);
                if (has) continue;
                Prime(w.Hwnd);
                if (--room <= 0) return;
            }
    }

    private static void Prime(IntPtr hwnd)
    {
        if (!CanAnimate(hwnd) || IsPlaying) return;
        if (hwnd == IntPtr.Zero) return;
        Win32.RECT frame;
        try { frame = Win32.GetFrameBounds(hwnd); } catch { return; }
        // A recent picture of the window where it still is does not need taking again.
        lock (Snaps)
            if (Snaps.TryGetValue(hwnd, out var old) && DateTime.Now - old.At < TimeSpan.FromSeconds(1)) return;
        try
        {
            AnimDispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (!Win32.IsWindow(hwnd) || Win32.IsIconic(hwnd)) return;
                    var picture = Capture(hwnd, frame);
                    if (picture != null) Remember(hwnd, picture, frame);
                }
                catch { }
            }, System.Windows.Threading.DispatcherPriority.Background);
        }
        catch { }
    }

    /// <summary>
    /// A window that is opening for the first time: it has been shown out of sight (so it could be photographed) and <paramref name="reveal"/>
    /// moves it to its place. Plays the genie out of its Dock icon first; without animations it just calls reveal.
    /// </summary>
    public static void Open(IntPtr hwnd, int targetLeft, int targetTop, Action reveal)
    {
        if (!CanAnimate(hwnd)) { reveal(); return; }
        lock (Busy) { if (!Busy.Add(hwnd)) { reveal(); return; } }
        Win32.RECT frame, wr;
        try { frame = Win32.GetFrameBounds(hwnd); GetWindowRectNative(hwnd, out wr); }
        catch { Release(hwnd); reveal(); return; }
        int dx = targetLeft - wr.Left, dy = targetTop - wr.Top;
        var target = new Win32.RECT(frame.Left + dx, frame.Top + dy, frame.Right + dx, frame.Bottom + dy);
        bool hasDock = App.Instance.TryGetDockIconCenter(hwnd, out var dock, out double dockWidth);
        IntPtr anchor = App.Instance.DockZAnchor();
        try
        {
            AnimDispatcher.BeginInvoke(() =>
            {
                try
                {
                    var picture = Capture(hwnd, frame);
                    if (picture == null) { Release(hwnd); App.Current.Dispatcher.BeginInvoke(reveal); return; }
                    new Player(hwnd, false, target, picture, hasDock, dock, () => Release(hwnd), restore: true, activate: true, anchor: anchor, dockWidthPx: dockWidth,
                               reveal: () => App.Current.Dispatcher.BeginInvoke(reveal)).Start();
                }
                catch (Exception ex) { Log(ex); Release(hwnd); App.Current.Dispatcher.BeginInvoke(reveal); }
            });
        }
        catch (Exception ex) { Log(ex); Release(hwnd); reveal(); }
    }

    /// <summary>Brings a minimised window back out of its Dock icon; a plain restore when there is no picture to play.</summary>
    public static void Restore(IntPtr hwnd, bool activate = true)
    {
        void PlainRestore()
        {
            // A game is never restored with SW_RESTORE (it would come back windowed): ActivateWindow does it the way Alt+Tab does.
            if (!GameDetector.IsGameProcess(hwnd)) Win32.ShowWindowAsync(hwnd, Win32.SW_RESTORE);
            if (activate || GameDetector.IsGameProcess(hwnd)) Win32.ActivateWindow(hwnd);
        }

        Snap snap = null;
        if (SettingsStore.Current.WindowAnimations && !Efficiency.Active && Win32.IsWindow(hwnd) && Win32.IsIconic(hwnd) && !WindowHookInjector.IsAboveUs(hwnd))
            lock (Snaps)
                Snaps.TryGetValue(hwnd, out snap);   // kept: the window may be minimised again without Nimbus seeing it
        if (snap == null || DateTime.Now - snap.At > TimeSpan.FromHours(6))
        {
            PlainRestore(); return;
        }

        lock (Busy) { if (!Busy.Add(hwnd)) return; }
        bool hasDock = App.Instance.TryGetDockIconCenter(hwnd, out var dock, out double dockWidth);   // UI thread only
        IntPtr anchor = App.Instance.DockZAnchor();
        try
        {
            AnimDispatcher.BeginInvoke(() =>
            {
                try { new Player(hwnd, false, snap.Frame, snap.Picture, hasDock, dock, () => Release(hwnd), restore: true, activate: activate, anchor: anchor, dockWidthPx: dockWidth).Start(); }
                catch (Exception ex) { Log(ex); Release(hwnd); PlainRestore(); }
            });
        }
        catch (Exception ex) { Log(ex); Release(hwnd); PlainRestore(); }
    }

    /// <summary>A click on an app's Dock icon: bring its minimised windows back and put the app in front.</summary>
    public static void ShowApp(RunningApp app)
    {
        if (app.Windows.Count == 0) return;
        var first = app.Windows[0].Hwnd;   // the most recently used window
        foreach (var w in app.Windows.Where(w => w.Minimized)) Restore(w.Hwnd, activate: w.Hwnd == first);
        bool animating;
        lock (Busy) animating = Busy.Contains(first);
        if (!animating) WindowTracker.ActivateApp(app);   // an animating window is activated by the animation when it ends
    }

    private static void Run(IntPtr hwnd, bool minimize)
    {
        if (!CanAnimate(hwnd)) { Plain(hwnd, minimize); return; }
        lock (Busy) { if (!Busy.Add(hwnd)) return; }   // a second click while it is still playing

        // Only the UI thread may ask the Dock where the icon is.
        System.Windows.Point dock = default;
        double dockWidth = 0;
        bool hasDock = minimize && App.Instance.TryGetDockIconCenter(hwnd, out dock, out dockWidth);
        IntPtr anchor = App.Instance.DockZAnchor();
        Win32.RECT frame;
        try { frame = Win32.GetFrameBounds(hwnd); }
        catch { Release(hwnd); Plain(hwnd, minimize); return; }

        try
        {
            AnimDispatcher.BeginInvoke(() =>
            {
                try
                {
                    var picture = Capture(hwnd, frame);
                    if (picture == null) { Release(hwnd); Plain(hwnd, minimize); return; }
                    if (minimize) Remember(hwnd, picture, frame);
                    new Player(hwnd, minimize, frame, picture, hasDock, dock, () => Release(hwnd), anchor: anchor, dockWidthPx: dockWidth).Start();
                }
                catch (Exception ex)
                {
                    Log(ex);
                    Release(hwnd);
                    Plain(hwnd, minimize);
                }
            });
        }
        catch (Exception ex)
        {
            Log(ex);
            Release(hwnd);
            Plain(hwnd, minimize);
        }
    }

    // Fall back to the plain action, and leave a trace in the error log.
    private static void Log(Exception ex)
    {
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(SettingsStore.Folder, "error.log"), $"[{DateTime.Now:O}] window animation: {ex}{Environment.NewLine}{Environment.NewLine}"); } catch { }
    }

    private static bool CanAnimate(IntPtr hwnd)
    {
        try
        {
            if (!SettingsStore.Current.WindowAnimations || Efficiency.Active) return false;   // Efficiency mode skips them too
            if (GameDetector.IsGameProcess(hwnd)) return false;   // games are left alone
            if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd) || Win32.IsIconic(hwnd)) return false;
            if (WindowHookInjector.IsAboveUs(hwnd)) return false;   // Windows would refuse the close/minimise anyway
            var f = Win32.GetFrameBounds(hwnd);
            return f.Width >= 160 && f.Height >= 80;
        }
        catch { return false; }
    }

    /// <summary>
    /// PrintWindow doesn't include Nimbus's own button windows, so the Windows buttons would show instead while the window shrinks. The title
    /// bar band is therefore copied from the screen as it really looks.
    /// </summary>
    private static void PasteTitleBarFromScreen(IntPtr dstDc, Win32.RECT windowRect, Win32.RECT frame)
    {
        int band = Math.Min(frame.Height, (int)Math.Ceiling(40 * Win32.GetScaleForMonitorRect(frame)));
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return;
        try
        {
            // CAPTUREBLT includes layered windows such as the buttons.
            BitBlt(dstDc, frame.Left - windowRect.Left, frame.Top - windowRect.Top, frame.Width, band, screen, frame.Left, frame.Top, 0x00CC0020 | 0x40000000);
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    /// <summary>A picture of the window's visible area, or null when it can't be taken.</summary>
    private static BitmapSource Capture(IntPtr hwnd, Win32.RECT frame)
    {
        if (Nimbus.WindowControls.WindowHookInjector.IsExcludedWindow(hwnd)) return null;   // CAD apps flicker when made to redraw into our DC
        if (!GetWindowRectNative(hwnd, out var wr) || wr.Width <= 0 || wr.Height <= 0) return null;
        using var bmp = new Bitmap(wr.Width, wr.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr dc = g.GetHdc();
            bool ok;
            try
            {
                ok = PrintWindow(hwnd, dc, 2 /*PW_RENDERFULLCONTENT: includes GPU-drawn content*/);
                if (ok) PasteTitleBarFromScreen(dc, wr, frame);
            }
            finally { g.ReleaseHdc(dc); }
            if (!ok) return null;
        }

        var data = bmp.LockBits(new GdiRect(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        BitmapSource full;
        try { full = BitmapSource.Create(bmp.Width, bmp.Height, 96, 96, PixelFormats.Bgr32, null, data.Scan0, data.Stride * data.Height, data.Stride); }
        finally { bmp.UnlockBits(data); }
        full.Freeze();

        // The window rectangle includes the invisible resize border and shadow: keep only what is drawn.
        int x = Math.Clamp(frame.Left - wr.Left, 0, bmp.Width - 1), y = Math.Clamp(frame.Top - wr.Top, 0, bmp.Height - 1);
        int w = Math.Min(frame.Width, bmp.Width - x), h = Math.Min(frame.Height, bmp.Height - y);
        if (w < 50 || h < 50) return null;
        var cropped = new CroppedBitmap(full, new Int32Rect(x, y, w, h));
        // PrintWindow leaves alpha at 0: make the picture opaque, or the genie's 3D surface draws it see-through.
        var opaque = new FormatConvertedBitmap(cropped, PixelFormats.Pbgra32, null, 0);
        opaque.Freeze();
        return opaque;
    }

    private sealed class Player
    {
        private readonly IntPtr _hwnd;
        private readonly bool _minimize;
        private readonly Win32.RECT _frame;
        private readonly BitmapSource _picture;
        private readonly Action _done;
        private readonly bool _hasDock;
        private readonly System.Windows.Point _dock;
        private readonly Window _win = new()
        {
            // Not AllowsTransparency: a layered window copies every frame back from the GPU, far too slow for a big window. A glass-frame window is
            // just as see-through and stays on the GPU.
            WindowStyle = WindowStyle.None, Background = Brushes.Transparent, ShowInTaskbar = false,
            ShowActivated = false, Topmost = true, ResizeMode = ResizeMode.NoResize, Focusable = false,
        };
        private readonly Canvas _canvas = new();
        private readonly System.Diagnostics.Stopwatch _clock = new();
        private MeshGeometry3D _mesh;
        private Viewport3D _viewport;
        private Image _image;
        private double _s = 1, _ox, _oy, _tx, _ty;
        private int _frames;

        private readonly bool _restore, _activate;
        private readonly IntPtr _anchor;   // the animation sits just below this window (the Dock); topmost when zero
        private Action _reveal;   // a window opening for the first time: how it comes into place (in place of restoring it)
        private volatile bool _revealed;
        private bool _restoreIssued, _shownSeen;
        private double _issuedAt, _shownAt;

        private readonly double _dockWidthPx;
        private double _tw = 44, _slow = 1;   // Dock icon width in DIPs; 4.3 while Shift is held (slow motion)

        public Player(IntPtr hwnd, bool minimize, Win32.RECT frame, BitmapSource picture, bool hasDock, System.Windows.Point dock, Action done,
                      bool restore = false, bool activate = false, IntPtr anchor = default, double dockWidthPx = 0, Action reveal = null)
        {
            _reveal = reveal;
            _dockWidthPx = dockWidthPx;
            _anchor = anchor;
            _restore = restore; _activate = activate;
            _hwnd = hwnd; _minimize = minimize || restore; _frame = frame; _picture = picture; _hasDock = hasDock; _dock = dock; _done = done;
        }

        public void Start()
        {
            _s = Win32.GetScaleForMonitorRect(_frame);
            var rect = _frame;
            double fw = _frame.Width / _s, fh = _frame.Height / _s;

            // A minimised window goes to its Dock icon, otherwise the bottom centre of the screen.
            double tx = (_frame.Left + _frame.Right) / 2.0, ty;
            if (_minimize)
            {
                if (_hasDock) { tx = _dock.X; ty = _dock.Y; }
                else { var mon = Win32.GetMonitorInfoFor(_hwnd).rcMonitor; ty = mon.Bottom - 24 * _s; }
                // The overlay covers the window and the target.
                rect = new Win32.RECT(Math.Min(rect.Left, (int)tx - 40), Math.Min(rect.Top, (int)ty - 40),
                                      Math.Max(rect.Right, (int)tx + 40), Math.Max(rect.Bottom, (int)ty + 40));
            }
            else ty = 0;

            _ox = (_frame.Left - rect.Left) / _s;
            _oy = (_frame.Top - rect.Top) / _s;
            _tx = (tx - rect.Left) / _s;
            _ty = (ty - rect.Top) / _s;
            _tw = (_hasDock && _dockWidthPx > 0 ? _dockWidthPx : 44 * _s) / _s;
            if ((GetAsyncKeyState(0x10 /*VK_SHIFT*/) & 0x8000) != 0) _slow = 1750.0 / 410.0;

            _win.Width = rect.Width / _s;
            _win.Height = rect.Height / _s;
            _win.Content = _canvas;
            BuildContent(fw, fh);

            System.Windows.Shell.WindowChrome.SetWindowChrome(_win, new System.Windows.Shell.WindowChrome
            {
                GlassFrameThickness = new Thickness(-1), CaptionHeight = 0, ResizeBorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
            });
            var handle = new System.Windows.Interop.WindowInteropHelper(_win).EnsureHandle();
            Win32.AddExStyle(handle, 0x08000000 /*NOACTIVATE*/ | 0x80 /*TOOLWINDOW*/);
            var source = System.Windows.Interop.HwndSource.FromHwnd(handle);
            if (source?.CompositionTarget != null) source.CompositionTarget.BackgroundColor = Colors.Transparent;
            var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Win32.DwmExtendFrameIntoClientArea(handle, ref margins);
            Backdrop.EnableClear(handle);                    // see-through, nothing blurred
            Backdrop.SetCorners(handle, false, null);        // no corners, no border
            // Clicks go through: the window answers the hit test as transparent.
            source?.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == 0x0084 /*WM_NCHITTEST*/) { handled = true; return new IntPtr(-1) /*HTTRANSPARENT*/; }
                return IntPtr.Zero;
            });
            Win32.SetWindowPos(handle, _anchor != IntPtr.Zero ? _anchor : Win32.HWND_TOPMOST, rect.Left, rect.Top, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            _win.Show();
            Win32.SetWindowPos(handle, _anchor != IntPtr.Zero ? _anchor : Win32.HWND_TOPMOST, rect.Left, rect.Top, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

            CompositionTarget.Rendering += OnFrame;
        }

        private void BuildContent(double fw, double fh)
        {
            if (!_minimize)
            {
                _image = new Image
                {
                    Source = _picture, Width = fw, Height = fh, Stretch = Stretch.Fill,
                    RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1, 1),
                    Clip = new RectangleGeometry(new Rect(0, 0, fw, fh), 8, 8),   // Windows 11 corners
                };
                Canvas.SetLeft(_image, _ox);
                Canvas.SetTop(_image, _oy);
                _canvas.Children.Add(_image);
                return;
            }

            // One textured mesh: its edges are straight between rows, so the funnel is smooth.
            double w = _win.Width, h = _win.Height;
            _mesh = new MeshGeometry3D();
            for (int j = 0; j <= Rows; j++)
            {
                double v = (double)j / Rows;
                _mesh.TextureCoordinates.Add(new System.Windows.Point(0, v));
                _mesh.TextureCoordinates.Add(new System.Windows.Point(1, v));
            }
            for (int i = 0; i < Rows; i++)
            {
                int a = 2 * i, b = a + 1, c = a + 2, d = a + 3;   // top-left, top-right, bottom-left, bottom-right
                _mesh.TriangleIndices.Add(a); _mesh.TriangleIndices.Add(c); _mesh.TriangleIndices.Add(d);
                _mesh.TriangleIndices.Add(a); _mesh.TriangleIndices.Add(d); _mesh.TriangleIndices.Add(b);
            }
            var brush = new ImageBrush(_picture) { Stretch = Stretch.Fill };
            brush.Freeze();
            var material = new DiffuseMaterial(brush);    // with a white ambient light: the picture as it is, alpha included
            var model = new GeometryModel3D(_mesh, material) { BackMaterial = material };
            var group = new Model3DGroup();
            group.Children.Add(new AmbientLight(Colors.White));
            group.Children.Add(model);
            _viewport = new Viewport3D
            {
                Width = w, Height = h, ClipToBounds = true, IsHitTestVisible = false,
                // World x/y are the overlay's DIP coordinates (y up); the camera looks straight at it.
                Camera = new OrthographicCamera(new Point3D(w / 2, -h / 2, 10), new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), w),
            };
            _viewport.Children.Add(new ModelVisual3D { Content = group });
            _canvas.Children.Add(_viewport);
            Layout(0);
        }

        private void OnFrame(object sender, EventArgs e)
        {
            // The first frame has drawn the picture over the window: only now do the real thing, so nothing flashes.
            if (_frames++ == 0)
            {
                _clock.Start();
                if (!_restore) DoAction();
                return;
            }

            if (_restore) { OnRestoreFrame(); return; }

            double ms = _minimize ? MinimizeMs * _slow : CloseMs;
            double t = Math.Min(_clock.Elapsed.TotalMilliseconds / ms, 1);
            if (_minimize) Layout(t); else Fade(t);

            if (t >= 1) Finish();
        }

        /// <summary>The genie backwards: the funnel opens out of the Dock icon, then the real window comes back under the full picture.</summary>
        private void OnRestoreFrame()
        {
            double el = _clock.Elapsed.TotalMilliseconds;
            if (!_restoreIssued)
            {
                double t = Math.Min(el / (RestoreMs * _slow), 1);
                Layout(1 - EaseOutCubic(t));   // opens fast, settles gently
                if (t >= 1)
                {
                    _restoreIssued = true;
                    _issuedAt = el;
                    if (_reveal != null) { _reveal(); _revealed = true; }
                    else
                    {
                        try
                        {
                            int on = 1;
                            Win32.DwmSetWindowAttribute(_hwnd, 3 /*DWMWA_TRANSITIONS_FORCEDISABLED*/, ref on, sizeof(int));
                        }
                        catch { }
                        Win32.ShowWindowAsync(_hwnd, Win32.SW_RESTORE);
                    }
                }
                return;
            }

            // The picture stays until the window is back and has painted, or a second has gone by.
            if (!_shownSeen && (_reveal != null ? _revealed : !Win32.IsIconic(_hwnd)))
            {
                _shownSeen = true;
                _shownAt = el;
                if (_activate && _reveal == null) Win32.ActivateWindow(_hwnd);
            }
            if ((_shownSeen && el - _shownAt > 120) || el - _issuedAt > 800) Finish();
        }

        private void Fade(double t)
        {
            double e = t * t;                       // ease in
            double k = 1 - 0.07 * e;
            var st = (ScaleTransform)_image.RenderTransform;
            st.ScaleX = st.ScaleY = k;
            _image.Opacity = 1 - e;
        }

        private static double Lerp(double a, double b, double t) => a + (b - a) * t;
        private static double Clamp01(double t) => Math.Clamp(t, 0, 1);
        private static double EaseInCubic(double t) { t = Clamp01(t); return t * t * t; }
        private static double EaseOutCubic(double t) { t = Clamp01(t); return 1 - Math.Pow(1 - t, 3); }
        private static double EaseInOutCubic(double t) { t = Clamp01(t); return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2; }

        /// <summary>
        /// The genie. p: 0 = the window as it is, 1 = swallowed by the Dock icon. The bottom edge reaches the icon first and the top follows;
        /// each row narrows towards the icon's width along a cosine of its height, ending in a thin neck.
        /// </summary>
        private void Layout(double p)
        {
            double fw = _frame.Width / _s, fh = _frame.Height / _s;
            double x0 = _ox, x1 = _ox + fw, y0 = _oy, y1 = _oy + fh;

            double tBottom = EaseInOutCubic(p / 0.62);
            double tTop = EaseInCubic((p - 0.26) / 0.74);
            double curTop = Lerp(y0, _ty, tTop);
            double curBottom = Lerp(y1, _ty, tBottom);
            double pinch = EaseOutCubic(p / 0.38);
            double span = Math.Max(_ty - y0, 80);

            var pts = new Point3DCollection(2 * (Rows + 1));
            double prevY = double.NegativeInfinity;
            for (int j = 0; j <= Rows; j++)
            {
                double v = (double)j / Rows;                       // 0 = top of the picture, 1 = bottom
                double sy = Lerp(curTop, curBottom, v);
                sy = Math.Max(sy, prevY + 0.01);                   // rows never cross, even if the Dock is above the window's bottom
                prevY = sy;
                double h = Clamp01((sy - y0) / span);              // how far down towards the icon this row is
                double narrow = (0.5 - 0.5 * Math.Cos(Math.PI * h)) * pinch;
                double left = Lerp(x0, _tx - _tw / 2, narrow);
                double right = Lerp(x1, _tx + _tw / 2, narrow);
                pts.Add(new Point3D(left, -sy, 0));
                pts.Add(new Point3D(right, -sy, 0));
            }
            _mesh.Positions = pts;
            _viewport.Opacity = p > 0.88 ? Clamp01((1 - p) / 0.12) : 1;
        }

        private bool _hiddenFirst;

        private void DoAction()
        {
            try
            {
                // Windows' own close/minimise animation would play under ours: switch it off for this window for a moment.
                int on = 1;
                Win32.DwmSetWindowAttribute(_hwnd, 3 /*DWMWA_TRANSITIONS_FORCEDISABLED*/, ref on, sizeof(int));
            }
            catch { }
            // A Windows app (Calculator, Settings: ApplicationFrameWindow) hides with a ghost of the window that fades out above everything,
            // ours included. The ghost has the app's own minimise, maximise and close buttons and none of ours, so they showed for a moment.
            // Hiding the window first, with Windows' animation switched off, leaves no ghost; then the close goes to it as usual.
            if (!_minimize && IsAppFrame(_hwnd))
            {
                try { Win32.ShowWindowAsync(_hwnd, Win32.SW_HIDE); _hiddenFirst = true; } catch { }
            }
            Plain(_hwnd, _minimize);
        }

        private static bool IsAppFrame(IntPtr hwnd)
        {
            try
            {
                var cls = new System.Text.StringBuilder(64);
                Win32.GetClassName(hwnd, cls, 64);
                return cls.ToString() == "ApplicationFrameWindow";
            }
            catch { return false; }
        }

        private void Finish()
        {
            CompositionTarget.Rendering -= OnFrame;
            try { _win.Close(); } catch { }
            _done();

            // Give the window time to go (or to refuse, e.g. a "save changes?" box), then restore Windows' transitions.
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    if (Win32.IsWindow(_hwnd))
                    {
                        int off = 0;
                        Win32.DwmSetWindowAttribute(_hwnd, 3, ref off, sizeof(int));
                        // The app did not close (e.g. "save changes?"): it must not stay hidden. A Windows app takes a while to go.
                        if (_hiddenFirst)
                        {
                            var again = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
                            again.Tick += (_, _) =>
                            {
                                again.Stop();
                                try { if (Win32.IsWindow(_hwnd)) Win32.ShowWindowAsync(_hwnd, 8 /*SW_SHOWNA*/); } catch { }
                            };
                            again.Start();
                        }
                    }
                }
                catch { }
            };
            timer.Start();
        }
    }
}
