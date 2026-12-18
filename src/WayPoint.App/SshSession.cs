using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;

namespace WayPoint.App;

/// <summary>SSH transport with OpenSSH known_hosts verification and optional explicit pinning.</summary>
public sealed class SshSession : IDisposable
{
    private readonly SshClient client;
    private readonly ShellStream shell;
    private readonly SemaphoreSlim shellWriteGate = new(1, 1);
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

    internal static bool IsValidOptionalHostKeyPin(string? value) => string.IsNullOrWhiteSpace(value) || SshHostKeyFingerprint.IsValid(value);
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

    public static async Task<SshSession> ConnectPasswordAsync(
        string host,
        int port,
        string username,
        string password,
        string pinnedFingerprint,
        SshConnectionOptions? options = null,
        CancellationToken cancellationToken = default,
        Func<string, bool>? trustUnknownHost = null)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) throw new ArgumentException("Host, username and password are required.");
        if (!IsValidOptionalHostKeyPin(pinnedFingerprint))
            throw new ArgumentException("The optional SSH host-key pin must be a valid SHA-256 fingerprint.", nameof(pinnedFingerprint));
        var terminal = options ?? new SshConnectionOptions();
        if (!terminal.IsValid()) throw new ArgumentException("SSH connection settings are invalid.", nameof(options));
        var knownHosts = OpenSshKnownHosts.ForCurrentUser();
        var connection = new ConnectionInfo(host, port, username, new PasswordAuthenticationMethod(username, password));
        connection.Timeout = TimeSpan.FromSeconds(terminal.ConnectionTimeoutSeconds);
        var client = new SshClient(connection)
        {
            KeepAliveInterval = terminal.KeepAliveIntervalSeconds == 0
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromSeconds(terminal.KeepAliveIntervalSeconds)
        };
        string observed = "";
        string? hostKeyFailure = null;
        bool userDeclinedHostKey = false;
        client.HostKeyReceived += (_, args) =>
        {
            observed = Convert.ToHexString(SHA256.HashData(args.HostKey));
            args.CanTrust = false;
            try
            {
                SshKnownHostStatus status = knownHosts.Check(host, port, args.HostKeyName, args.HostKey);
                if (status == SshKnownHostStatus.Revoked)
                {
                    hostKeyFailure = $"The SSH host key offered by {host} is marked revoked in {knownHosts.FilePath}. No connection was made.";
                    return;
                }

                if (!string.IsNullOrWhiteSpace(pinnedFingerprint))
                {
                    args.CanTrust = FingerprintMatches(observed, pinnedFingerprint);
                    if (!args.CanTrust)
                        hostKeyFailure = $"The SSH host key for {host} does not match the explicit pin saved on this connection. No connection was made.";
                    return;
                }

                switch (status)
                {
                    case SshKnownHostStatus.Trusted:
                        args.CanTrust = true;
                        return;
                    case SshKnownHostStatus.Changed:
                        hostKeyFailure = $"The SSH host key for {host} has changed from the key saved in {knownHosts.FilePath}. Verify the new key through a trusted channel before updating known_hosts.";
                        return;
                    case SshKnownHostStatus.Unknown:
                        string fingerprint = OpenSshKnownHosts.FormatSha256Fingerprint(args.HostKey);
                        bool accepted = trustUnknownHost is not null && trustUnknownHost(fingerprint);
                        if (!accepted)
                        {
                            SshKnownHostStatus statusAfterDecline = knownHosts.TrustUnknown(host, port, args.HostKeyName, args.HostKey, accepted: false);
                            if (statusAfterDecline == SshKnownHostStatus.Revoked)
                                hostKeyFailure = $"The SSH host key offered by {host} is marked revoked in {knownHosts.FilePath}. No connection was made.";
                            else if (statusAfterDecline == SshKnownHostStatus.Changed)
                                hostKeyFailure = $"The SSH host key for {host} changed while the trust prompt was open. Verify the current key through a trusted channel before updating known_hosts.";
                            else
                            {
                                userDeclinedHostKey = true;
                                hostKeyFailure = "The SSH host key was not accepted. No connection was made and no key was saved.";
                            }
                            return;
                        }

                        SshKnownHostStatus savedStatus = knownHosts.TrustUnknown(host, port, args.HostKeyName, args.HostKey, accepted: true);
                        if (savedStatus == SshKnownHostStatus.Trusted)
                        {
                            args.CanTrust = true;
                            return;
                        }
                        hostKeyFailure = savedStatus == SshKnownHostStatus.Revoked
                            ? $"The SSH host key offered by {host} is marked revoked in {knownHosts.FilePath}. No connection was made."
                            : $"The SSH host key for {host} changed while the trust prompt was open. Refresh and verify the current key before connecting.";
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or CryptographicException)
            {
                hostKeyFailure = $"WayPoint could not verify or save the SSH host key in {knownHosts.FilePath}. No connection was made. {ex.Message}";
                args.CanTrust = false;
            }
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
        catch (Exception ex)
        {
            client.Dispose();
            if (cancellationToken.IsCancellationRequested) throw;
            if (hostKeyFailure is not null)
                throw new SshHostKeyVerificationException(hostKeyFailure, userDeclinedHostKey, ex);
            throw;
        }
    }
    public Task SendAsync(string command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SendBytesAsync(Encoding.UTF8.GetBytes(command), cancellationToken);
    }

    internal async Task SendBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await shellWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsConnected) throw new IOException("The SSH shell is no longer connected.");
            await shell.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await shell.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { shellWriteGate.Release(); }
    }

    internal async Task ResizeTerminalAsync(ushort columns, ushort rows, CancellationToken cancellationToken = default)
    {
        if (columns == 0 || rows == 0) return;
        await shellWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsConnected) return;
            shell.ChangeWindowSize(columns, rows, (uint)(columns * 8), (uint)(rows * 16));
        }
        finally { shellWriteGate.Release(); }
    }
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
