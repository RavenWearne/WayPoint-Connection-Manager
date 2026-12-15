using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;

namespace WayPoint.App;

/// <summary>SSH transport with strict host-key pinning. Credentials are supplied per session and never serialized.</summary>
public sealed class SshSession : IDisposable
{
    private readonly SshClient client;
    private readonly ShellStream shell;
    private readonly CancellationTokenSource readerStop = new();
    private readonly object readerGate = new();
    private Task readerTask = Task.CompletedTask;
    private Action<string>? outputReceived;
    private bool readerStarted;
    private int disposed;
    private readonly SshSessionLifecycle lifecycle = new();
    private SshSession(SshClient client, ShellStream shell)
    {
        this.client = client;
        this.shell = shell;
    }
    public string HostFingerprint { get; private set; } = "";
    public bool IsConnected => lifecycle.IsConnected && client.IsConnected;
    public static bool FingerprintMatches(string observedHex, string pinned)
    {
        if (string.IsNullOrWhiteSpace(observedHex) || !SshHostKeyFingerprint.IsValid(pinned)) return false;
        var normalized = SshHostKeyFingerprint.Normalize(pinned);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(observedHex.ToUpperInvariant()), Encoding.ASCII.GetBytes(normalized));
    }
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

    public static async Task<SshSession> ConnectPasswordAsync(string host, int port, string username, string password, string pinnedFingerprint, SshConnectionOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) throw new ArgumentException("Host, username and password are required.");
        if (!SshHostKeyFingerprint.IsValid(pinnedFingerprint))
            throw new ArgumentException("A valid, verified SHA-256 SSH host key fingerprint is required.", nameof(pinnedFingerprint));
        var terminal = options ?? new SshConnectionOptions();
        if (!terminal.IsValid()) throw new ArgumentException("SSH connection settings are invalid.", nameof(options));
        var connection = new ConnectionInfo(host, port, username, new PasswordAuthenticationMethod(username, password));
        connection.Timeout = TimeSpan.FromSeconds(terminal.ConnectionTimeoutSeconds);
        var client = new SshClient(connection)
        {
            KeepAliveInterval = terminal.KeepAliveIntervalSeconds == 0
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromSeconds(terminal.KeepAliveIntervalSeconds)
        };
        string observed = "";
        client.HostKeyReceived += (_, args) =>
        {
            observed = Convert.ToHexString(SHA256.HashData(args.HostKey));
            args.CanTrust = FingerprintMatches(observed, pinnedFingerprint);
        };
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!client.IsConnected) throw new InvalidOperationException("SSH connection did not complete.");
            var shell = client.CreateShellStream(terminal.TerminalType, (uint)terminal.TerminalColumns, (uint)terminal.TerminalRows,
                (uint)(terminal.TerminalColumns * 8), (uint)(terminal.TerminalRows * 16), 4096);
            return new SshSession(client, shell) { HostFingerprint = observed };
        }
        catch { client.Dispose(); throw; }
    }
    public Task SendAsync(string command, CancellationToken cancellationToken = default) => Task.Run(() => { cancellationToken.ThrowIfCancellationRequested(); shell.Write(command); shell.Flush(); }, cancellationToken);
    private async Task ReadLoopAsync()
    {
        var buffer = new byte[2048];
        var decoder = new SshOutputDecoder();
        try
        {
            while (!readerStop.IsCancellationRequested)
            {
                var count = await shell.ReadAsync(buffer, readerStop.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    string finalText = decoder.Decode(Array.Empty<byte>(), 0, flush: true);
                    if (finalText.Length > 0) RaiseOutputReceived(finalText);
                    break;
                }
                string text = decoder.Decode(buffer, count);
                if (text.Length > 0) RaiseOutputReceived(text);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception) { }
        finally
        {
            if (lifecycle.TryMarkRemoteClosed())
            {
                StopTransport();
                try { Disconnected?.Invoke(); }
                catch (Exception) { }
            }
        }
    }

    private void RaiseOutputReceived(string text)
    {
        Action<string>? handlers;
        lock (readerGate) handlers = outputReceived;
        handlers?.Invoke(text);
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
            lifecycle.TryBeginDispose();
            reader = readerTask;
        }

        try { readerStop.Cancel(); } catch (Exception) { }
        try { shell.Dispose(); } catch (Exception) { }
        try { client.Dispose(); } catch (Exception) { }
        _ = reader.ContinueWith(_ =>
        {
            try { readerStop.Dispose(); } catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

internal sealed class SshOutputDecoder
{
    private const int MaximumChunkBytes = 2048;
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly char[] characters = new char[Encoding.UTF8.GetMaxCharCount(MaximumChunkBytes)];

    internal string Decode(byte[] bytes, int count, bool flush = false)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (count < 0 || count > bytes.Length || count > MaximumChunkBytes)
            throw new ArgumentOutOfRangeException(nameof(count));
        int written = decoder.GetChars(bytes, 0, count, characters, 0, flush);
        return written == 0 ? string.Empty : new string(characters, 0, written);
    }
}
