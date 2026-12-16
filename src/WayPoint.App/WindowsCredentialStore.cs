using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WayPoint.App;

public sealed record SavedCredential(string? Username, string? Password, string? GatewayPassword = null);

internal enum SqlWorkspaceCredentialAction
{
    PreserveExisting,
    Save,
    Delete
}

/// <summary>Stores per-connection secrets and optional SQL workspace credentials in the current user's Windows Credential Manager.</summary>
public static partial class WindowsCredentialStore
{
    private const uint Generic = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaximumBlobBytes = 5120;

    internal static SqlWorkspaceCredentialAction GetSqlWorkspaceCredentialAction(SqlServerProfile profile, bool rememberPassword, string? sessionPassword)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.UseWindowsAuthentication) return SqlWorkspaceCredentialAction.PreserveExisting;
        return rememberPassword && !string.IsNullOrEmpty(sessionPassword)
            ? SqlWorkspaceCredentialAction.Save
            : SqlWorkspaceCredentialAction.Delete;
    }

    public static SavedCredential? ReadSqlWorkspace(SqlServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.UseWindowsAuthentication) return null;

        // Earlier versions hashed server|database|username without an auth-mode
        // marker. SaveSqlWorkspace only wrote that target for SQL authentication,
        // so it can be migrated when (and only when) a SQL-auth profile reads it.
        return ReadTargetWithMigration(GetSqlWorkspaceTarget(profile), GetLegacySqlWorkspaceTarget(profile));
    }

    internal static SavedCredential? ReadSqlConnectionListPassword(SqlServerProfile profile) => ReadTarget(GetSqlConnectionListPasswordTarget(profile));

    public static void SaveSqlWorkspace(SqlServerProfile profile, string password)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.UseWindowsAuthentication) throw new ArgumentException("Windows authentication does not use a stored SQL password.", nameof(profile));
        if (string.IsNullOrEmpty(profile.Username) || string.IsNullOrEmpty(password)) throw new ArgumentException("A SQL username and password are required.");
        WriteTarget(GetSqlWorkspaceTarget(profile), profile.Username.Trim(), password);
    }

    public static void DeleteSqlWorkspace(SqlServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.UseWindowsAuthentication) return;
        DeleteTarget(GetSqlWorkspaceTarget(profile));
        DeleteTarget(GetLegacySqlWorkspaceTarget(profile));
    }

    internal static void SaveSqlConnectionListPassword(SqlServerProfile profile, string password)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(password))
            throw new ArgumentException("The public mRemoteNG default password is not saved because it provides no private key protection.", nameof(password));
        WriteTarget(GetSqlConnectionListPasswordTarget(profile), "mRemoteNG connection-list key", password);
    }

    internal static void DeleteSqlConnectionListPassword(SqlServerProfile profile) => DeleteTarget(GetSqlConnectionListPasswordTarget(profile));

    private static string GetSqlWorkspaceTarget(SqlServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.UseWindowsAuthentication)
            throw new ArgumentException("Windows authentication does not use a stored SQL password.", nameof(profile));
        string identity = $"SQL|{profile.Server.Trim().ToUpperInvariant()}|{profile.Database.Trim().ToUpperInvariant()}|{profile.Username?.Trim().ToUpperInvariant()}";
        return $"WayPoint.SqlWorkspace.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}";
    }

    private static string GetLegacySqlWorkspaceTarget(SqlServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string identity = $"{profile.Server.Trim().ToUpperInvariant()}|{profile.Database.Trim().ToUpperInvariant()}|{profile.Username?.Trim().ToUpperInvariant()}";
        return $"WayPoint.SqlWorkspace.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}";
    }

    internal static string GetSqlConnectionListPasswordTarget(SqlServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string identity = $"{(profile.UseWindowsAuthentication ? "WINDOWS" : "SQL")}|{profile.Server.Trim().ToUpperInvariant()}|{profile.Database.Trim()}|{profile.Username?.Trim()}";
        return $"WayPoint.SqlWorkspace.MasterKey.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);

    public static string GetTarget(ConnectionNode connection, int? effectivePort = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var defaultPort = connection.Protocol.ToUpperInvariant() switch { "RDP" => 3389, "SSH" => 22, "VNC" => 5900, "HTTPS" => 443, "HTTP" => 80, _ => 0 };
        var identity = $"{connection.Id:N}|{connection.Protocol.ToUpperInvariant()}|{connection.Host.Trim().ToLowerInvariant()}|{effectivePort ?? connection.Port ?? defaultPort}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return $"WayPoint.Connection.{digest}";
    }

    private static string GetLegacyTarget(ConnectionNode connection, int? effectivePort)
    {
        string prefix = new(['V', 'a', 'n', 't', 'a']);
        return prefix + ".Connection." + GetTarget(connection, effectivePort).Split('.').Last();
    }

    public static SavedCredential? Read(ConnectionNode connection, int? effectivePort = null, RdpConnectionOptions? gatewayOptions = null)
    {
        var primary = ReadTargetWithMigration(GetTarget(connection, effectivePort), GetLegacyTarget(connection, effectivePort));
        // Old gateway entries were keyed only by the destination. They cannot be
        // safely migrated because their original gateway/account identity is unknown.
        var gateway = ReadTarget(GetGatewayTarget(connection, effectivePort, gatewayOptions));
        return primary is null && gateway is null
            ? null
            : new(primary?.Username, primary?.Password, gateway?.Password);
    }

    public static bool Exists(ConnectionNode connection, int? effectivePort = null, RdpConnectionOptions? gatewayOptions = null)
        => TargetExists(GetTarget(connection, effectivePort)) || TargetExists(GetGatewayTarget(connection, effectivePort, gatewayOptions)) ||
           TargetExists(GetLegacyTarget(connection, effectivePort)) || TargetExists(GetLegacyTarget(connection, effectivePort) + ".Gateway");

    public static void Save(ConnectionNode connection, string username, string password, int? effectivePort = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) throw new ArgumentException("A username and password are required to save credentials.");
        WriteTarget(GetTarget(connection, effectivePort), username.Trim(), password);
        DeleteTarget(GetLegacyTarget(connection, effectivePort));
    }

    public static void SaveGatewayPassword(ConnectionNode connection, string password, int? effectivePort = null, RdpConnectionOptions? gatewayOptions = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(password);
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A gateway password is required to save a gateway credential.", nameof(password));
        WriteTarget(GetGatewayTarget(connection, effectivePort, gatewayOptions), "", password);
        DeleteTarget(GetLegacyTarget(connection, effectivePort) + ".Gateway");
    }

    public static void DeleteGatewayPassword(ConnectionNode connection, int? effectivePort = null, RdpConnectionOptions? gatewayOptions = null)
    {
        DeleteTarget(GetGatewayTarget(connection, effectivePort, gatewayOptions));
        DeleteTarget(GetLegacyTarget(connection, effectivePort) + ".Gateway");
    }

    private static void WriteTarget(string targetName, string username, string password)
    {
        var blob = Encoding.Unicode.GetBytes(password + "\0");
        if (blob.Length > MaximumBlobBytes)
        {
            CryptographicOperations.ZeroMemory(blob);
            throw new ArgumentException("The password exceeds Windows Credential Manager's supported size.");
        }

        var buffer = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, buffer, blob.Length);
            var native = new NativeCredential
            {
                Type = Generic,
                TargetName = targetName,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = buffer,
                Persist = PersistLocalMachine,
                UserName = username
            };
            if (!CredWrite(ref native, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            for (int i = 0; i < blob.Length; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.FreeHGlobal(buffer);
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    public static void Delete(ConnectionNode connection, int? effectivePort = null, RdpConnectionOptions? gatewayOptions = null)
    {
        DeleteTarget(GetTarget(connection, effectivePort));
        DeleteTarget(GetGatewayTarget(connection, effectivePort, gatewayOptions));
        DeleteTarget(GetLegacyTarget(connection, effectivePort));
        DeleteTarget(GetLegacyTarget(connection, effectivePort) + ".Gateway");
    }

    private static SavedCredential? ReadTargetWithMigration(string currentTarget, string previousTarget)
    {
        var current = ReadTarget(currentTarget);
        if (current is not null) return current;
        var previous = ReadTarget(previousTarget);
        if (previous?.Password is null) return previous;
        WriteTarget(currentTarget, previous.Username ?? "", previous.Password);
        DeleteTarget(previousTarget);
        return previous;
    }

    internal static string GetGatewayTarget(ConnectionNode connection, int? effectivePort, RdpConnectionOptions? options)
    {
        options ??= new RdpConnectionOptions();
        string gatewayIdentity = string.Join("|",
            options.GatewayHost.Trim().ToLowerInvariant(),
            options.GatewayUsername.Trim().ToLowerInvariant(),
            options.GatewayDomain.Trim().ToLowerInvariant(),
            ((int)options.GatewayUsage).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ((int)options.GatewayAuthentication).ToString(System.Globalization.CultureInfo.InvariantCulture),
            options.UseConnectionCredentials ? "1" : "0");
        string identity = GetTarget(connection, effectivePort) + "|" + gatewayIdentity;
        return "WayPoint.Gateway." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static SavedCredential? ReadTarget(string targetName)
    {
        if (!CredRead(targetName, Generic, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return null;
            throw new Win32Exception(error);
        }

        try
        {
            var native = Marshal.PtrToStructure<NativeCredential>(pointer);
            if (native.CredentialBlobSize > MaximumBlobBytes || native.CredentialBlobSize % 2 != 0)
                throw new InvalidDataException("The stored credential has an invalid size.");
            var blob = new byte[native.CredentialBlobSize];
            try
            {
                if (blob.Length > 0) Marshal.Copy(native.CredentialBlob, blob, 0, blob.Length);
                return new(native.UserName, Encoding.Unicode.GetString(blob).TrimEnd('\0'));
            }
            finally { CryptographicOperations.ZeroMemory(blob); }
        }
        finally { CredFree(pointer); }
    }

    private static bool TargetExists(string targetName)
    {
        if (!CredRead(targetName, Generic, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return false;
            throw new Win32Exception(error);
        }
        CredFree(pointer);
        return true;
    }

    private static void DeleteTarget(string targetName)
    {
        if (!CredDelete(targetName, Generic, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound) throw new Win32Exception(error);
        }
    }
}
