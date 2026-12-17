using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WayPoint.App;

internal enum SshKnownHostStatus
{
    Unknown,
    Trusted,
    Changed,
    Revoked
}

/// <summary>Reads and safely appends host keys using the current user's OpenSSH known_hosts format.</summary>
internal sealed class OpenSshKnownHosts
{
    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly string filePath;
    private readonly object gate;

    internal OpenSshKnownHosts(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        this.filePath = Path.GetFullPath(filePath);
        gate = PathLocks.GetOrAdd(this.filePath, static _ => new object());
    }

    internal string FilePath => filePath;

    internal static OpenSshKnownHosts ForCurrentUser()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
            throw new InvalidOperationException("The current Windows user profile could not be located for SSH host-key storage.");
        return new(Path.Combine(profile, ".ssh", "known_hosts"));
    }

    internal SshKnownHostStatus Check(string host, int port, string keyType, byte[] publicKey)
    {
        ValidateEndpointAndKey(host, port, keyType, publicKey);
        string hostToken = GetOpenSshHostToken(host, port);
        lock (gate) return CheckCore(hostToken, keyType, publicKey);
    }

    /// <summary>Persists a key only if no different key of the same type is already trusted for the endpoint.</summary>
    internal SshKnownHostStatus TrustUnknown(string host, int port, string keyType, byte[] publicKey, bool accepted)
    {
        ValidateEndpointAndKey(host, port, keyType, publicKey);
        string hostToken = GetOpenSshHostToken(host, port);
        lock (gate)
        {
            if (!accepted) return CheckCore(hostToken, keyType, publicKey);

            string? directory = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(directory)) throw new IOException("The OpenSSH known_hosts path has no parent directory.");
            Directory.CreateDirectory(directory);
            using var stream = new FileStream(filePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            var status = CheckStream(stream, hostToken, keyType, publicKey);
            if (status != SshKnownHostStatus.Unknown) return status;

            if (stream.Length > 0)
            {
                stream.Position = stream.Length - 1;
                if (stream.ReadByte() != '\n')
                {
                    stream.Position = stream.Length;
                    stream.WriteByte((byte)'\n');
                }
            }
            stream.Position = stream.Length;
            byte[] line = Encoding.UTF8.GetBytes($"{hostToken} {keyType} {Convert.ToBase64String(publicKey)} # Added by WayPoint{Environment.NewLine}");
            stream.Write(line);
            stream.Flush(flushToDisk: true);
            return SshKnownHostStatus.Trusted;
        }
    }

    internal static string FormatSha256Fingerprint(byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicKey)).TrimEnd('=');
    }

    private SshKnownHostStatus CheckCore(string hostToken, string keyType, byte[] publicKey)
    {
        if (!File.Exists(filePath)) return SshKnownHostStatus.Unknown;

        return EvaluateLines(File.ReadLines(filePath, Encoding.UTF8), hostToken, keyType, publicKey);
    }

    private static SshKnownHostStatus CheckStream(Stream stream, string hostToken, string keyType, byte[] publicKey)
    {
        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        return EvaluateLines(ReadLines(reader), hostToken, keyType, publicKey);
    }

    private static IEnumerable<string> ReadLines(StreamReader reader)
    {
        string? line;
        while ((line = reader.ReadLine()) is not null) yield return line;
    }

    private static SshKnownHostStatus EvaluateLines(IEnumerable<string> lines, string hostToken, string keyType, byte[] publicKey)
    {
        bool sameTypeForHost = false;
        bool exactMatch = false;
        bool revokedMatch = false;
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3) continue;

            int offset = fields[0].StartsWith('@') ? 1 : 0;
            if (fields.Length < offset + 3) continue;
            string marker = offset == 0 ? "" : fields[0];
            if (!HostFieldMatches(fields[offset], hostToken)) continue;
            if (marker is not ("" or "@revoked")) continue;
            if (!fields[offset + 1].Equals(keyType, StringComparison.Ordinal)) continue;

            byte[] entryKey;
            try { entryKey = Convert.FromBase64String(fields[offset + 2]); }
            catch (FormatException) { continue; }
            if (CryptographicOperations.FixedTimeEquals(entryKey, publicKey))
            {
                if (marker == "@revoked") revokedMatch = true;
                else exactMatch = true;
            }
            else if (marker == "") sameTypeForHost = true;
        }

        if (revokedMatch) return SshKnownHostStatus.Revoked;
        if (exactMatch) return SshKnownHostStatus.Trusted;
        return sameTypeForHost ? SshKnownHostStatus.Changed : SshKnownHostStatus.Unknown;
    }

    private static bool HostFieldMatches(string patterns, string hostToken)
    {
        bool hasPositivePattern = false;
        bool positiveMatch = false;
        foreach (string pattern in patterns.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            bool negated = pattern.StartsWith('!');
            string candidate = negated ? pattern[1..] : pattern;
            if (candidate.Length == 0) continue;
            bool matches = candidate.StartsWith("|1|", StringComparison.Ordinal)
                ? HashedHostMatches(candidate, hostToken)
                : GlobMatches(candidate, hostToken);
            if (negated && matches) return false;
            if (!negated)
            {
                hasPositivePattern = true;
                positiveMatch |= matches;
            }
        }
        return hasPositivePattern && positiveMatch;
    }

    private static bool HashedHostMatches(string pattern, string hostToken)
    {
        string[] parts = pattern.Split('|');
        if (parts.Length != 4 || parts[1] != "1") return false;
        try
        {
            byte[] salt = Convert.FromBase64String(parts[2]);
            byte[] expected = Convert.FromBase64String(parts[3]);
            byte[] actual = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(hostToken));
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }

    private static bool GlobMatches(string pattern, string hostToken)
    {
        string expression = "\\A" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "\\z";
        try { return Regex.IsMatch(hostToken, expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static string GetOpenSshHostToken(string host, int port)
    {
        string normalizedHost = NormalizeHost(host);
        return port == 22 ? normalizedHost : $"[{normalizedHost}]:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string NormalizeHost(string host)
    {
        string normalized = host.Trim();
        if (normalized.Length >= 2 && normalized[0] == '[' && normalized[^1] == ']') normalized = normalized[1..^1];
        if (normalized.Length == 0 || normalized.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) ||
                character is ',' or '*' or '?' or '!' or '|' or '#' or '/' or '\\'))
            throw new ArgumentException("The SSH host name cannot be represented safely in an OpenSSH known_hosts file.", nameof(host));

        if (IPAddress.TryParse(normalized, out var address)) return address.ToString().ToLowerInvariant();
        try { return new IdnMapping().GetAscii(normalized).ToLowerInvariant(); }
        catch (ArgumentException ex) { throw new ArgumentException("The SSH host name is invalid.", nameof(host), ex); }
    }

    private static void ValidateEndpointAndKey(string host, int port, string keyType, byte[] publicKey)
    {
        _ = NormalizeHost(host);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(keyType) || keyType.Length > 128 || keyType.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '@' or '.')))
            throw new ArgumentException("The SSH host key type is invalid.", nameof(keyType));
        ArgumentNullException.ThrowIfNull(publicKey);
        if (publicKey.Length is 0 or > 64 * 1024) throw new ArgumentException("The SSH host key is invalid.", nameof(publicKey));
    }
}
