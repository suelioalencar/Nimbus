using System.Runtime.InteropServices;
using System.Text;

namespace Nimbus.Native;

/// <summary>
/// A tiny read-only window onto SQLite files, using the copy of SQLite that ships with Windows (winsqlite3.dll),
/// so nothing extra has to be installed. Used to read the list of notifications Windows keeps.
/// </summary>
internal sealed class WinSqlite : IDisposable
{
    private const string Lib = "winsqlite3.dll";
    private const int OpenReadOnly = 0x1, OpenUri = 0x40, SqliteRow = 100;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(IntPtr stmt, int col);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int col);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

    private IntPtr _db;

    /// <summary>Opens the file read-only; null when it can't be opened.</summary>
    public static WinSqlite OpenRead(string path)
    {
        try
        {
            string uri = "file:" + path.Replace('\\', '/') + "?mode=ro";
            if (sqlite3_open_v2(Utf8(uri), out var db, OpenReadOnly | OpenUri, IntPtr.Zero) != 0 || db == IntPtr.Zero)
            {
                if (db != IntPtr.Zero) sqlite3_close(db);
                return null;
            }
            sqlite3_busy_timeout(db, 300);
            return new WinSqlite { _db = db };
        }
        catch { return null; }   // winsqlite3.dll not there
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

    /// <summary>Runs a query; each row is handed over as a reader of its columns (integers and text/blobs as UTF-8 text).</summary>
    public bool Query(string sql, Action<Row> onRow, params long[] args)
    {
        IntPtr stmt = IntPtr.Zero;
        try
        {
            var bytes = Utf8(sql);
            if (sqlite3_prepare_v2(_db, bytes, -1, out stmt, IntPtr.Zero) != 0 || stmt == IntPtr.Zero) return false;
            for (int i = 0; i < args.Length; i++) sqlite3_bind_int64(stmt, i + 1, args[i]);
            while (sqlite3_step(stmt) == SqliteRow) onRow(new Row(stmt));
            return true;
        }
        catch { return false; }
        finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
    }

    public readonly struct Row
    {
        private readonly IntPtr _s;
        internal Row(IntPtr s) { _s = s; }
        public long Int(int col) => sqlite3_column_int64(_s, col);

        public string Text(int col)
        {
            IntPtr p = sqlite3_column_blob(_s, col);
            int n = sqlite3_column_bytes(_s, col);
            if (p == IntPtr.Zero || n <= 0) return "";
            var buf = new byte[n];
            Marshal.Copy(p, buf, 0, n);
            return Encoding.UTF8.GetString(buf);
        }
    }

    public void Dispose()
    {
        if (_db != IntPtr.Zero) { sqlite3_close(_db); _db = IntPtr.Zero; }
    }
}
