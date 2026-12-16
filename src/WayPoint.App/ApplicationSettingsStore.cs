using System.IO;
using System.Text.Json;

namespace WayPoint.App;

public sealed record WayPointAppSettings(
    string Theme,
    double Width = 1320,
    double Height = 800,
    double TreeWidth = 300,
    string SqlServer = "",
    string SqlDatabase = "",
    bool SqlIntegrated = true,
    string SqlUsername = "",
    string Accent = "Cyan",
    string TreeDensity = "Comfortable",
    bool ShowToolbar = true,
    bool ShowStatusBar = true,
    bool ShowConnectionsPanel = true,
    string DefaultConnectionProtocol = "RDP",
    bool ConfirmLiveDisconnect = true,
    bool AutoResizeRdp = true,
    bool StartMaximized = false,
    Dictionary<string, Guid[]>? SqlFavorites = null,
    Dictionary<string, Guid[]>? SqlRecent = null)
{
    public bool DefaultRdpClipboard { get; init; } = true;
    public bool ReconnectSqlOnStartup { get; init; }
    public bool RememberSqlPassword { get; init; } = true;
    public bool CheckForUpdatesOnStartup { get; init; } = true;
}

public enum SettingsStoreIssue { None, InvalidJson, Malformed, DecryptionFailed, ReadFailed, LegacyMigrationFailed }

public sealed record SettingsStoreLoadResult(
    WayPointAppSettings Settings,
    bool CanSave,
    SettingsStoreIssue Issue = SettingsStoreIssue.None,
    Exception? Error = null);

/// <summary>Protects and atomically persists per-user application preferences.</summary>
public sealed class ApplicationSettingsStore(string path)
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private bool canSave = true;
    public bool CanSave => canSave;

    public SettingsStoreLoadResult Load(WayPointAppSettings defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        using var workspaceLock = AcquireStoreLock();
        if (!File.Exists(path)) return new(defaults, canSave);

        WayPointAppSettings settings;
        try
        {
            var json = ProtectedStoreFile.Read(path);
            settings = JsonSerializer.Deserialize<WayPointAppSettings>(json, SerializerOptions)
                ?? throw new JsonException("Settings file is empty.");
        }
        catch (JsonException ex) { canSave = false; return new(defaults, false, SettingsStoreIssue.InvalidJson, ex); }
        catch (FormatException ex) { canSave = false; return new(defaults, false, SettingsStoreIssue.Malformed, ex); }
        catch (System.Security.Cryptography.CryptographicException ex) { canSave = false; return new(defaults, false, SettingsStoreIssue.DecryptionFailed, ex); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { canSave = false; return new(defaults, false, SettingsStoreIssue.ReadFailed, ex); }

        if (!ProtectedStoreFile.IsProtected(path))
        {
            try { ProtectedStoreFile.Migrate(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                canSave = false;
                return new(Normalize(settings), false, SettingsStoreIssue.LegacyMigrationFailed, ex);
            }
        }
        return new(Normalize(settings), canSave);
    }

    public void Save(WayPointAppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using var workspaceLock = AcquireStoreLock();
        if (!canSave) return;
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (directory is null) throw new IOException("The settings directory could not be resolved.");
        Directory.CreateDirectory(directory);
        string tempPath = fullPath + ".tmp";
        try
        {
            ProtectedStoreFile.Write(tempPath, JsonSerializer.Serialize(Normalize(settings), SerializerOptions));
            if (File.Exists(fullPath)) File.Copy(fullPath, fullPath + ".bak", overwrite: true);
            AtomicFile.Replace(tempPath, fullPath);
        }
        catch
        {
            canSave = false;
            throw;
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private IDisposable AcquireStoreLock()
    {
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (directory is null) throw new IOException("The settings directory could not be resolved.");
        return LocalConnectionRepository.AcquireWorkspaceLock(Path.Combine(directory, "connections.json"));
    }

    private static WayPointAppSettings Normalize(WayPointAppSettings settings)
    {
        string themeValue = settings.Theme ?? "";
        string protocolValue = settings.DefaultConnectionProtocol ?? "";
        string accentValue = settings.Accent ?? "";
        string densityValue = settings.TreeDensity ?? "";
        string theme = new[] { "Dark", "Light", "System" }.Contains(themeValue, StringComparer.OrdinalIgnoreCase)
            ? themeValue[..1].ToUpperInvariant() + themeValue[1..].ToLowerInvariant()
            : "Dark";
        string protocol = new[] { "RDP", "SSH" }.Contains(protocolValue, StringComparer.OrdinalIgnoreCase)
            ? protocolValue.ToUpperInvariant()
            : "RDP";
        string accent = new[] { "Cyan", "Blue", "Violet", "Emerald" }.Contains(accentValue, StringComparer.OrdinalIgnoreCase)
            ? accentValue[..1].ToUpperInvariant() + accentValue[1..].ToLowerInvariant()
            : "Cyan";
        string density = new[] { "Comfortable", "Compact" }.Contains(densityValue, StringComparer.OrdinalIgnoreCase)
            ? densityValue[..1].ToUpperInvariant() + densityValue[1..].ToLowerInvariant()
            : "Comfortable";
        double width = double.IsFinite(settings.Width) && settings.Width > 0 ? settings.Width : 1320;
        double height = double.IsFinite(settings.Height) && settings.Height > 0 ? settings.Height : 800;
        double treeWidth = double.IsFinite(settings.TreeWidth) && settings.TreeWidth > 0 ? settings.TreeWidth : 300;
        return settings with
        {
            Theme = theme,
            DefaultConnectionProtocol = protocol,
            Accent = accent,
            TreeDensity = density,
            Width = width,
            Height = height,
            TreeWidth = treeWidth,
            SqlServer = settings.SqlServer ?? "",
            SqlDatabase = settings.SqlDatabase ?? "",
            SqlUsername = settings.SqlUsername ?? "",
            SqlFavorites = settings.SqlFavorites ?? new Dictionary<string, Guid[]>(StringComparer.OrdinalIgnoreCase),
            SqlRecent = settings.SqlRecent ?? new Dictionary<string, Guid[]>(StringComparer.OrdinalIgnoreCase)
        };
    }
}
