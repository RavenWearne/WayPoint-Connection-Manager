using System.Text;
using System.Threading.Channels;
using System.Windows.Threading;
using VirtualTerminal.Session;

namespace WayPoint.App;

/// <summary>Connects VirtualTerminal's VT screen buffer and input to WayPoint's verified SSH shell.</summary>
internal sealed class SshVirtualTerminalSession : TerminalSession
{
    private readonly SshSession transport;
    private readonly Dispatcher dispatcher;
    private readonly Channel<SshTerminalOperation> outgoing = Channel.CreateUnbounded<SshTerminalOperation>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly CancellationTokenSource stop = new();
    private readonly Task outgoingTask;
    private int disconnected;
    private int disposed;

    internal SshVirtualTerminalSession(SshSession transport, Dispatcher dispatcher)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        InputAvailable += OnTerminalReplyAvailable;
        outgoingTask = Task.Run(ProcessOutgoingAsync);
    }

    internal void FeedOutput(string text)
    {
        if (string.IsNullOrEmpty(text) || Volatile.Read(ref disposed) != 0) return;
        if (!dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                _ = dispatcher.BeginInvoke(new Action(() => FeedOutput(text)), DispatcherPriority.Background);
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Decoder.Write(bytes);
        NotifyBufferUpdated();
    }

    internal void MarkDisconnected()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (Interlocked.Exchange(ref disconnected, 1) != 0) return;
        if (dispatcher.CheckAccess()) NotifyDisconnected();
        else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            _ = dispatcher.BeginInvoke(new Action(NotifyDisconnected), DispatcherPriority.Background);
    }

    public override void Write(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref disconnected) != 0 || data.IsEmpty) return;
        if (!outgoing.Writer.TryWrite(new SshTerminalOperation(data.ToArray(), 0, 0)))
            MarkDisconnected();
    }

    public override void Resize(ushort columns, ushort rows, bool pushScrollback)
    {
        base.Resize(columns, rows, pushScrollback);
        if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref disconnected) != 0 || columns == 0 || rows == 0) return;
        if (!outgoing.Writer.TryWrite(new SshTerminalOperation(null, columns, rows)))
            MarkDisconnected();
    }

    private void OnTerminalReplyAvailable(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref disconnected) != 0) return;

        // VT responses such as device status reports are protocol feedback from the
        // emulator. Forward them to the remote PTY so full-screen applications can
        // query terminal state and continue rendering correctly.
        byte[] reply = ReadAll();
        if (reply.Length > 0 && !outgoing.Writer.TryWrite(new SshTerminalOperation(reply, 0, 0)))
            MarkDisconnected();
    }

    private async Task ProcessOutgoingAsync()
    {
        try
        {
            await foreach (SshTerminalOperation operation in outgoing.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                if (operation.Data is not null)
                    await transport.SendBytesAsync(operation.Data, stop.Token).ConfigureAwait(false);
                else
                    await transport.ResizeTerminalAsync(operation.Columns, operation.Rows, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("SSH terminal transport operation failed", ex);
            MarkDisconnected();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            InputAvailable -= OnTerminalReplyAvailable;
            outgoing.Writer.TryComplete();
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            _ = outgoingTask.ContinueWith(_ => stop.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private sealed record SshTerminalOperation(byte[]? Data, ushort Columns, ushort Rows);
}
