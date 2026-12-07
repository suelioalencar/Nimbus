using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Nimbus.Native;

/// <summary>
/// Calls back when anything under a registry key changes (RegNotifyChangeKeyValue, re-armed after every change).
/// Thread-agnostic, so the wait runs on the thread pool. If the key cannot be watched, Watching is false and the
/// caller keeps polling.
/// </summary>
internal sealed class RegistryWatcher : IDisposable
{
    private const int REG_NOTIFY_CHANGE_NAME = 0x1, REG_NOTIFY_CHANGE_LAST_SET = 0x4, REG_NOTIFY_THREAD_AGNOSTIC = 0x10000000;

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool watchSubtree, int filter, SafeWaitHandle evt, bool async);

    private readonly RegistryKey _key;
    private readonly AutoResetEvent _event = new(false);
    private readonly Action _changed;
    private RegisteredWaitHandle _wait;
    private volatile bool _disposed;

    public bool Watching { get; private set; }

    public RegistryWatcher(RegistryKey root, string path, Action changed)
    {
        _changed = changed;
        try
        {
            _key = root.OpenSubKey(path, RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.Notify | RegistryRights.ReadKey);
            Watching = _key != null && Arm();
        }
        catch { Watching = false; }
    }

    private bool Arm()
    {
        if (_disposed) return false;
        int rc = RegNotifyChangeKeyValue(_key.Handle, true,
            REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_THREAD_AGNOSTIC, _event.SafeWaitHandle, true);
        if (rc != 0) return false;
        _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) => OnSignal(), null, Timeout.Infinite, executeOnlyOnce: true);
        return true;
    }

    private void OnSignal()
    {
        if (_disposed) return;
        _wait?.Unregister(null);
        Watching = Arm();      // re-arm before reporting, so a change made meanwhile is not missed
        try { _changed(); } catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        Watching = false;
        _wait?.Unregister(null);
        _key?.Dispose();       // closing the key ends the registration (Windows signals the event once)
        _event.Dispose();
    }
}
