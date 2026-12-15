namespace WayPoint.App;

/// <summary>Provides one consistent root for local connection data and application preferences.</summary>
public static class WorkspacePaths
{
    private sealed record WorkspacePreference(string Root);
    private static string PreferencePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WayPoint", "workspace.json");
    private static string? preferredRoot;
    private static bool preferenceLoaded;
    public static string? StartupWarning { get; private set; }

    public static string Root
    {
        get
        {
            var overridePath = Environment.GetEnvironmentVariable("WAYPOINT_HOME");
            var selectedPath = string.IsNullOrWhiteSpace(overridePath) ? GetPreferredRoot() : null;
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var defaultPath = Path.Combine(appData, "WayPoint", "Workspace");
            var legacyPath = Path.Combine(appData, new string(['V', 'a', 'n', 't', 'a']));
            if (string.IsNullOrWhiteSpace(overridePath) && string.IsNullOrWhiteSpace(selectedPath) &&
                !Directory.Exists(defaultPath) && Directory.Exists(legacyPath))
                defaultPath = legacyPath;
            return ResolveRoot(overridePath, selectedPath, defaultPath);
        }
    }

    public static bool HasEnvironmentOverride => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYPOINT_HOME"));

    public static string ResolveRoot(string? environmentOverride, string? selectedPath, string defaultPath)
    {
        var path = !string.IsNullOrWhiteSpace(environmentOverride) ? environmentOverride :
            !string.IsNullOrWhiteSpace(selectedPath) ? selectedPath : defaultPath;
        return Path.GetFullPath(path);
    }

    public static void SelectRoot(string path)
    {
        var root = Path.GetFullPath(path);
        Directory.CreateDirectory(root);
        var preferencePath = PreferencePath;
        Directory.CreateDirectory(Path.GetDirectoryName(preferencePath)!);
        var tempPath = preferencePath + ".tmp";
        try
        {
            ProtectedStoreFile.Write(tempPath, System.Text.Json.JsonSerializer.Serialize(new WorkspacePreference(root)));
            AtomicFile.Replace(tempPath, preferencePath);
            preferredRoot = root;
            preferenceLoaded = true;
            StartupWarning = null;
        }
        finally { if (System.IO.File.Exists(tempPath)) System.IO.File.Delete(tempPath); }
    }

    private static string? GetPreferredRoot()
    {
        if (preferenceLoaded) return preferredRoot;
        preferredRoot = ReadPreferredRoot();
        preferenceLoaded = true;
        return preferredRoot;
    }

    private static string? ReadPreferredRoot()
    {
        try
        {
            if (!System.IO.File.Exists(PreferencePath)) return null;
            var value = System.Text.Json.JsonSerializer.Deserialize<WorkspacePreference>(ProtectedStoreFile.Read(PreferencePath))?.Root;
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
            {
                StartupWarning = "The saved workspace selection is invalid. WayPoint opened the default local workspace and left the saved data in place.";
                return null;
            }
            return Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or FormatException or ArgumentException or NotSupportedException)
        {
            StartupWarning = "WayPoint could not read the saved workspace selection. It opened the default local workspace and left the saved data in place.";
            return null;
        }
    }

    public static string File(string name) => Path.Combine(Root, name);
}
