namespace Nimbus.Core;

/// <summary>
/// Decides when a polled value needs reading again: after Windows says it changed, and in any case once per safety
/// interval (in case a change notification is missed). Changed() may be called from any thread.
/// Kept free of WPF (and linked into the tests).
/// </summary>
public sealed class ChangeGate
{
    private readonly TimeSpan _maxAge;
    private long _version = 1;          // bumped by every change
    private long _readVersion;          // the version the last read saw
    private DateTime _readAt = DateTime.MinValue;

    public ChangeGate(TimeSpan maxAge) => _maxAge = maxAge;

    public void Changed() => Interlocked.Increment(ref _version);

    public bool ShouldRead(DateTime now) =>
        Interlocked.Read(ref _version) != _readVersion || now < _readAt || now - _readAt >= _maxAge;

    /// <summary>Call before reading; pass the result to EndRead, so a change that lands mid-read is kept.</summary>
    public long BeginRead() => Interlocked.Read(ref _version);

    public void EndRead(long token, DateTime now) { _readVersion = token; _readAt = now; }

    public void Read(DateTime now) => EndRead(BeginRead(), now);
}
