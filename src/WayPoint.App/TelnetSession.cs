using System.Net.Sockets;
using System.Diagnostics;
using System.Text;

namespace WayPoint.App;

/// <summary>Small asynchronous Telnet client with option negotiation and bounded connection setup.</summary>
public sealed class TelnetSession : IDisposable
{
    private const byte Iac = 255, Se = 240, Sb = 250, Will = 251, Wont = 252, Do = 253, Dont = 254;
    private const byte Echo = 1, SuppressGoAhead = 3, TerminalType = 24, WindowSize = 31, TerminalTypeSend = 1, TerminalTypeIs = 0;
    private const int MaximumSubnegotiationBytes = 4096;
    private static readonly TimeSpan SubnegotiationDeadline = TimeSpan.FromSeconds(10);
    private static readonly Encoding Utf8 = new UTF8Encoding(false, false);
    private readonly TcpClient client;
    private readonly NetworkStream stream;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly object readerGate = new();
    private Task readerTask = Task.CompletedTask;
    private Action<string>? outputReceived;
    private bool readerStarted;
    private readonly HashSet<byte> requestedRemoteOptions = [SuppressGoAhead];
    private readonly HashSet<byte> requestedLocalOptions = [TerminalType, WindowSize];
    private readonly HashSet<byte> enabledRemoteOptions = [];
    private readonly HashSet<byte> enabledLocalOptions = [];
    private readonly HashSet<byte> refusedRemoteOptions = [];
    private readonly HashSet<byte> refusedLocalOptions = [];
    private int disposed;
    private int disconnectedRaised;

    private TelnetSession(TcpClient client)
    {
        this.client = client;
        stream = client.GetStream();
    }

    public bool IsConnected => Volatile.Read(ref disposed) == 0 && client.Connected && Volatile.Read(ref disconnectedRaised) == 0;
    public event Action<string>? OutputReceived
    {
        add
        {
            if (value is null) return;
            TaskCompletionSource? startReader = null;
            lock (readerGate)
            {
                if (Volatile.Read(ref disposed) != 0) return;
                outputReceived += value;
                if (!readerStarted)
                {
                    readerStarted = true;
                    startReader = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    readerTask = StartReaderAsync(startReader.Task);
                }
            }
            startReader?.TrySetResult();
        }
        remove
        {
            lock (readerGate) outputReceived -= value;
        }
    }
    public event Action? Disconnected;

    private async Task StartReaderAsync(Task startSignal)
    {
        await startSignal.ConfigureAwait(false);
        await ReadLoopAsync().ConfigureAwait(false);
    }

    public static async Task<TelnetSession> ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("A Telnet host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var client = new TcpClient { NoDelay = true };
        TelnetSession? session = null;
        try
        {
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            session = new TelnetSession(client);
            await session.WriteBytesAsync([Iac, Do, SuppressGoAhead, Iac, Will, TerminalType, Iac, Will, WindowSize], timeout.Token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (session is null) client.Dispose(); else session.Dispose();
            throw;
        }
    }

    /// <summary>Sends one terminal line with Telnet CR-LF line termination.</summary>
    public async Task SendLineAsync(string line, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(line);
        var content = Utf8.GetBytes(line.Replace("\r", "", StringComparison.Ordinal) + "\r\n");
        var escaped = new List<byte>(content.Length + 8);
        foreach (byte value in content)
        {
            escaped.Add(value);
            if (value == Iac) escaped.Add(Iac);
        }
        await WriteBytesAsync(escaped.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        var decoder = Utf8.GetDecoder();
        var buffer = new byte[2048];
        var textBytes = new List<byte>(buffer.Length);
        var subnegotiation = new List<byte>(32);
        byte state = 0, command = 0, subnegotiationOption = 0;
        bool inSubnegotiation = false, subnegotiationIac = false;
        long? subnegotiationDeadline = null;
        void AddSubnegotiationByte(byte value)
        {
            if (subnegotiation.Count >= MaximumSubnegotiationBytes)
                throw new InvalidDataException("The Telnet peer exceeded the subnegotiation frame limit.");
            subnegotiation.Add(value);
        }
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                if (inSubnegotiation)
                {
                    long remainingTicks = subnegotiationDeadline.GetValueOrDefault() - Stopwatch.GetTimestamp();
                    TimeSpan remaining = TimeSpan.FromSeconds(remainingTicks / (double)Stopwatch.Frequency);
                    if (remaining <= TimeSpan.Zero) throw new TimeoutException("The Telnet peer did not complete its subnegotiation frame in time.");
                    readCancellation.CancelAfter(remaining);
                }
                int count;
                try { count = await stream.ReadAsync(buffer, readCancellation.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested && inSubnegotiation)
                { throw new TimeoutException("The Telnet peer did not complete its subnegotiation frame in time."); }
                if (count == 0) break;
                for (int i = 0; i < count; i++)
                {
                    byte value = buffer[i];
                    if (inSubnegotiation)
                    {
                        if (subnegotiationIac)
                        {
                            subnegotiationIac = false;
                            if (value == Se)
                            {
                                await HandleSubnegotiationAsync(subnegotiationOption, subnegotiation.ToArray(), stop.Token).ConfigureAwait(false);
                                subnegotiation.Clear();
                                inSubnegotiation = false;
                                subnegotiationDeadline = null;
                            }
                            else if (value == Iac) AddSubnegotiationByte(Iac);
                            continue;
                        }
                        if (value == Iac) subnegotiationIac = true;
                        else AddSubnegotiationByte(value);
                        continue;
                    }

                    if (state == 1)
                    {
                        state = 0;
                        if (value is Will or Wont or Do or Dont) { command = value; state = 2; }
                        else if (value == Sb) state = 3;
                        else if (value == Iac) textBytes.Add(Iac);
                        continue;
                    }
                    if (state == 2)
                    {
                        state = 0;
                        await HandleOptionAsync(command, value, stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    if (state == 3)
                    {
                        subnegotiationOption = value;
                        subnegotiation.Clear();
                        inSubnegotiation = true;
                        subnegotiationDeadline = Stopwatch.GetTimestamp() + (long)(SubnegotiationDeadline.TotalSeconds * Stopwatch.Frequency);
                        state = 0;
                        continue;
                    }
                    if (value == Iac) state = 1;
                    else textBytes.Add(value);
                }

                if (textBytes.Count > 0)
                {
                    var chars = new char[decoder.GetCharCount(textBytes.ToArray(), 0, textBytes.Count, false)];
                    int written = decoder.GetChars(textBytes.ToArray(), 0, textBytes.Count, chars, 0, false);
                    textBytes.Clear();
                    if (written > 0) RaiseOutputReceived(new string(chars, 0, written));
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (Exception) { }
        finally
        {
            if (Interlocked.Exchange(ref disconnectedRaised, 1) == 0)
            {
                StopTransport();
                try { Disconnected?.Invoke(); } catch { }
            }
        }
    }

    private void RaiseOutputReceived(string text)
    {
        Action<string>? handlers;
        lock (readerGate) handlers = outputReceived;
        handlers?.Invoke(text);
    }

    private async Task HandleOptionAsync(byte command, byte option, CancellationToken cancellationToken)
    {
        if (command == Will)
        {
            if (enabledRemoteOptions.Contains(option)) return;
            if (option is Echo or SuppressGoAhead)
            {
                bool wasRequested = requestedRemoteOptions.Remove(option);
                enabledRemoteOptions.Add(option);
                refusedRemoteOptions.Remove(option);
                if (!wasRequested) await WriteBytesAsync([Iac, Do, option], cancellationToken).ConfigureAwait(false);
            }
            else if (refusedRemoteOptions.Add(option))
                await WriteBytesAsync([Iac, Dont, option], cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command == Wont)
        {
            requestedRemoteOptions.Remove(option);
            enabledRemoteOptions.Remove(option);
            refusedRemoteOptions.Remove(option);
            return;
        }

        if (command == Do)
        {
            if (enabledLocalOptions.Contains(option)) return;
            if (option is SuppressGoAhead or TerminalType or WindowSize)
            {
                bool wasRequested = requestedLocalOptions.Remove(option);
                enabledLocalOptions.Add(option);
                refusedLocalOptions.Remove(option);
                if (!wasRequested) await WriteBytesAsync([Iac, Will, option], cancellationToken).ConfigureAwait(false);
                if (option == WindowSize)
                    await WriteBytesAsync([Iac, Sb, WindowSize, 0, 120, 0, 40, Iac, Se], cancellationToken).ConfigureAwait(false);
            }
            else if (refusedLocalOptions.Add(option))
                await WriteBytesAsync([Iac, Wont, option], cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command == Dont)
        {
            requestedLocalOptions.Remove(option);
            enabledLocalOptions.Remove(option);
            refusedLocalOptions.Remove(option);
        }
    }

    private async Task HandleSubnegotiationAsync(byte option, byte[] payload, CancellationToken cancellationToken)
    {
        if (!enabledLocalOptions.Contains(TerminalType) || option != TerminalType || payload.Length == 0 || payload[0] != TerminalTypeSend) return;
        byte[] name = Encoding.ASCII.GetBytes("xterm-256color");
        var reply = new List<byte>(name.Length + 6) { Iac, Sb, TerminalType, TerminalTypeIs };
        reply.AddRange(name);
        reply.Add(Iac); reply.Add(Se);
        await WriteBytesAsync(reply.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(TelnetSession));
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false); }
        finally { writeLock.Release(); }
    }

    public void Dispose()
    {
        StopTransport();
    }

    private void StopTransport()
    {
        Task reader;
        lock (readerGate)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            reader = readerTask;
        }

        try { stop.Cancel(); } catch (Exception) { }
        try { stream.Dispose(); } catch (Exception) { }
        try { client.Dispose(); } catch (Exception) { }
        _ = reader.ContinueWith(_ =>
        {
            try { stop.Dispose(); } catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
