namespace WayPoint.App;

/// <summary>Arbitrates remote closure and local disposal so the session closes exactly once.</summary>
internal sealed class SshSessionLifecycle
{
    private const int Connected = 0;
    private const int RemoteClosed = 1;
    private const int Disposed = 2;
    private int state;

    public bool IsConnected => Volatile.Read(ref state) == Connected;
    public bool IsDisposed => Volatile.Read(ref state) == Disposed;
    public bool TryMarkRemoteClosed() => Interlocked.CompareExchange(ref state, RemoteClosed, Connected) == Connected;
    public bool TryBeginDispose() => Interlocked.Exchange(ref state, Disposed) != Disposed;
}
