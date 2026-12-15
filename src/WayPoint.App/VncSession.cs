using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RemoteViewing.Vnc;

namespace WayPoint.App;

/// <summary>Owns a VNC protocol client independently from its WPF framebuffer view.</summary>
public sealed class VncSession : IDisposable
{
    private readonly object lifecycleLock = new();
    private readonly CancellationTokenSource disposeCancellation = new();
    private readonly Func<CancellationToken, Task>? beforeClientConnectTestHook;
    private bool connectInProgress;
    private int disposed;
    public VncClient Client { get; }

    public VncSession(VncClient client) : this(client, null) { }

    internal VncSession(VncClient client, Func<CancellationToken, Task>? beforeClientConnectTestHook)
    {
        Client = client ?? throw new ArgumentNullException(nameof(client));
        this.beforeClientConnectTestHook = beforeClientConnectTestHook;
    }
    public bool IsConnected => Volatile.Read(ref disposed) == 0 && Client.IsConnected;
    public event Action? Disconnected;

    public async Task ConnectAsync(string host, int port, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("A VNC host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length > 8) throw new ArgumentException("Classic VNC authentication uses at most eight password characters.", nameof(password));
        CancellationToken disposeToken;
        lock (lifecycleLock)
        {
            if (disposed != 0) throw new ObjectDisposedException(nameof(VncSession));
            if (connectInProgress) throw new InvalidOperationException("A VNC connection attempt is already in progress.");
            connectInProgress = true;
            disposeToken = disposeCancellation.Token;
        }

        try
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeToken);
            await ConnectCoreAsync(host, port, password, linkedCancellation.Token).ConfigureAwait(false);
            linkedCancellation.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            bool closeClient;
            lock (lifecycleLock)
            {
                connectInProgress = false;
                closeClient = disposed != 0;
            }
            // Dispose defers Client.Close while Connect(Stream) could still be
            // installing its stream. Once the attempt exits, close again in case
            // it completed concurrently with disposal.
            if (closeClient) CloseClient();
        }
    }

    private async Task ConnectCoreAsync(string host, int port, string password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (lifecycleLock)
        {
            if (disposed != 0) throw new OperationCanceledException("The VNC session was disposed.", cancellationToken);
            Client.Closed -= OnClientClosed;
            Client.Closed += OnClientClosed;
        }
        var passwordChars = password.Length == 0 ? null : password.ToCharArray();
        var options = new VncClientConnectOptions
        {
            Password = passwordChars,
            AutoReconnect = false,
            MaxReconnectAttempts = 0,
            ShareDesktop = true
        };
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler connectedHandler = (_, _) => connected.TrySetResult();
        EventHandler closedBeforeConnectHandler = (_, _) => connected.TrySetException(new IOException("The VNC server closed before the initial session was ready."));
        Client.Connected += connectedHandler;
        Client.Closed += closedBeforeConnectHandler;
        var socket = new TcpClient();
        TcpClient? pendingSocket = socket;
        using var cancellation = cancellationToken.Register(() => _ = Task.Run(() =>
        {
            // Closing the client here can race Connect(Stream): Close may run just
            // before Connect installs the stream, leaving a disposed client with a
            // newly installed stream. Disposing the pending socket also interrupts
            // a synchronous handshake read, and lets the owning path close Client.
            Interlocked.Exchange(ref pendingSocket, null)?.Dispose();
        }));
        bool connectedSuccessfully = false;
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Stream stream = socket.GetStream();
            if (beforeClientConnectTestHook is not null)
                await beforeClientConnectTestHook(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Run(() => Client.Connect(stream, options)).ConfigureAwait(false);
            // Client now owns the stream and the socket it wraps. Atomically retire
            // the pending-socket cleanup handle so cancellation cannot dispose a
            // transferred socket while the session is active.
            Interlocked.Exchange(ref pendingSocket, null);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            connectedSuccessfully = true;
        }
        catch (Exception ex)
        {
            CloseClient();
            Interlocked.Exchange(ref pendingSocket, null)?.Dispose();
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("The VNC connection attempt was canceled.", ex, cancellationToken);
            throw;
        }
        finally
        {
            Client.Connected -= connectedHandler;
            Client.Closed -= closedBeforeConnectHandler;
            if (!connectedSuccessfully) Client.Closed -= OnClientClosed;
            Interlocked.Exchange(ref pendingSocket, null)?.Dispose();
            if (passwordChars is not null) Array.Clear(passwordChars, 0, passwordChars.Length);
        }
    }

    private void OnClientClosed(object? sender, EventArgs e)
    {
        lock (lifecycleLock)
        {
            Client.Closed -= OnClientClosed;
            if (disposed != 0) return;
            try { Disconnected?.Invoke(); } catch { }
        }
    }

    private void CloseClient()
    {
        try { Client.Close(); } catch { }
    }

    public void Dispose()
    {
        bool closeClient;
        lock (lifecycleLock)
        {
            if (disposed != 0) return;
            Volatile.Write(ref disposed, 1);
            Client.Closed -= OnClientClosed;
            closeClient = !connectInProgress;
        }
        disposeCancellation.Cancel();
        if (closeClient) _ = Task.Run(CloseClient);
    }
}
