using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Nimbus.Launcher;

/// <summary>
/// Asks a running Everything (voidtools) for file names over its window-message IPC, the same protocol its SDK DLL uses
/// (EVERYTHING_IPC_COPYDATA_QUERY2W), so no DLL has to ship. Everything reads the NTFS file table and journal itself, so
/// Nimbus needs no index of its own while Everything runs. One background thread owns the reply window and runs the queries.
/// </summary>
public static class EverythingClient
{
    public readonly record struct Item(string Name, string Path, bool IsFolder, long Size, DateTime ModifiedUtc);

    private const string EverythingClass = "EVERYTHING_TASKBAR_NOTIFICATION";
    private const int WM_COPYDATA = 0x004A;
    private const int WM_USER = 0x0400;
    private const int EVERYTHING_IPC_IS_DB_LOADED = 401;
    private const int EVERYTHING_IPC_COPYDATA_QUERY2W = 18;
    private const uint ReplyId = 0x4E494D42;   // "NIMB": tells our replies apart

    private const uint REQUEST_FILE_NAME = 0x1, REQUEST_PATH = 0x2, REQUEST_FULL_PATH = 0x4, REQUEST_EXTENSION = 0x8,
        REQUEST_SIZE = 0x10, REQUEST_DATE_CREATED = 0x20, REQUEST_DATE_MODIFIED = 0x40, REQUEST_DATE_ACCESSED = 0x80,
        REQUEST_ATTRIBUTES = 0x100;
    private const uint ITEM_FOLDER = 0x1, ITEM_DRIVE = 0x2;
    public const uint SortNameAscending = 1;
    public const uint SortDateModifiedDescending = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style; public WndProc lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName;
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WNDCLASS wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjects(uint count, IntPtr[] handles, bool waitAll, uint ms, uint wakeMask);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);

    private const uint SMTO_ABORTIFHUNG = 0x2;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private static readonly object Gate = new();
    private static Thread _thread;
    private static IntPtr _replyHwnd;
    private static WndProc _proc;   // kept alive: the window calls it
    private static byte[] _reply;
    private static readonly AutoResetEvent Ready = new(false);
    private static readonly BlockingQueue Requests = new();

    /// <summary>Everything is running and its database is loaded.</summary>
    public static bool IsAvailable
    {
        get
        {
            IntPtr hwnd = FindWindow(EverythingClass, null);
            if (hwnd == IntPtr.Zero) return false;
            return SendMessageTimeout(hwnd, WM_USER, (IntPtr)EVERYTHING_IPC_IS_DB_LOADED, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out var loaded) != IntPtr.Zero
                   && loaded != IntPtr.Zero;
        }
    }

    /// <summary>Runs <paramref name="search"/> (Everything syntax) and returns up to <paramref name="max"/> items, or null when Everything did not answer.</summary>
    public static List<Item> Query(string search, int max, uint sort = SortDateModifiedDescending, int timeoutMs = 3000) =>
        Query(search, max, out _, sort, timeoutMs);

    /// <summary>As <see cref="Query(string, int, uint, int)"/>, also giving how many items match in all (more than returned when capped).</summary>
    public static List<Item> Query(string search, int max, out int total, uint sort = SortDateModifiedDescending, int timeoutMs = 3000)
    {
        total = 0;
        IntPtr everything = FindWindow(EverythingClass, null);
        if (everything == IntPtr.Zero) return null;
        EnsureThread();
        var req = new Request { Search = search, Max = max, Sort = sort, TimeoutMs = timeoutMs, Everything = everything };
        Requests.Add(req);
        if (!req.Done.Wait(timeoutMs + 1000)) return null;
        total = req.Total;
        return req.Result;
    }

    /// <summary>
    /// The items to rank for a search box: every match when there are few (sorted by name, the fastest order in Everything 1.5),
    /// otherwise the first by name plus the most recently changed. Null when Everything did not answer.
    /// </summary>
    public static List<Item> QueryForRanking(string search, int perPass = 300)
    {
        var first = Query(search, perPass, out int total, SortNameAscending);
        if (first == null || total <= first.Count) return first;

        var recent = Query(search, perPass, SortDateModifiedDescending);
        if (recent == null) return first;
        var seen = new HashSet<string>(first.Select(i => i.Path + "\\" + i.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var i in recent)
            if (seen.Add(i.Path + "\\" + i.Name)) first.Add(i);
        return first;
    }

    private sealed class Request
    {
        public string Search; public int Max; public uint Sort; public int TimeoutMs; public IntPtr Everything;
        public List<Item> Result;
        public int Total;
        public readonly ManualResetEventSlim Done = new(false);
    }

    private sealed class BlockingQueue
    {
        private readonly Queue<Request> _q = new();
        private readonly AutoResetEvent _signal = new(false);
        public WaitHandle Signal => _signal;
        public void Add(Request r) { lock (_q) _q.Enqueue(r); _signal.Set(); }
        public Request TryTake() { lock (_q) return _q.Count > 0 ? _q.Dequeue() : null; }
    }

    private static void EnsureThread()
    {
        lock (Gate)
        {
            if (_thread != null) return;
            _thread = new Thread(ThreadMain) { IsBackground = true, Name = "Everything IPC" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            Ready.WaitOne(3000);
        }
    }

    private static void ThreadMain()
    {
        _proc = WindowProc;
        var wc = new WNDCLASS { lpfnWndProc = _proc, hInstance = GetModuleHandle(null), lpszClassName = "NimbusEverythingReply" };
        RegisterClass(ref wc);
        _replyHwnd = CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        // Everything may run elevated (as its service's client): let its reply through.
        ChangeWindowMessageFilterEx(_replyHwnd, WM_COPYDATA, 1 /*MSGFLT_ALLOW*/, IntPtr.Zero);
        Ready.Set();

        var handles = new[] { Requests.Signal.SafeWaitHandle.DangerousGetHandle() };
        while (true)
        {
            MsgWaitForMultipleObjects(1, handles, false, 0xFFFFFFFF, 0x04FF /*QS_ALLINPUT*/);
            Pump();
            Request req;
            while ((req = Requests.TryTake()) != null)
            {
                try { req.Result = Run(req, out req.Total); } catch { req.Result = null; }
                req.Done.Set();
            }
        }
    }

    private static void Pump()
    {
        while (PeekMessage(out var m, IntPtr.Zero, 0, 0, 1 /*PM_REMOVE*/))
        {
            TranslateMessage(ref m);
            DispatchMessage(ref m);
        }
    }

    private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_COPYDATA)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            if ((uint)cds.dwData.ToInt64() == ReplyId && cds.cbData > 0 && cds.lpData != IntPtr.Zero)
            {
                var bytes = new byte[cds.cbData];
                Marshal.Copy(cds.lpData, bytes, 0, cds.cbData);
                _reply = bytes;
                return (IntPtr)1;
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static List<Item> Run(Request req, out int total)
    {
        total = 0;
        _reply = null;
        uint flags = REQUEST_FILE_NAME | REQUEST_PATH | REQUEST_SIZE | REQUEST_DATE_MODIFIED;

        // EVERYTHING_IPC_QUERY2: reply_hwnd, reply_copydata_message, search_flags, offset, max_results, request_flags, sort_type, then the text.
        byte[] text = Encoding.Unicode.GetBytes(req.Search + "\0");
        byte[] payload = new byte[28 + text.Length];
        BitConverter.TryWriteBytes(payload.AsSpan(0), (uint)_replyHwnd.ToInt64());
        BitConverter.TryWriteBytes(payload.AsSpan(4), ReplyId);
        BitConverter.TryWriteBytes(payload.AsSpan(8), 0u);
        BitConverter.TryWriteBytes(payload.AsSpan(12), 0u);
        BitConverter.TryWriteBytes(payload.AsSpan(16), (uint)Math.Max(1, req.Max));
        BitConverter.TryWriteBytes(payload.AsSpan(20), flags);
        BitConverter.TryWriteBytes(payload.AsSpan(24), req.Sort);
        Buffer.BlockCopy(text, 0, payload, 28, text.Length);

        var mem = Marshal.AllocHGlobal(payload.Length);
        try
        {
            Marshal.Copy(payload, 0, mem, payload.Length);
            var cds = new COPYDATASTRUCT { dwData = (IntPtr)EVERYTHING_IPC_COPYDATA_QUERY2W, cbData = payload.Length, lpData = mem };
            if (SendMessageTimeout(req.Everything, WM_COPYDATA, _replyHwnd, ref cds, SMTO_ABORTIFHUNG, (uint)req.TimeoutMs, out var accepted) == IntPtr.Zero
                || accepted == IntPtr.Zero)
                return null;
        }
        finally { Marshal.FreeHGlobal(mem); }

        // The answer comes back as a WM_COPYDATA to our window.
        long deadline = Environment.TickCount64 + req.TimeoutMs;
        while (_reply == null)
        {
            long left = deadline - Environment.TickCount64;
            if (left <= 0) return null;
            MsgWaitForMultipleObjects(0, null, false, (uint)left, 0x04FF);
            Pump();
        }
        if (_reply.Length >= 4) total = (int)BitConverter.ToUInt32(_reply, 0);
        return Parse(_reply);
    }

    /// <summary>Reads an EVERYTHING_IPC_LIST2: a header, then (flags, data offset) per item, then each item's fields in request-flag order.</summary>
    private static List<Item> Parse(byte[] b)
    {
        var list = new List<Item>();
        if (b.Length < 20) return list;
        uint numItems = BitConverter.ToUInt32(b, 4);
        uint flags = BitConverter.ToUInt32(b, 12);
        for (int i = 0; i < numItems; i++)
        {
            int at = 20 + i * 8;
            if (at + 8 > b.Length) break;
            uint itemFlags = BitConverter.ToUInt32(b, at);
            int p = (int)BitConverter.ToUInt32(b, at + 4);
            string name = null, path = null;
            long size = -1;
            DateTime modified = DateTime.MinValue;
            if ((flags & REQUEST_FILE_NAME) != 0) name = ReadString(b, ref p);
            if ((flags & REQUEST_PATH) != 0) path = ReadString(b, ref p);
            if ((flags & REQUEST_FULL_PATH) != 0) ReadString(b, ref p);
            if ((flags & REQUEST_EXTENSION) != 0) ReadString(b, ref p);
            if ((flags & REQUEST_SIZE) != 0) { size = BitConverter.ToInt64(b, p); p += 8; }
            if ((flags & REQUEST_DATE_CREATED) != 0) p += 8;
            if ((flags & REQUEST_DATE_MODIFIED) != 0)
            {
                long ft = BitConverter.ToInt64(b, p); p += 8;
                if (ft > 0 && ft != -1) { try { modified = DateTime.FromFileTimeUtc(ft); } catch { } }
            }
            if (name == null || (itemFlags & ITEM_DRIVE) != 0) continue;
            list.Add(new Item(name, path ?? "", (itemFlags & ITEM_FOLDER) != 0, size, modified));
        }
        return list;
    }

    private static string ReadString(byte[] b, ref int p)
    {
        int len = (int)BitConverter.ToUInt32(b, p);
        p += 4;
        string s = Encoding.Unicode.GetString(b, p, len * 2);
        p += (len + 1) * 2;
        return s;
    }
}
