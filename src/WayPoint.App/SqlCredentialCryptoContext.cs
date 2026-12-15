using System.Security.Cryptography;
using System.Text;

namespace WayPoint.App;

/// <summary>Short-lived authenticated credential key for one SQL load or write operation.</summary>
internal sealed class SqlCredentialCryptoContext : IDisposable
{
    internal const string EnvelopePrefix = "WPAGE1:";
    internal const string RowBoundEnvelopePrefix = "WPAGE2:";
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int Iterations = 600_000;
    private static readonly byte[] KdfSalt = SHA256.HashData(Encoding.UTF8.GetBytes("WayPoint SQL credential envelope v1"));
    private byte[]? key;

    internal SqlCredentialCryptoContext(string rootPassword)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPassword);
        var passwordBytes = Encoding.UTF8.GetBytes(rootPassword);
        try { key = Rfc2898DeriveBytes.Pbkdf2(passwordBytes, KdfSalt, Iterations, HashAlgorithmName.SHA256, 32); }
        finally { CryptographicOperations.ZeroMemory(passwordBytes); }
    }

    internal static bool IsAuthenticatedEnvelope(string? value) =>
        value?.StartsWith(EnvelopePrefix, StringComparison.Ordinal) == true || IsRowBoundEnvelope(value);

    internal static bool IsRowBoundEnvelope(string? value) => value?.StartsWith(RowBoundEnvelopePrefix, StringComparison.Ordinal) == true;

    internal string Encrypt(string plaintext, string purpose = "Password")
        => EncryptCore(plaintext, EnvelopePrefix, BuildAssociatedData(purpose));

    /// <summary>Encrypts a new SQL credential bound to its stable connection identifier and column purpose.</summary>
    internal string EncryptForConnection(string plaintext, Guid connectionId, string purpose)
    {
        if (connectionId == Guid.Empty) throw new ArgumentException("A connection identifier is required.", nameof(connectionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return EncryptCore(plaintext, RowBoundEnvelopePrefix, BuildRowBoundAssociatedData(connectionId, purpose));
    }

    private string EncryptCore(string plaintext, string prefix, byte[] associatedData)
    {
        if (plaintext is null)
        {
            CryptographicOperations.ZeroMemory(associatedData);
            throw new ArgumentNullException(nameof(plaintext));
        }
        if (plaintext.Length == 0)
        {
            CryptographicOperations.ZeroMemory(associatedData);
            return "";
        }
        var clear = Encoding.UTF8.GetBytes(plaintext);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var cipher = new byte[clear.Length];
        var tag = new byte[TagLength];
        try
        {
            using (var aes = new AesGcm(GetKey(), TagLength))
                aes.Encrypt(nonce, clear, cipher, tag, associatedData);
            var envelope = new byte[NonceLength + TagLength + cipher.Length];
            Buffer.BlockCopy(nonce, 0, envelope, 0, NonceLength);
            Buffer.BlockCopy(tag, 0, envelope, NonceLength, TagLength);
            Buffer.BlockCopy(cipher, 0, envelope, NonceLength + TagLength, cipher.Length);
            try { return prefix + Convert.ToBase64String(envelope); }
            finally { CryptographicOperations.ZeroMemory(envelope); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(associatedData);
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(cipher);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    internal string Decrypt(string value, string purpose = "Password")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!value.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
            throw new ArgumentException("The SQL credential does not use the authenticated WayPoint envelope.", nameof(value));
        return DecryptCore(value, purpose, EnvelopePrefix, BuildAssociatedData(purpose));
    }

    /// <summary>Decrypts a credential using its connection identity; WPAGE1 remains readable for migration compatibility.</summary>
    internal string DecryptForConnection(string value, Guid connectionId, string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (connectionId == Guid.Empty) throw new ArgumentException("A connection identifier is required.", nameof(connectionId));
        if (IsRowBoundEnvelope(value))
            return DecryptCore(value, purpose, RowBoundEnvelopePrefix, BuildRowBoundAssociatedData(connectionId, purpose));
        return Decrypt(value, purpose);
    }

    private string DecryptCore(string value, string purpose, string prefix, byte[] associatedData)
    {
        byte[] envelope;
        try { envelope = Convert.FromBase64String(value[prefix.Length..]); }
        catch
        {
            CryptographicOperations.ZeroMemory(associatedData);
            throw;
        }
        if (envelope.Length < NonceLength + TagLength)
        {
            CryptographicOperations.ZeroMemory(envelope);
            CryptographicOperations.ZeroMemory(associatedData);
            throw new CryptographicException("The authenticated SQL credential envelope is invalid.");
        }
        var clear = new byte[envelope.Length - NonceLength - TagLength];
        try
        {
            using (var aes = new AesGcm(GetKey(), TagLength))
                aes.Decrypt(envelope.AsSpan(0, NonceLength),
                    envelope.AsSpan(NonceLength + TagLength),
                    envelope.AsSpan(NonceLength, TagLength), clear, associatedData);
            return new UTF8Encoding(false, true).GetString(clear);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelope);
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(associatedData);
        }
    }

    public void Dispose()
    {
        if (key is not null) CryptographicOperations.ZeroMemory(key);
        key = null;
    }

    private byte[] GetKey() => key ?? throw new ObjectDisposedException(nameof(SqlCredentialCryptoContext));

    private static byte[] BuildAssociatedData(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return Encoding.UTF8.GetBytes(EnvelopePrefix + purpose);
    }

    private static byte[] BuildRowBoundAssociatedData(Guid connectionId, string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return Encoding.UTF8.GetBytes($"{RowBoundEnvelopePrefix}{connectionId:N}|{purpose}");
    }
}
