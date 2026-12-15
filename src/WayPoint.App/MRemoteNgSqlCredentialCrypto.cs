using System.Security.Cryptography;
using System.Text;

namespace WayPoint.App;

/// <summary>Compatibility with the legacy password envelope used by mRemoteNG SQL stores.</summary>
internal static class MRemoteNgSqlCredentialCrypto
{
    public const string DefaultRootKey = "mR3m";
    private const int IvLength = 16;

    public static bool IsPublicDefaultRootKey(string? rootPassword) =>
        string.Equals(rootPassword, DefaultRootKey, StringComparison.Ordinal);

    internal static string EncryptForNewCredential(string plaintext, string? rootPassword, Guid connectionId, string purpose)
    {
        if (string.IsNullOrEmpty(plaintext)) return "";
        if (string.IsNullOrWhiteSpace(rootPassword))
            throw new InvalidOperationException("Unlock the mRemoteNG connection-list password before saving a SQL credential. Passwords are never written in plaintext.");
        if (IsPublicDefaultRootKey(rootPassword))
            throw new InvalidOperationException("This SQL workspace still uses mRemoteNG's public default connection-list password. Change and re-encrypt the connection-list credentials with a private password before saving a new credential.");
        using var crypto = new SqlCredentialCryptoContext(rootPassword);
        return crypto.EncryptForConnection(plaintext, connectionId, purpose);
    }

    internal static SqlCredentialCryptoContext CreateWriteContext(string? rootPassword)
    {
        if (string.IsNullOrWhiteSpace(rootPassword))
            throw new InvalidOperationException("Unlock the mRemoteNG connection-list password before saving a SQL credential. Passwords are never written in plaintext.");
        if (IsPublicDefaultRootKey(rootPassword))
            throw new InvalidOperationException("This SQL workspace still uses mRemoteNG's public default connection-list password. Change and re-encrypt the connection-list credentials with a private password before saving a new credential.");
        return new SqlCredentialCryptoContext(rootPassword);
    }

    public static bool AuthenticatesRoot(string protectedCipherText, string rootPassword)
    {
        if (string.IsNullOrWhiteSpace(protectedCipherText) || string.IsNullOrEmpty(rootPassword)) return false;
        try
        {
            string marker = Decrypt(protectedCipherText, rootPassword);
            return marker is "ThisIsProtected" or "ThisIsNotProtected";
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public static string Decrypt(string cipherText, string rootPassword)
    {
        if (SqlCredentialCryptoContext.IsAuthenticatedEnvelope(cipherText))
        {
            using var crypto = new SqlCredentialCryptoContext(rootPassword);
            return crypto.Decrypt(cipherText);
        }
        return DecryptLegacy(cipherText, rootPassword);
    }

    internal static string Decrypt(string cipherText, string rootPassword, Guid connectionId, string purpose)
    {
        if (SqlCredentialCryptoContext.IsAuthenticatedEnvelope(cipherText))
        {
            using var crypto = new SqlCredentialCryptoContext(rootPassword);
            return crypto.DecryptForConnection(cipherText, connectionId, purpose);
        }
        return DecryptLegacy(cipherText, rootPassword);
    }

    internal static string DecryptLegacy(string cipherText, string rootPassword)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cipherText);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPassword);
        byte[] input = Convert.FromBase64String(cipherText);
        if (input.Length < IvLength + 16 || (input.Length - IvLength) % 16 != 0)
            throw new CryptographicException("The mRemoteNG password envelope is invalid.");

        byte[] keyInput = Encoding.UTF8.GetBytes(rootPassword);
        byte[] key;
        using (var md5 = MD5.Create()) key = md5.ComputeHash(keyInput);
        CryptographicOperations.ZeroMemory(keyInput);
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = input.AsSpan(0, IvLength).ToArray();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor();
            byte[] plain = decryptor.TransformFinalBlock(input, IvLength, input.Length - IvLength);
            try { return new UTF8Encoding(false, true).GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(input);
        }
    }

    public static string Encrypt(string plaintext, string rootPassword)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPassword);
        byte[] keyInput = Encoding.UTF8.GetBytes(rootPassword);
        byte[] key;
        using (var md5 = MD5.Create()) key = md5.ComputeHash(keyInput);
        CryptographicOperations.ZeroMemory(keyInput);
        byte[] iv = RandomNumberGenerator.GetBytes(IvLength);
        byte[] plain = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var encryptor = aes.CreateEncryptor();
            byte[] cipher = encryptor.TransformFinalBlock(plain, 0, plain.Length);
            try
            {
                byte[] envelope = new byte[IvLength + cipher.Length];
                Buffer.BlockCopy(iv, 0, envelope, 0, IvLength);
                Buffer.BlockCopy(cipher, 0, envelope, IvLength, cipher.Length);
                return Convert.ToBase64String(envelope);
            }
            finally { CryptographicOperations.ZeroMemory(cipher); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(iv);
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}
