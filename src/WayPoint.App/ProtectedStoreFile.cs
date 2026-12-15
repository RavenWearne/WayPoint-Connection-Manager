using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WayPoint.App;

/// <summary>Protects local application metadata for the current Windows user using DPAPI.</summary>
internal static class ProtectedStoreFile
{
    private const string Header = "WAYPOINT-DPAPI-V1\n";
    private const uint UiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, out IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static bool IsProtected(string path)
    {
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        var bytes = new byte[Encoding.ASCII.GetByteCount(Header)];
        return stream.Read(bytes, 0, bytes.Length) == bytes.Length && Encoding.ASCII.GetString(bytes) == Header;
    }

    public static string Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var text = Encoding.UTF8.GetString(bytes);
        if (!text.StartsWith(Header, StringComparison.Ordinal)) return text;
        var encrypted = Convert.FromBase64String(text[Header.Length..].Trim());
        var plaintext = Unprotect(encrypted);
        try { return new UTF8Encoding(false, true).GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public static void Write(string path, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var protectedBytes = Protect(bytes);
            try { File.WriteAllText(path, Header + Convert.ToBase64String(protectedBytes), new UTF8Encoding(false)); }
            finally { CryptographicOperations.ZeroMemory(protectedBytes); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Encrypts a validated legacy file and its previous version before replacing the original.</summary>
    public static void Migrate(string path, bool preserveBackup = true)
    {
        if (!File.Exists(path) || IsProtected(path)) return;
        var legacy = File.ReadAllText(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temp = Path.Combine(directory, Path.GetFileName(path) + ".protect.tmp");
        var backupTemp = temp + ".bak";
        try
        {
            Write(temp, legacy);
            if (preserveBackup)
            {
                Write(backupTemp, legacy);
                AtomicFile.Replace(backupTemp, path + ".bak");
            }
            AtomicFile.Replace(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(backupTemp)) File.Delete(backupTemp);
        }
    }

    public static void PreserveCorrupt(string sourcePath, string destinationPath)
    {
        var raw = File.ReadAllBytes(sourcePath);
        try
        {
            Write(destinationPath, Convert.ToBase64String(raw));
            File.Delete(sourcePath);
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static byte[] Protect(byte[] bytes)
    {
        var input = Allocate(bytes);
        try
        {
            if (!CryptProtectData(ref input, "WayPoint local application data", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            return CopyAndFree(output);
        }
        finally { FreeAndZero(input); }
    }

    private static byte[] Unprotect(byte[] bytes)
    {
        var input = Allocate(bytes);
        IntPtr description = IntPtr.Zero;
        try
        {
            if (!CryptUnprotectData(ref input, out description, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            return CopyAndFree(output);
        }
        finally
        {
            if (description != IntPtr.Zero) _ = LocalFree(description);
            FreeAndZero(input);
        }
    }

    private static DataBlob Allocate(byte[] bytes)
    {
        var blob = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1)) };
        if (bytes.Length > 0) Marshal.Copy(bytes, 0, blob.Data, bytes.Length);
        return blob;
    }

    private static byte[] CopyAndFree(DataBlob blob)
    {
        try
        {
            if (blob.Size < 0 || blob.Size > 64 * 1024 * 1024) throw new CryptographicException("Protected local data has an invalid size.");
            var result = new byte[blob.Size];
            if (result.Length > 0) Marshal.Copy(blob.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (blob.Data != IntPtr.Zero)
            {
                for (var index = 0; index < blob.Size; index++) Marshal.WriteByte(blob.Data, index, 0);
                _ = LocalFree(blob.Data);
            }
        }
    }

    private static void FreeAndZero(DataBlob blob)
    {
        if (blob.Data == IntPtr.Zero) return;
        for (var index = 0; index < blob.Size; index++) Marshal.WriteByte(blob.Data, index, 0);
        Marshal.FreeHGlobal(blob.Data);
    }
}
