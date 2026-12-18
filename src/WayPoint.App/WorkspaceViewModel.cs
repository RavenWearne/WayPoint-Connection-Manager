using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace WayPoint.App;

public enum TreeDropPlacement { None, Before, After, Into, AppendRoot }

public sealed class ConnectionNode : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public Guid Id { get; init; } = Guid.NewGuid();
    [JsonIgnore] public string? SqlConstantId { get; set; }
    [JsonIgnore] public string? SqlParentId { get; set; }
    [JsonIgnore] public byte[]? SqlRowVersion { get; set; }
    [JsonIgnore] public string? SqlWorkspaceIdentity { get; set; }
    [JsonIgnore] public ConnectionNode? SqlOriginalNode { get; set; }
    [JsonIgnore] public Dictionary<string, bool>? SqlInheritanceFlags { get; set; }
    [JsonIgnore] public Dictionary<string, bool>? SqlOriginalInheritanceGroups { get; set; }
    [JsonIgnore] public bool SqlInheritPassword { get; set; }
    [JsonIgnore] public bool SqlInheritGatewayPassword { get; set; }
    [JsonIgnore] public bool SqlHasEffectivePassword { get; set; }
    [JsonIgnore] public bool SqlHasEffectiveGatewayPassword { get; set; }
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "";
    public string Host { get; set; } = "";
    public int? Port { get; set; }
    public int? DefaultPort { get; set; }
    public string Username { get; set; } = "";
    public string HostKeyFingerprint { get; set; } = "";
    public string DefaultUsername { get; set; } = "";
    public RdpConnectionOptions? DefaultRdpOptions { get; set; }
    public SshConnectionOptions? DefaultSshOptions { get; set; }
    public bool InheritPort { get; set; } = true;
    public bool InheritUsername { get; set; } = true;
    public bool InheritSshOptions { get; set; } = true;
    public bool InheritRdpOptions { get; set; } = true;
    public bool InheritRdpDomain { get; set; }
    public bool InheritRdpDisplay { get; set; }
    public bool InheritRdpColorDepth { get; set; }
    public bool InheritRdpRedirection { get; set; }
    public bool InheritRdpGateway { get; set; }
    // Kept for old local profile files; new persistence uses the per-setting flags below.
    public bool InheritRdpAudio { get; set; }
    public bool InheritRdpAudioOutput { get; set; }
    public bool InheritRdpMicrophone { get; set; }
    public bool InheritRdpSecurity { get; set; }
    public bool IsFolder => string.Equals(Protocol, "Folder", StringComparison.OrdinalIgnoreCase);
    public string Icon => IsFolder ? "DIR" : Protocol switch { "RDP" => "RDP", "SSH" => "SSH", "HTTPS" => "WEB", _ => Protocol.ToUpperInvariant() };
    public bool IsFavorite { get; set; }
    public string Notes { get; set; } = "";
    public RdpConnectionOptions RdpOptions { get; set; } = new();
    public SshConnectionOptions SshOptions { get; set; } = new();
    private bool isExpanded;
    [JsonIgnore] public bool IsExpanded { get => isExpanded; set { if (isExpanded == value) return; isExpanded = value; Raise(); } }
    private bool isSelected;
    [JsonIgnore] public bool IsSelected { get => isSelected; set { if (isSelected == value) return; isSelected = value; Raise(); } }
    private TreeDropPlacement dropPlacement;
    [JsonIgnore] public TreeDropPlacement DropPlacement { get => dropPlacement; set { if (dropPlacement == value) return; dropPlacement = value; Raise(); } }
    public ObservableCollection<ConnectionNode> Children { get; init; } = [];
}

public sealed class RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => execute(parameter);
}

public sealed record ActivityEntry(DateTimeOffset Time, string Action, string Item);
public sealed record EffectiveConnectionSettings(string Protocol, string Host, int Port, string Username);
public enum RdpGatewayUsageMethod { Direct = 0, Always = 1, Detect = 2, Default = 3, DirectWithLocalBypass = 4 }
public enum RdpGatewayAuthentication { Password = 0, SmartCard = 1, Any = 4 }
public enum RdpAudioRedirection { PlayOnClient = 0, PlayOnRemote = 1, Disabled = 2 }
public enum RdpServerAuthenticationLevel { Require = 1, Warn = 2 }
public sealed record RdpChoice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}
public static class RdpOptionChoices
{
    public static readonly RdpChoice<int>[] ColorDepth =
    [
        new(8, "256 colours (8-bit)"),
        new(15, "High colour (15-bit)"),
        new(16, "High colour (16-bit)"),
        new(24, "True colour (24-bit)"),
        new(32, "True colour (32-bit)")
    ];
    public static readonly RdpChoice<RdpGatewayAuthentication>[] GatewayAuthentication =
    [
        new(RdpGatewayAuthentication.Password, "Password"),
        new(RdpGatewayAuthentication.SmartCard, "Smart card"),
        new(RdpGatewayAuthentication.Any, "Use any available method")
    ];
    public static readonly RdpChoice<RdpAudioRedirection>[] AudioRedirection =
    [
        new(RdpAudioRedirection.PlayOnClient, "Play on this computer"),
        new(RdpAudioRedirection.PlayOnRemote, "Play on the remote computer"),
        new(RdpAudioRedirection.Disabled, "Do not play audio")
    ];
    public static readonly RdpChoice<RdpServerAuthenticationLevel>[] ServerAuthentication =
    [
        new(RdpServerAuthenticationLevel.Require, "Require server authentication"),
        new(RdpServerAuthenticationLevel.Warn, "Warn if server authentication fails")
    ];

    public static RdpServerAuthenticationLevel ParseMRemoteServerAuthentication(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "WARN" => RdpServerAuthenticationLevel.Warn,
            // The old mRemoteNG NoAuth option disables server identity checks.
            // WayPoint deliberately normalizes it to Require for all launches.
            _ => RdpServerAuthenticationLevel.Require
        };

    public static string ToMRemoteServerAuthentication(RdpServerAuthenticationLevel value) => value switch
    {
        RdpServerAuthenticationLevel.Warn => "Warn",
        _ => "Strict"
    };

    public static int GetColorDepth(object? selectedValue) =>
        selectedValue is int value && ColorDepth.Any(choice => choice.Value == value) ? value : 32;

    public static int ParseMRemoteColorDepth(string? value, int fallback = 32)
    {
        string colors = (value ?? "").Replace("Colors", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Bit", "", StringComparison.OrdinalIgnoreCase).Replace(" ", "", StringComparison.Ordinal);
        if (colors.Contains("256", StringComparison.OrdinalIgnoreCase) || colors.Contains("8", StringComparison.OrdinalIgnoreCase)) return 8;
        if (colors.Contains("15", StringComparison.OrdinalIgnoreCase)) return 15;
        if (colors.Contains("16", StringComparison.OrdinalIgnoreCase)) return 16;
        if (colors.Contains("24", StringComparison.OrdinalIgnoreCase)) return 24;
        if (colors.Contains("32", StringComparison.OrdinalIgnoreCase)) return 32;
        return fallback;
    }

    public static (int Width, int Height) ParseMRemoteResolution(string? value)
    {
        string resolution = (value ?? "").Trim();
        if (resolution.StartsWith("Res", StringComparison.OrdinalIgnoreCase)) resolution = resolution[3..];
        int separator = resolution.IndexOf('x', StringComparison.OrdinalIgnoreCase);
        if (separator <= 0 || separator == resolution.Length - 1) return (0, 0);
        if (!int.TryParse(resolution.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out int width) ||
            !int.TryParse(resolution.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int height) ||
            width is < 200 or > 16384 || height is < 200 or > 16384)
            return (0, 0);
        return (width, height);
    }

    public static bool IsMRemoteSmartSizing(string? value) =>
        string.Equals(value?.Trim(), "SmartSize", StringComparison.OrdinalIgnoreCase);
}
public sealed record RdpConnectionOptions(string Domain = "", int DesktopWidth = 0, int DesktopHeight = 0, int ColorDepth = 32,
    bool RedirectClipboard = true, bool RedirectDrives = false, bool RedirectPrinters = false,
    string GatewayHost = "", RdpGatewayUsageMethod GatewayUsage = RdpGatewayUsageMethod.Direct,
    RdpGatewayAuthentication GatewayAuthentication = RdpGatewayAuthentication.Password,
    RdpAudioRedirection AudioRedirection = RdpAudioRedirection.PlayOnClient, bool RedirectMicrophone = false,
    bool EnableNetworkLevelAuthentication = true, bool UseMultipleMonitors = false,
    string GatewayUsername = "", string GatewayDomain = "", bool UseConnectionCredentials = true, bool SmartSizing = false,
    RdpServerAuthenticationLevel ServerAuthenticationLevel = RdpServerAuthenticationLevel.Require)
{
    public bool IsValid(bool requireGatewayHost = true) =>
        Domain is not null && Domain.Length <= 256 && GatewayHost is not null && GatewayHost.Length <= 2048 &&
        GatewayUsername is not null && GatewayUsername.Length <= 256 && GatewayDomain is not null && GatewayDomain.Length <= 256 &&
        DesktopWidth is >= 0 and <= 16384 && DesktopHeight is >= 0 and <= 16384 &&
        RdpOptionChoices.ColorDepth.Any(choice => choice.Value == ColorDepth) && Enum.IsDefined(GatewayUsage) &&
        Enum.IsDefined(GatewayAuthentication) && Enum.IsDefined(AudioRedirection) && Enum.IsDefined(ServerAuthenticationLevel) &&
        (DesktopWidth == 0) == (DesktopHeight == 0) &&
        (!requireGatewayHost || GatewayUsage is not (RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect) || !string.IsNullOrWhiteSpace(GatewayHost));
}

public sealed class WorkspaceViewModel : INotifyPropertyChanged
{
    private readonly List<ConnectionNode> roots;
    private readonly Dispatcher? searchDispatcher;
    private readonly ConnectionTreeSearchTestHooks? searchTestHooks;
    private readonly string dataPath;
    private readonly LocalConnectionRepository connectionRepository;
    private readonly SessionWorkspaceState sessionWorkspace = new();
    private readonly ProtocolSessionAdapter protocolSessions;
    private readonly TransientConnectionCredentialStore transientConnectionCredentials = new();
    private List<ConnectionNode>? localRootsBeforeSql;
    private string? sqlDatabase;
    private string? sqlWorkspaceIdentity;
    private bool sqlWorkspaceWritable;
    private bool storageWritable = true;
    private string search = "";
    private ConnectionNode? selected;
    private string detailNotes = "";
    private string treeMode = "All";
    private SearchCancellation? pendingSearchCancellation;
    private long searchRequestVersion;
    private Dictionary<Guid, ConnectionNode> filteredProjectionFolders = [];
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(120);
    private readonly List<Guid> recentIds = [];
    private readonly HashSet<Guid> sqlFavoriteIds = [];
    private readonly List<Guid> sqlRecentIds = [];
    public ObservableCollection<ActivityEntry> Activity { get; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<ConnectionNode>? ConnectionRequested;
    public string? StorageWarning { get; private set; }
    public bool StorageWritable => storageWritable;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public WorkspaceViewModel(string? storagePath = null)
        : this(storagePath, Application.Current?.Dispatcher, null)
    {
    }

    internal WorkspaceViewModel(string? storagePath, ConnectionTreeSearchTestHooks searchTestHooks)
        : this(storagePath, null, searchTestHooks ?? throw new ArgumentNullException(nameof(searchTestHooks)))
    {
    }

    private WorkspaceViewModel(string? storagePath, Dispatcher? dispatcher, ConnectionTreeSearchTestHooks? testHooks)
    {
        searchDispatcher = dispatcher;
        searchTestHooks = testHooks;
        protocolSessions = new ProtocolSessionAdapter(sessionWorkspace);
        sessionWorkspace.PropertyChanged += (_, e) => Changed(e.PropertyName);
        dataPath = storagePath ?? WorkspacePaths.File("connections.json");
        connectionRepository = new LocalConnectionRepository(dataPath);
        Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
        roots = [];
        bool recoveryFailed = false;
        try { connectionRepository.RecoverPendingSave(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            roots = CreateData(); storageWritable = false; recoveryFailed = true;
            StorageWarning = "A pending local-store recovery could not be completed safely. The original files were left in place and this workspace is read-only.";
            DiagnosticLog.Write("Local connection/recycle recovery could not complete", ex);
        }
        bool newWorkspace = !File.Exists(dataPath);
        bool recoveredFromBackup = false;
        bool removedLegacyDemoWorkspace = false;
        List<ConnectionNode>? preservedLegacyDemoWorkspace = null;
        if (!recoveryFailed)
        try { roots = File.Exists(dataPath) ? connectionRepository.Load() : CreateData(); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            roots = CreateData(); storageWritable = false;
            StorageWarning = "This encrypted connection store belongs to another Windows user or could not be decrypted. The workspace is read-only to protect the existing data.";
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or FormatException)
        {
            var preserved = dataPath + ".corrupt-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-ffff");
            try
            {
                ProtectedStoreFile.PreserveCorrupt(dataPath, preserved);
                if (File.Exists(dataPath + ".bak"))
                {
                    try { roots = connectionRepository.Load(dataPath + ".bak"); connectionRepository.EstablishBaselineAfterRecovery(); recoveredFromBackup = true; StorageWarning = $"The invalid connection file was preserved as {Path.GetFileName(preserved)} in encrypted form. The last valid backup has been loaded."; }
                    catch (System.Security.Cryptography.CryptographicException) { roots = CreateData(); storageWritable = false; StorageWarning = "The encrypted backup belongs to another Windows user or could not be decrypted. The workspace is read-only to protect the existing data."; }
                    catch (Exception backupError) when (backupError is System.Text.Json.JsonException or InvalidDataException or FormatException) { roots = CreateData(); StorageWarning = $"The invalid connection file was preserved as {Path.GetFileName(preserved)} in encrypted form. Its backup is also invalid; an empty local workspace was opened."; }
                }
                else { roots = CreateData(); StorageWarning = $"The invalid connection file was preserved as {Path.GetFileName(preserved)}. An empty local workspace was opened."; }
            }
        catch (Exception preserveError) when (preserveError is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { roots = CreateData(); storageWritable = false; StorageWarning = "The local connection file is invalid and could not be preserved safely. The workspace is read-only to protect the original file."; }
        }
        if (!newWorkspace && storageWritable && IsUnmodifiedLegacyDemoWorkspace(roots))
        {
            preservedLegacyDemoWorkspace = roots;
            roots = [];
            removedLegacyDemoWorkspace = true;
        }
        if (storageWritable)
        {
            var legacyPath = File.Exists(dataPath) ? dataPath : recoveredFromBackup ? dataPath + ".bak" : null;
            try
            {
                if (legacyPath is not null && !ProtectedStoreFile.IsProtected(legacyPath) && !removedLegacyDemoWorkspace)
                    ProtectedStoreFile.Migrate(legacyPath, preserveBackup: legacyPath == dataPath);
                if (File.Exists(dataPath + ".bak") && !ProtectedStoreFile.IsProtected(dataPath + ".bak")) ProtectedStoreFile.Migrate(dataPath + ".bak", preserveBackup: false);
            }
            catch (Exception migrationError) when (migrationError is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                storageWritable = false;
                StorageWarning = "The connection data loaded, but it could not be encrypted for this Windows user. The workspace is read-only until the data can be protected.";
            }
        }
        if (storageWritable)
        {
            try { if (File.Exists(dataPath + ".recycle.json")) recycleBin.AddRange(connectionRepository.LoadRecycleBin()); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or FormatException or IOException or UnauthorizedAccessException)
            { storageWritable = false; StorageWarning ??= "The Recycle Bin could not be loaded safely. This workspace is read-only to protect its files."; }
            try { recentIds.AddRange(connectionRepository.LoadRecentIds()); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or FormatException or IOException or UnauthorizedAccessException)
            { storageWritable = false; StorageWarning ??= "Recent-connection metadata could not be loaded safely. This workspace is read-only to protect its files."; }
            try { foreach (var entry in connectionRepository.LoadActivity()) Activity.Add(entry); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or FormatException or IOException or UnauthorizedAccessException)
            { storageWritable = false; StorageWarning ??= "Activity history could not be loaded safely. This workspace is read-only to protect its files."; }
        }
        try
        {
            var state = connectionRepository.LoadViewState();
            if (state is { } savedState)
            {
                var expanded = savedState.ExpandedFolders?.ToHashSet() ?? [];
                foreach (var folder in Flatten(roots).Where(n => n.IsFolder)) folder.IsExpanded = expanded.Contains(folder.Id);
                if (savedState.SelectedId is Guid id) Selected = Find(roots, id);
            }
            else foreach (var folder in roots.Where(n => n.IsFolder)) folder.IsExpanded = true;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
        { foreach (var folder in roots.Where(n => n.IsFolder)) folder.IsExpanded = true; }
        if ((newWorkspace || recoveredFromBackup || removedLegacyDemoWorkspace) && storageWritable)
        {
            try
            {
                Persist();
                if (removedLegacyDemoWorkspace && File.Exists(dataPath + ".bak"))
                {
                    try { ProtectedStoreFile.Migrate(dataPath + ".bak", preserveBackup: false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                    { DiagnosticLog.Write("Legacy demo backup could not be re-encrypted after workspace cleanup", ex); }
                }
            }
            catch (Exception ex) when (removedLegacyDemoWorkspace && (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidDataException))
            {
                try { roots = connectionRepository.Load(); }
                catch (Exception reloadError) when (reloadError is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidDataException or System.Text.Json.JsonException or FormatException)
                {
                    DiagnosticLog.Write("Local workspace could not be reloaded after demo cleanup was rejected", reloadError);
                    roots = preservedLegacyDemoWorkspace ?? roots;
                }
                storageWritable = false;
                StorageWarning = "The untouched demonstration connections could not be safely removed because the local workspace could not be saved. The original connections were preserved and this workspace is read-only.";
                DiagnosticLog.Write("Legacy demonstration workspace could not be removed safely", ex);
            }
        }
        FilteredRoots = roots;
        EditCommand = new RelayCommand(p => { if (p is ConnectionNode node) Selected = Find(roots, node.Id); });
        ToggleFavoriteCommand = new RelayCommand(_ => ToggleFavorite(), _ => (IsSqlWorkspace || storageWritable) && Selected is { IsFolder: false });
        DuplicateCommand = new RelayCommand(_ => Duplicate(), _ => !IsSqlWorkspace && storageWritable && Selected is not null);
        OpenCommand = new RelayCommand(_ => Open(), _ => Selected is { IsFolder: false });
        CloseCommand = new RelayCommand(p => { if (p is ConnectionSession session) CloseSession(session); });
        RefreshCommand = new RelayCommand(_ => RefreshConnections());
    }
    public ICommand EditCommand { get; }
    public string WorkspacePath => Path.GetDirectoryName(dataPath) ?? WorkspacePaths.Root;
    public bool IsSqlWorkspace => localRootsBeforeSql is not null;
    public string WorkspaceIdentity => IsSqlWorkspace
        ? sqlWorkspaceIdentity ?? sqlDatabase ?? ""
        : Path.GetFullPath(WorkspacePath).ToUpperInvariant();
    public bool IsSqlWorkspaceWritable => IsSqlWorkspace && sqlWorkspaceWritable;
    public void SuspendSqlWrites()
    {
        sqlWorkspaceWritable = false;
        Changed(nameof(IsSqlWorkspaceWritable)); Changed(nameof(IsSqlReadOnlyWorkspace));
        CommandManager.InvalidateRequerySuggested();
    }
    public bool IsSqlReadOnlyWorkspace => IsSqlWorkspace && !sqlWorkspaceWritable;
    public ICommand ToggleFavoriteCommand { get; }
    public event Action<Guid, bool>? SqlFavoriteChanged;
    public event Action<IReadOnlyList<Guid>>? SqlRecentChanged;
    public ICommand DuplicateCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand CloseCommand { get; }
    public void CloseSession(ConnectionSession session)
    {
        protocolSessions.Unbind(session);
        sessionWorkspace.Remove(session);
        session.SshTerminalSession?.Dispose();
        session.LiveSshSession?.Dispose();
        session.LiveTelnetSession?.Dispose();
        session.LiveVncSession?.Dispose();
        // Remove the tab before asking the native RDP control to disconnect. COM teardown
        // can take time; the UI should become available as soon as the user closes the tab.
        session.LiveRdpControl?.DeferDisposeUntilTabCloses(session.SourceConnectionId);
    }
    public void RefreshConnections()
    {
        if (IsSqlWorkspace) throw new InvalidOperationException("Refresh the SQL workspace from Database settings so its authentication can be confirmed again.");
        var refreshedRoots = connectionRepository.Load();
        var expandedFolderIds = Flatten(roots).Where(node => node.IsFolder && node.IsExpanded).Select(node => node.Id).ToHashSet();
        Guid? selectedId = Selected?.Id;

        Selected = null;
        roots.Clear();
        roots.AddRange(refreshedRoots);
        foreach (var folder in Flatten(roots).Where(node => node.IsFolder))
            folder.IsExpanded = expandedFolderIds.Contains(folder.Id);
        Selected = selectedId is Guid id ? Find(roots, id) : null;
        Search = "";
        Refilter();
    }
    public ICommand RefreshCommand { get; }
    public ObservableCollection<ConnectionSession> Sessions => sessionWorkspace.Sessions;
    public ConnectionSession? FindSessionForConnection(Guid connectionId) => sessionWorkspace.FindForConnection(connectionId, WorkspaceIdentity);
    public ConnectionSession? FindActiveSessionForConnection(Guid connectionId) => sessionWorkspace.FindActiveForConnection(connectionId, WorkspaceIdentity);
    public IEnumerable<ConnectionNode> FilteredRoots { get; private set; }
    public IEnumerable<ConnectionNode> AllRoots => roots;
    public string TreeMode { get => treeMode; private set { treeMode = value; Changed(); Changed(nameof(TreeHeading)); Refilter(); } }
    public string TreeHeading => TreeMode switch { "Favorites" => "Favorites", "Recent" => "Recent", _ => "Connections" };
    public void ShowAll() => TreeMode = "All";
    public void ShowFavorites() => TreeMode = "Favorites";
    public void ShowRecent() => TreeMode = "Recent";
    public string ConnectionCount
    {
        get
        {
            int count = CountConnections(roots);
            return $"{count} connection{(count == 1 ? "" : "s")}";
        }
    }
    public void ShowSqlReadOnlyWorkspace(IEnumerable<ConnectionNode> sqlRoots, string database, string? workspaceIdentity = null)
        => ShowSqlWorkspace(sqlRoots, database, writable: false, workspaceIdentity: workspaceIdentity);

    public void ShowSqlWorkspace(IEnumerable<ConnectionNode> sqlRoots, string database, bool writable, string? workspaceIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(sqlRoots);
        if (string.IsNullOrWhiteSpace(database)) throw new ArgumentException("A database name is required.", nameof(database));
        var replacement = sqlRoots.ToList();
        string nextWorkspaceIdentity = string.IsNullOrWhiteSpace(workspaceIdentity) ? database.Trim() : workspaceIdentity.Trim();
        bool sameWorkspace = IsSqlWorkspace && string.Equals(sqlWorkspaceIdentity, nextWorkspaceIdentity, StringComparison.OrdinalIgnoreCase);
        string nextTreeMode = sameWorkspace ? treeMode : "All";
        HashSet<Guid> expandedFolderIds = IsSqlWorkspace
            ? Flatten(roots).Where(node => node.IsFolder && node.IsExpanded).Select(node => node.Id).ToHashSet()
            : [];
        Guid? selectedId = IsSqlWorkspace ? Selected?.Id : null;
        string previousSearch = IsSqlWorkspace ? Search : "";
        localRootsBeforeSql ??= roots.ToList();
        transientConnectionCredentials.Clear();
        roots.Clear();
        roots.AddRange(replacement);
        foreach (var node in Flatten(roots))
        {
            if (node.IsFolder) node.IsExpanded = expandedFolderIds.Contains(node.Id);
            else node.IsFavorite = sqlFavoriteIds.Contains(node.Id);
        }
        sqlDatabase = database.Trim();
        sqlWorkspaceIdentity = nextWorkspaceIdentity;
        sqlWorkspaceWritable = writable;
        Selected = selectedId is Guid id ? Find(roots, id) : null;
        treeMode = nextTreeMode;
        Search = previousSearch;
        Changed(nameof(TreeMode));
        Changed(nameof(TreeHeading));
        Changed(nameof(ConnectionCount));
        CommandManager.InvalidateRequerySuggested();
        Refilter();
    }

    internal void RevealImportedSqlConnections(IReadOnlyList<SqlConnectionImportItem> items, Guid? destinationFolderId)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (!IsSqlWorkspace) throw new InvalidOperationException("Imported SQL connections can only be revealed in a SQL workspace.");

        Search = "";
        ShowAll();
        var destination = destinationFolderId is Guid id ? Find(roots, id) : null;
        if (destinationFolderId.HasValue && destination is null)
            throw new InvalidOperationException("The SQL import destination is no longer available after refresh.");
        if (destination is not null) destination.IsExpanded = true;

        foreach (var item in items)
        {
            IEnumerable<ConnectionNode> siblings = destination is null ? roots : destination.Children;
            foreach (string folderName in item.FolderPath)
            {
                var folder = siblings.FirstOrDefault(node => node.IsFolder &&
                    node.Name.Trim().Equals(folderName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (folder is null) break;
                folder.IsExpanded = true;
                siblings = folder.Children;
            }
        }

        var firstImported = items.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Node.SqlConstantId));
        if (firstImported is not null) Selected = Find(roots, firstImported.Node.Id);
    }

    public void ReturnToLocalWorkspace()
    {
        if (localRootsBeforeSql is null) return;
        transientConnectionCredentials.Clear();
        roots.Clear();
        roots.AddRange(localRootsBeforeSql);
        localRootsBeforeSql = null;
        sqlDatabase = null;
        sqlWorkspaceIdentity = null;
        sqlWorkspaceWritable = false;
        Selected = null;
        treeMode = "All";
        Search = "";
        Changed(nameof(TreeMode));
        Changed(nameof(TreeHeading));
        Changed(nameof(ConnectionCount));
        CommandManager.InvalidateRequerySuggested();
        Refilter();
    }
    internal string? GetTransientGatewayPassword(Guid connectionId) =>
        transientConnectionCredentials.GetGatewayPassword(WorkspaceIdentity, connectionId);
    internal void SetTransientGatewayPassword(Guid connectionId, string? password) =>
        transientConnectionCredentials.SetGatewayPassword(WorkspaceIdentity, connectionId, password);
    public IEnumerable<ConnectionNode> Favorites => Flatten(roots).Where(n => n.IsFavorite);
    public IEnumerable<ConnectionNode> RecentlyUsed => (IsSqlWorkspace ? sqlRecentIds : recentIds).Select(id => Find(roots, id)).Where(n => n != null).Cast<ConnectionNode>();
    public void SetSqlWorkspacePreferences(IEnumerable<Guid> favorites, IEnumerable<Guid> recent)
    {
        ArgumentNullException.ThrowIfNull(favorites);
        ArgumentNullException.ThrowIfNull(recent);
        sqlFavoriteIds.Clear(); sqlFavoriteIds.UnionWith(favorites);
        sqlRecentIds.Clear(); sqlRecentIds.AddRange(recent.Distinct().Take(20));
        foreach (var node in Flatten(roots).Where(node => !node.IsFolder)) node.IsFavorite = sqlFavoriteIds.Contains(node.Id);
        Changed(nameof(Favorites)); Changed(nameof(RecentlyUsed)); Refilter();
    }
    public string SessionCount => sessionWorkspace.SessionCount;
    public void RegisterDetachedSession()
    {
        sessionWorkspace.RegisterDetached();
    }
    public void UnregisterDetachedSession()
    {
        sessionWorkspace.UnregisterDetached();
    }
    public string Search
    {
        get => search;
        set { if (search == value) return; search = value; Changed(); Refilter(countMayHaveChanged: false); }
    }
    public ConnectionNode? Selected
    {
        get => selected;
        set
        {
            // Updating IsSelected can synchronously raise Tree_SelectionChanged,
            // which re-enters this setter and may clear the backing field before
            // this invocation resumes. Keep the old/new nodes and projection map
            // stable across those WPF notifications.
            ConnectionNode? previousSelection = selected;
            if (ReferenceEquals(previousSelection, value)) return;
            Dictionary<Guid, ConnectionNode> projectionFolders = filteredProjectionFolders;
            if (previousSelection is not null)
            {
                previousSelection.IsSelected = false;
                if (projectionFolders.TryGetValue(previousSelection.Id, out var previousProjection)) previousProjection.IsSelected = false;
            }
            selected = value;
            if (value is not null)
            {
                value.IsSelected = true;
                if (projectionFolders.TryGetValue(value.Id, out var currentProjection)) currentProjection.IsSelected = true;
            }
            Changed(); Changed(nameof(DetailName)); detailNotes = selected?.Notes ?? ""; Changed(nameof(DetailInfo)); Changed(nameof(DetailNotes)); CommandManager.InvalidateRequerySuggested();
        }
    }
    public void SetExpandedRecursively(Guid folderId, bool expanded)
    {
        if (Find(roots, folderId) is not { IsFolder: true } folder) return;
        foreach (var node in Flatten([folder]).Where(n => n.IsFolder)) node.IsExpanded = expanded;
    }
    public void SaveViewState()
    {
        if (IsSqlWorkspace) return;
        connectionRepository.SaveViewState(Flatten(roots).Where(node => node.IsFolder && node.IsExpanded).Select(node => node.Id), Selected?.Id);
    }
    public bool SortConnectionsAlphanumerically()
    {
        EnsureWorkspaceWritable();
        var plan = ConnectionTreeSorter.CreatePlan(roots);
        var changedGroups = plan.Groups.Where(group => group.NeedsSorting).ToArray();
        if (changedGroups.Length == 0) return false;

        try
        {
            foreach (var group in changedGroups)
                ConnectionTreeSorter.ApplyGroupOrder(group.Items, group.SortedOrder);
            Persist();
        }
        catch
        {
            foreach (var group in changedGroups)
                ConnectionTreeSorter.ApplyGroupOrder(group.Items, group.CurrentOrder);
            Refilter();
            throw;
        }

        Refilter();
        return true;
    }
    public string DetailNotes
    {
        get => detailNotes;
        set
        {
            if (IsSqlWorkspace || !storageWritable) return;
            detailNotes = value;
            if (Selected is { IsFolder: false } node) { node.Notes = value; Persist(); Refilter(countMayHaveChanged: false); }
            Changed();
        }
    }
    public string DetailName => Selected?.Name ?? "Select a connection";
    public EffectiveConnectionSettings? GetEffectiveSettings(Guid id)
    {
        var path = new List<ConnectionNode>();
        if (!FindPath(roots, id, path) || path.Count == 0) return null;
        var node = path[^1];
        int? inheritedPort = path.Take(path.Count - 1).Select(n => n.DefaultPort).LastOrDefault(p => p.HasValue);
        string inheritedUser = path.Take(path.Count - 1).Select(n => n.DefaultUsername).LastOrDefault(u => !string.IsNullOrWhiteSpace(u)) ?? "";
        int port = node.Port ?? inheritedPort ?? (node.Protocol switch { "SSH" => 22, "RDP" => 3389, "VNC" => 5900, "HTTP" => 80, "HTTPS" => 443, _ => 23 });
        string user = string.IsNullOrWhiteSpace(node.Username) ? inheritedUser : node.Username;
        return new(node.Protocol, node.Host, port, user);
    }
    public RdpConnectionOptions? GetEffectiveRdpOptions(Guid id)
    {
        var path = new List<ConnectionNode>();
        if (!FindPath(roots, id, path) || path.Count < 2) return path.LastOrDefault()?.RdpOptions;
        var node = path[^1];
        if (node.SqlInheritanceFlags is not null)
        {
            T Resolve<T>(string flag, Func<RdpConnectionOptions, T> select)
            {
                for (int index = path.Count - 1; index >= 0; index--)
                {
                    var current = path[index];
                    if (index > 0 && current.SqlInheritanceFlags?.TryGetValue(flag, out bool inherit) == true && inherit) continue;
                    return select(current.IsFolder ? current.DefaultRdpOptions ?? current.RdpOptions : current.RdpOptions);
                }
                return select(node.RdpOptions);
            }
            return node.RdpOptions with
            {
                Domain = Resolve("InheritDomain", options => options.Domain),
                DesktopWidth = Resolve("InheritResolution", options => options.DesktopWidth),
                DesktopHeight = Resolve("InheritResolution", options => options.DesktopHeight),
                SmartSizing = Resolve("InheritResolution", options => options.SmartSizing),
                ColorDepth = Resolve("InheritColors", options => options.ColorDepth),
                RedirectDrives = Resolve("InheritRedirectDiskDrives", options => options.RedirectDrives),
                RedirectPrinters = Resolve("InheritRedirectPrinters", options => options.RedirectPrinters),
                RedirectClipboard = Resolve("InheritRedirectClipboard", options => options.RedirectClipboard),
                AudioRedirection = Resolve("InheritRedirectSound", options => options.AudioRedirection),
                RedirectMicrophone = Resolve("InheritRedirectAudioCapture", options => options.RedirectMicrophone),
                EnableNetworkLevelAuthentication = Resolve("InheritUseCredSsp", options => options.EnableNetworkLevelAuthentication),
                ServerAuthenticationLevel = Resolve("InheritRDPAuthenticationLevel", options => options.ServerAuthenticationLevel),
                GatewayHost = Resolve("InheritRDGatewayHostname", options => options.GatewayHost),
                GatewayUsername = Resolve("InheritRDGatewayUsername", options => options.GatewayUsername),
                GatewayDomain = Resolve("InheritRDGatewayDomain", options => options.GatewayDomain),
                GatewayUsage = Resolve("InheritRDGatewayUsageMethod", options => options.GatewayUsage),
                UseConnectionCredentials = Resolve("InheritRDGatewayUseConnectionCredentials", options => options.UseConnectionCredentials),
                GatewayAuthentication = Resolve("InheritRDGatewayUsageMethod", options => options.GatewayAuthentication),
                UseMultipleMonitors = Resolve("InheritResolution", options => options.UseMultipleMonitors)
            };
        }
        bool inheritAudioOutput = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpAudioOutput;
        bool inheritMicrophone = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpMicrophone;
        if (!(node.InheritRdpOptions || node.InheritRdpDomain || node.InheritRdpDisplay || node.InheritRdpColorDepth || node.InheritRdpRedirection || node.InheritRdpGateway || inheritAudioOutput || inheritMicrophone || node.InheritRdpSecurity)) return node.RdpOptions;
        var inherited = path.Take(path.Count - 1).Reverse().Select(parent => parent.DefaultRdpOptions).FirstOrDefault(options => options is not null);
        if (inherited is null) return node.RdpOptions;
        return node.RdpOptions with
        {
            Domain = node.InheritRdpOptions || node.InheritRdpDomain ? inherited.Domain : node.RdpOptions.Domain,
            DesktopWidth = node.InheritRdpOptions || node.InheritRdpDisplay ? inherited.DesktopWidth : node.RdpOptions.DesktopWidth,
            DesktopHeight = node.InheritRdpOptions || node.InheritRdpDisplay ? inherited.DesktopHeight : node.RdpOptions.DesktopHeight,
            SmartSizing = node.InheritRdpOptions || node.InheritRdpDisplay ? inherited.SmartSizing : node.RdpOptions.SmartSizing,
            ColorDepth = node.InheritRdpOptions || node.InheritRdpColorDepth ? inherited.ColorDepth : node.RdpOptions.ColorDepth,
            RedirectClipboard = node.InheritRdpOptions || node.InheritRdpRedirection ? inherited.RedirectClipboard : node.RdpOptions.RedirectClipboard,
            RedirectDrives = node.InheritRdpOptions || node.InheritRdpRedirection ? inherited.RedirectDrives : node.RdpOptions.RedirectDrives,
            RedirectPrinters = node.InheritRdpOptions || node.InheritRdpRedirection ? inherited.RedirectPrinters : node.RdpOptions.RedirectPrinters,
            GatewayHost = node.InheritRdpOptions || node.InheritRdpGateway ? inherited.GatewayHost : node.RdpOptions.GatewayHost,
            GatewayUsage = node.InheritRdpOptions || node.InheritRdpGateway ? inherited.GatewayUsage : node.RdpOptions.GatewayUsage,
            GatewayAuthentication = node.InheritRdpOptions || node.InheritRdpGateway ? inherited.GatewayAuthentication : node.RdpOptions.GatewayAuthentication,
            GatewayUsername = node.InheritRdpOptions || node.InheritRdpGateway ? inherited.GatewayUsername : node.RdpOptions.GatewayUsername,
            GatewayDomain = node.InheritRdpOptions || node.InheritRdpGateway ? inherited.GatewayDomain : node.RdpOptions.GatewayDomain,
            UseConnectionCredentials = node.InheritRdpOptions || node.InheritRdpGateway ? inherited.UseConnectionCredentials : node.RdpOptions.UseConnectionCredentials,
            AudioRedirection = inheritAudioOutput ? inherited.AudioRedirection : node.RdpOptions.AudioRedirection,
            RedirectMicrophone = inheritMicrophone ? inherited.RedirectMicrophone : node.RdpOptions.RedirectMicrophone,
            EnableNetworkLevelAuthentication = node.InheritRdpOptions || node.InheritRdpSecurity ? inherited.EnableNetworkLevelAuthentication : node.RdpOptions.EnableNetworkLevelAuthentication,
            ServerAuthenticationLevel = node.InheritRdpOptions || node.InheritRdpSecurity ? inherited.ServerAuthenticationLevel : node.RdpOptions.ServerAuthenticationLevel,
            UseMultipleMonitors = node.InheritRdpOptions || node.InheritRdpDisplay ? inherited.UseMultipleMonitors : node.RdpOptions.UseMultipleMonitors
        };
    }
    public SshConnectionOptions? GetEffectiveSshOptions(Guid id)
    {
        var path = new List<ConnectionNode>();
        if (!FindPath(roots, id, path) || path.Count == 0) return null;
        var node = path[^1];
        if (!node.InheritSshOptions) return node.SshOptions;
        return path.Take(path.Count - 1).Reverse().Select(parent => parent.DefaultSshOptions).FirstOrDefault(options => options is not null) ?? node.SshOptions;
    }
    public string GetFolderPath(Guid id)
    {
        var path = new List<ConnectionNode>();
        if (!FindPath(roots, id, path) || path.Count < 2) return "Top level";
        return string.Join(" › ", path.Take(path.Count - 1).Where(node => node.IsFolder).Select(node => node.Name));
    }
    public string GetFolderDisplayPath(Guid id)
    {
        if (Find(roots, id) is not { IsFolder: true } folder) return "";
        var parentPath = GetFolderPath(folder.Id);
        return parentPath == "Top level" ? folder.Name : $"{parentPath} › {folder.Name}";
    }

    public Guid? GetParentFolderId(Guid id) => FindParent(roots, id, null)?.Parent?.Id;
    public void SetHostKeyFingerprint(string fingerprint)
    {
        EnsureWorkspaceWritable();
        if (Selected is not { IsFolder: false } node) return;
        if (fingerprint.Length > 128) throw new ArgumentException("The host key fingerprint is too long.");
        node.HostKeyFingerprint = fingerprint.Trim();
        Record("Updated SSH host key pin", node.Name);
        Persist();
        Refilter();
    }
    private static bool FindPath(IEnumerable<ConnectionNode> nodes, Guid id, List<ConnectionNode> path)
    {
        foreach (var node in nodes) { path.Add(node); if (node.Id == id || FindPath(node.Children, id, path)) return true; path.RemoveAt(path.Count - 1); }
        return false;
    }
    public string DetailInfo
    {
        get
        {
            if (Selected == null) return "Connection details will appear here.";
            if (Selected.IsFolder) return $"Folder defaults · port {Selected.DefaultPort?.ToString() ?? "protocol default"}, user {Selected.DefaultUsername}";
            var value = GetEffectiveSettings(Selected.Id)!;
            return $"{value.Protocol} · {value.Host}:{value.Port}" + (string.IsNullOrWhiteSpace(value.Username) ? "" : $"\nUser: {value.Username}") + "\n\nSession settings inherit from parent folders unless overridden.";
        }
    }
    public object? SelectedTab { get => sessionWorkspace.SelectedTab; set => sessionWorkspace.SelectedTab = value; }
    public void AddSshSession(ConnectionNode connection, SshSession ssh, string? sourceWorkspaceIdentity = null)
    {
        string origin = sourceWorkspaceIdentity ?? WorkspaceIdentity;
        var terminal = new SshVirtualTerminalSession(ssh, Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);
        var session = new ConnectionSession(connection.Name, "SSH", connection.Host, connection.Id, origin)
        { LiveSshSession = ssh, SshTerminalSession = terminal, TerminalOutput = "Connected securely." };
        try { AttachSession(session, () => protocolSessions.BindSsh(session, ssh)); }
        catch { terminal.Dispose(); throw; }
        RecordSessionUseSafely(connection, origin, "Connected SSH session");
    }
    public void AddTelnetSession(ConnectionNode connection, TelnetSession telnet, string host, int port, string? sourceWorkspaceIdentity = null)
    {
        string origin = sourceWorkspaceIdentity ?? WorkspaceIdentity;
        var session = new ConnectionSession(connection.Name, "TELNET", host, connection.Id, origin)
        { LiveTelnetSession = telnet, TerminalOutput = $"Connected to {connection.Host}:{port}. Telnet traffic is unencrypted; do not enter sensitive information.\r\n" };
        AttachSession(session, () => protocolSessions.BindTelnet(session, telnet));
        RecordSessionUseSafely(connection, origin, "Connected Telnet session");
    }
    public void AddVncSession(ConnectionNode connection, VncSession vnc, object nativeView, string? sourceWorkspaceIdentity = null)
    {
        string origin = sourceWorkspaceIdentity ?? WorkspaceIdentity;
        var session = new ConnectionSession(connection.Name, "VNC", connection.Host, connection.Id, origin)
        { LiveVncSession = vnc, NativeView = nativeView };
        AttachSession(session, () => protocolSessions.BindVnc(session, vnc));
        RecordSessionUseSafely(connection, origin, "Connected VNC session");
    }
    public ConnectionSession AddRdpSession(ConnectionNode connection, bool waitingForPreviousTransport = false, string? sourceWorkspaceIdentity = null)
    {
        string origin = sourceWorkspaceIdentity ?? WorkspaceIdentity;
        var session = new ConnectionSession(connection.Name, "RDP", connection.Host, connection.Id, origin)
        { IsPreparingRdp = true, RdpPreparationMessage = waitingForPreviousTransport ? "Waiting for the previous session to disconnect…" : "Starting a fresh Remote Desktop control…" };
        AttachSession(session, static () => { });
        RecordSessionUseSafely(connection, origin, "Connected RDP session");
        return session;
    }
    private void AttachSession(ConnectionSession session, Action bindTransport)
    {
        try
        {
            bindTransport();
            sessionWorkspace.Add(session);
        }
        catch
        {
            try { protocolSessions.Unbind(session); }
            catch (Exception ex) { DiagnosticLog.Write("Failed protocol session attachment cleanup", ex); }
            try
            {
                if (sessionWorkspace.Sessions.Contains(session)) sessionWorkspace.Remove(session);
            }
            catch (Exception ex) { DiagnosticLog.Write("Failed partial session tab cleanup", ex); }
            throw;
        }
    }
    private void RecordSessionUseSafely(ConnectionNode connection, string sourceWorkspaceIdentity, string activity)
    {
        if (!IsCurrentWorkspace(sourceWorkspaceIdentity)) return;
        try { TrackRecent(connection); }
        catch (Exception ex) { LogAncillaryPersistenceFailure("Connected session recent-use metadata could not be saved", ex); }
        if (!IsCurrentWorkspace(sourceWorkspaceIdentity) || IsSqlWorkspace) return;
        try { Record(activity, connection.Name); }
        catch (Exception ex) { LogAncillaryPersistenceFailure("Connected session activity metadata could not be saved", ex); }
    }
    internal bool IsCurrentWorkspace(string workspaceIdentity) =>
        string.Equals(WorkspaceIdentity, workspaceIdentity, StringComparison.OrdinalIgnoreCase);
    public Task SendTerminalInputAsync(ConnectionSession session, string input) => protocolSessions.SendTerminalInputAsync(session, input);
    private void Open()
    {
        if (Selected is not { IsFolder: false } node) return;
        if (FindActiveSessionForConnection(node.Id) is { } session)
        {
            SelectedTab = session;
            return;
        }
        ConnectionRequested?.Invoke(node);
    }
    private void TrackRecent(ConnectionNode connection)
    {
        if (IsSqlWorkspace)
        {
            sqlRecentIds.Remove(connection.Id); sqlRecentIds.Insert(0, connection.Id);
            if (sqlRecentIds.Count > 20) sqlRecentIds.RemoveAt(sqlRecentIds.Count - 1);
            try { SqlRecentChanged?.Invoke(sqlRecentIds.ToArray()); }
            catch (Exception ex) { LogAncillaryPersistenceFailure("SQL recent connection notification failed", ex); }
            Changed(nameof(RecentlyUsed));
            return;
        }
        recentIds.Remove(connection.Id); recentIds.Insert(0, connection.Id);
        if (recentIds.Count > 20) recentIds.RemoveAt(recentIds.Count - 1);
        try { connectionRepository.SaveRecentIds(recentIds); }
        catch (Exception ex) { LogAncillaryPersistenceFailure("Recent connection metadata could not be saved", ex); }
        Changed(nameof(RecentlyUsed));
    }
    public void RecordBrowserConnectionOpened(ConnectionNode connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (FindById(connection.Id) is null) return;
        TrackRecent(connection);
        if (!IsSqlWorkspace) Record("Opened web connection", connection.Name);
    }
    public ConnectionNode AddLocal(string name, string protocol, string host, int? port = null, string username = "", string hostKeyFingerprint = "", SshConnectionOptions? sshOptions = null, RdpConnectionOptions? rdpOptions = null)
        => AddLocalToFolder(name, protocol, host, Selected is { IsFolder: true } ? Selected.Id : null, port, username, hostKeyFingerprint, sshOptions, rdpOptions);

    public ConnectionNode AddLocalToFolder(string name, string protocol, string host, Guid? destinationFolderId, int? port = null, string username = "", string hostKeyFingerprint = "", SshConnectionOptions? sshOptions = null, RdpConnectionOptions? rdpOptions = null, bool defaultRedirectClipboard = true)
    {
        EnsureWorkspaceWritable();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A name is required.");
        protocol = NormalizeProtocol(protocol);
        if (protocol != "Folder" && string.IsNullOrWhiteSpace(host)) throw new ArgumentException("A host is required.");
        if (port is < 1 or > 65535) throw new ArgumentException("Port must be between 1 and 65535.");
        if (username is null || username.Trim().Length > 256) throw new ArgumentException("Username exceeds the supported length.");
        if (hostKeyFingerprint is null || hostKeyFingerprint.Trim().Length > 128 ||
            (hostKeyFingerprint.Length > 0 && (protocol != "SSH" || !SshHostKeyFingerprint.IsValid(hostKeyFingerprint))) ||
            (sshOptions is not null && !sshOptions.IsValid()) || (rdpOptions is not null && !rdpOptions.IsValid())) throw new ArgumentException("Protocol settings or optional SSH host-key pin are invalid.");
        var node = new ConnectionNode { Name = name.Trim(), Protocol = protocol, Host = host.Trim(), Port = port, Username = username.Trim(), HostKeyFingerprint = hostKeyFingerprint.Trim(), SshOptions = sshOptions ?? new SshConnectionOptions(), InheritSshOptions = protocol == "SSH", RdpOptions = rdpOptions ?? new RdpConnectionOptions(RedirectClipboard: defaultRedirectClipboard), InheritRdpOptions = rdpOptions is null };
        var parent = destinationFolderId.HasValue ? Find(roots, destinationFolderId.Value) : null;
        if (destinationFolderId.HasValue && parent is not { IsFolder: true }) throw new ArgumentException("The destination folder no longer exists.", nameof(destinationFolderId));
        if (parent != null) parent.Children.Add(node); else roots.Add(node);
        try { Persist(); }
        catch
        {
            if (parent != null) parent.Children.Remove(node); else roots.Remove(node);
            throw;
        }
        Record(node.IsFolder ? "Created folder" : "Created connection", node.Name);
        Refilter();
        return node;
    }
    public ConnectionNode BuildConnectionFromTemplate(ConnectionTemplate template, Guid? folderId, string name, string host = "", string username = "", int? port = null, RdpConnectionOptions? rdpOptions = null, SshConnectionOptions? sshOptions = null)
    {
        LocalTemplateRepository.ValidateAll([template]);
        var folder = folderId.HasValue ? Find(roots, folderId.Value) : null;
        if (folderId.HasValue && folder is not { IsFolder: true }) throw new ArgumentException("The destination folder no longer exists.");
        string resolvedHost = template.HostMode == TemplateFieldMode.Fixed ? template.Host : host;
        string resolvedUser = template.UsernameMode switch { TemplateFieldMode.Fixed => template.Username, TemplateFieldMode.Inherit => "", _ => username };
        int? resolvedPort = template.PortMode switch { TemplateFieldMode.Fixed => template.Port, TemplateFieldMode.Inherit => null, _ => port };
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || string.IsNullOrWhiteSpace(resolvedHost) || resolvedHost.Length > 2048)
            throw new ArgumentException("A valid connection name and host are required.");
        if (template.UsernameMode == TemplateFieldMode.PromptRequired && string.IsNullOrWhiteSpace(resolvedUser)) throw new ArgumentException("A username is required.");
        if (template.PortMode == TemplateFieldMode.PromptRequired && !resolvedPort.HasValue) throw new ArgumentException("A port is required.");
        if (resolvedUser.Length > 256 || resolvedPort is < 1 or > 65535) throw new ArgumentException("The username or port is invalid.");
        var sshFolderPath = new List<ConnectionNode>();
        var inheritedSshOptions = folder is not null && FindPath(roots, folder.Id, sshFolderPath)
            ? sshFolderPath.AsEnumerable().Reverse().Select(item => item.DefaultSshOptions).FirstOrDefault(options => options is not null) ?? template.SshOptions
            : template.SshOptions;
        SshConnectionOptions resolvedSshOptions = template.Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase)
            ? template.SshOptionsMode switch
            {
                TemplateFieldMode.Fixed => template.SshOptions,
                TemplateFieldMode.Inherit => inheritedSshOptions,
                TemplateFieldMode.PromptRequired when sshOptions is not null => sshOptions,
                TemplateFieldMode.PromptOptional when sshOptions is not null => sshOptions,
                TemplateFieldMode.PromptOptional => template.SshOptions,
                _ => throw new ArgumentException("SSH settings are required by this template.")
            }
            : new SshConnectionOptions();
        if (!resolvedSshOptions.IsValid()) throw new ArgumentException("SSH settings are invalid.");
        RdpConnectionOptions? inheritedRdpOptions = null;
        if (folder is not null)
        {
            var folderPath = new List<ConnectionNode>();
            if (FindPath(roots, folder.Id, folderPath)) inheritedRdpOptions = folderPath.AsEnumerable().Reverse().Select(node => node.DefaultRdpOptions).FirstOrDefault(options => options is not null);
        }
        inheritedRdpOptions ??= template.RdpOptions;
        static T ResolveRdpField<T>(TemplateFieldMode mode, T fixedValue, T inheritedValue, T promptedValue, bool hasPromptedValue) => mode switch
        {
            TemplateFieldMode.Fixed => fixedValue,
            TemplateFieldMode.Inherit => inheritedValue,
            TemplateFieldMode.PromptRequired when hasPromptedValue => promptedValue,
            TemplateFieldMode.PromptOptional when hasPromptedValue => promptedValue,
            TemplateFieldMode.PromptOptional => fixedValue,
            _ => throw new ArgumentException("RDP settings are required by this template.")
        };
        string domain = ResolveRdpField(template.EffectiveRdpDomainMode, template.RdpOptions.Domain, inheritedRdpOptions.Domain, rdpOptions?.Domain ?? "", rdpOptions is not null);
        int width = ResolveRdpField(template.EffectiveRdpDisplayMode, template.RdpOptions.DesktopWidth, inheritedRdpOptions.DesktopWidth, rdpOptions?.DesktopWidth ?? 0, rdpOptions is not null);
        int height = ResolveRdpField(template.EffectiveRdpDisplayMode, template.RdpOptions.DesktopHeight, inheritedRdpOptions.DesktopHeight, rdpOptions?.DesktopHeight ?? 0, rdpOptions is not null);
        int colorDepth = ResolveRdpField(template.EffectiveRdpColorDepthMode, template.RdpOptions.ColorDepth, inheritedRdpOptions.ColorDepth, rdpOptions?.ColorDepth ?? 32, rdpOptions is not null);
        bool clipboard = ResolveRdpField(template.EffectiveRdpRedirectionMode, template.RdpOptions.RedirectClipboard, inheritedRdpOptions.RedirectClipboard, rdpOptions?.RedirectClipboard ?? false, rdpOptions is not null);
        bool drives = ResolveRdpField(template.EffectiveRdpRedirectionMode, template.RdpOptions.RedirectDrives, inheritedRdpOptions.RedirectDrives, rdpOptions?.RedirectDrives ?? false, rdpOptions is not null);
        bool printers = ResolveRdpField(template.EffectiveRdpRedirectionMode, template.RdpOptions.RedirectPrinters, inheritedRdpOptions.RedirectPrinters, rdpOptions?.RedirectPrinters ?? false, rdpOptions is not null);
        if ((template.EffectiveRdpDomainMode == TemplateFieldMode.PromptRequired && string.IsNullOrWhiteSpace(domain)) ||
            (template.EffectiveRdpDisplayMode == TemplateFieldMode.PromptRequired && width == 0 && height == 0))
            throw new ArgumentException("Required RDP settings were left blank.");
        var inheritDomain = template.EffectiveRdpDomainMode == TemplateFieldMode.Inherit;
        var inheritDisplay = template.EffectiveRdpDisplayMode == TemplateFieldMode.Inherit;
        var inheritColorDepth = template.EffectiveRdpColorDepthMode == TemplateFieldMode.Inherit;
        var inheritRedirection = template.EffectiveRdpRedirectionMode == TemplateFieldMode.Inherit;
        var gatewayOptions = ResolveRdpField(template.EffectiveRdpGatewayMode, template.RdpOptions, inheritedRdpOptions, rdpOptions ?? new RdpConnectionOptions(), rdpOptions is not null);
        var audioOptions = ResolveRdpField(template.EffectiveRdpAudioMode, template.RdpOptions, inheritedRdpOptions, rdpOptions ?? new RdpConnectionOptions(), rdpOptions is not null);
        var securityOptions = ResolveRdpField(template.EffectiveRdpSecurityMode, template.RdpOptions, inheritedRdpOptions, rdpOptions ?? new RdpConnectionOptions(), rdpOptions is not null);
        var displayOptions = ResolveRdpField(template.EffectiveRdpDisplayMode, template.RdpOptions, inheritedRdpOptions, rdpOptions ?? new RdpConnectionOptions(), rdpOptions is not null);
        var resolvedRdpOptions = new RdpConnectionOptions(domain, width, height, colorDepth, clipboard, drives, printers,
            gatewayOptions.GatewayHost, gatewayOptions.GatewayUsage, gatewayOptions.GatewayAuthentication,
            audioOptions.AudioRedirection, audioOptions.RedirectMicrophone,
            securityOptions.EnableNetworkLevelAuthentication, securityOptions.UseMultipleMonitors,
            gatewayOptions.GatewayUsername, gatewayOptions.GatewayDomain, gatewayOptions.UseConnectionCredentials, displayOptions.SmartSizing,
            securityOptions.ServerAuthenticationLevel);
        if (template.EffectiveRdpGatewayMode == TemplateFieldMode.PromptRequired &&
            gatewayOptions.GatewayUsage is RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect &&
            string.IsNullOrWhiteSpace(gatewayOptions.GatewayHost))
            throw new ArgumentException("Required RD Gateway settings were left blank.");
        if (!resolvedRdpOptions.IsValid())
            throw new ArgumentException("RDP settings are invalid.");
        var inheritGateway = template.EffectiveRdpGatewayMode == TemplateFieldMode.Inherit;
        var inheritAudio = template.EffectiveRdpAudioMode == TemplateFieldMode.Inherit;
        var inheritSecurity = template.EffectiveRdpSecurityMode == TemplateFieldMode.Inherit;
        var inheritAllRdp = inheritDomain && inheritDisplay && inheritColorDepth && inheritRedirection && inheritGateway && inheritAudio && inheritSecurity;
        return new ConnectionNode { Name = name.Trim(), Protocol = NormalizeProtocol(template.Protocol), Host = resolvedHost.Trim(), Username = resolvedUser.Trim(), Port = resolvedPort, InheritPort = template.PortMode == TemplateFieldMode.Inherit, InheritUsername = template.UsernameMode == TemplateFieldMode.Inherit, HostKeyFingerprint = template.HostMode == TemplateFieldMode.Fixed ? template.HostKeyFingerprint : "", RdpOptions = resolvedRdpOptions with { Domain = resolvedRdpOptions.Domain.Trim(), GatewayHost = resolvedRdpOptions.GatewayHost.Trim() }, SshOptions = resolvedSshOptions with { TerminalType = resolvedSshOptions.TerminalType.Trim() }, InheritSshOptions = template.SshOptionsMode == TemplateFieldMode.Inherit, InheritRdpOptions = inheritAllRdp, InheritRdpDomain = inheritDomain, InheritRdpDisplay = inheritDisplay, InheritRdpColorDepth = inheritColorDepth, InheritRdpRedirection = inheritRedirection, InheritRdpGateway = inheritGateway, InheritRdpAudioOutput = inheritAudio, InheritRdpMicrophone = inheritAudio, InheritRdpSecurity = inheritSecurity };
    }

    public ConnectionNode CreateFromTemplate(ConnectionTemplate template, Guid? folderId, string name, string host = "", string username = "", int? port = null, RdpConnectionOptions? rdpOptions = null, SshConnectionOptions? sshOptions = null)
    {
        EnsureWorkspaceWritable();
        var folder = folderId.HasValue ? Find(roots, folderId.Value) : null;
        if (folderId.HasValue && folder is not { IsFolder: true }) throw new ArgumentException("The destination folder no longer exists.");
        var node = BuildConnectionFromTemplate(template, folderId, name, host, username, port, rdpOptions, sshOptions);
        if (folder is null) roots.Add(node); else folder.Children.Add(node);
        try { Persist(); }
        catch
        {
            if (folder is null) roots.Remove(node); else folder.Children.Remove(node);
            throw;
        }
        Record("Created connection from template", node.Name); Refilter(); Selected = node;
        return node;
    }
    public void SetFolderDefaults(int? port, string username)
    {
        EnsureWorkspaceWritable();
        if (Selected is not { IsFolder: true } folder) throw new ArgumentException("Select a folder first.");
        if (port is < 1 or > 65535) throw new ArgumentException("Port must be between 1 and 65535.");
        folder.DefaultPort = port; folder.DefaultUsername = username.Trim(); Record("Updated folder defaults", folder.Name); Persist(); Refilter(); Changed(nameof(DetailInfo));
    }
    public void UpdateSelectedFolder(string name, int? port, string username, RdpConnectionOptions? defaultRdpOptions = null, SshConnectionOptions? defaultSshOptions = null, bool clearSshDefaults = false)
    {
        EnsureWorkspaceWritable();
        if (Selected is not { IsFolder: true } folder) throw new ArgumentException("Select a folder first.");
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 256) throw new ArgumentException("A folder name of up to 256 characters is required.");
        if (port is < 1 or > 65535) throw new ArgumentException("Default port must be between 1 and 65535.");
        if (username is null || username.Trim().Length > 256) throw new ArgumentException("Default username exceeds the supported length.");
        if (defaultRdpOptions is not null && !defaultRdpOptions.IsValid())
            throw new ArgumentException("Folder RDP defaults are invalid.");
        if (defaultSshOptions is not null && !defaultSshOptions.IsValid())
            throw new ArgumentException("Folder SSH defaults are invalid.");
        var priorGatewayTargets = Flatten(folder.Children).Where(item => !item.IsFolder)
            .ToDictionary(item => item.Id, GetGatewayCredentialTarget);
        folder.Name = name.Trim(); folder.DefaultPort = port; folder.DefaultUsername = username.Trim(); folder.DefaultRdpOptions = defaultRdpOptions is null ? null : defaultRdpOptions with { Domain = defaultRdpOptions.Domain.Trim(), GatewayHost = defaultRdpOptions.GatewayHost.Trim() }; if (defaultSshOptions is not null) folder.DefaultSshOptions = defaultSshOptions with { TerminalType = defaultSshOptions.TerminalType.Trim() }; else if (clearSshDefaults) folder.DefaultSshOptions = null;
        foreach (var item in Flatten(folder.Children).Where(item => !item.IsFolder))
            if (priorGatewayTargets.TryGetValue(item.Id, out var priorTarget) && priorTarget != GetGatewayCredentialTarget(item))
                transientConnectionCredentials.Remove(WorkspaceIdentity, item.Id);
        Record("Updated folder properties", folder.Name); Persist(); Refilter(); Changed(nameof(DetailName)); Changed(nameof(DetailInfo));
    }
    public void RenameSelected(string name)
    {
        EnsureWorkspaceWritable();
        if (Selected == null || string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Select an item and provide a name.");
        var node = Find(roots, Selected.Id) ?? throw new ArgumentException("The item no longer exists.");
        node.Name = name.Trim(); Record(node.IsFolder ? "Renamed folder" : "Renamed connection", node.Name); Persist(); Refilter(); Changed(nameof(DetailName));
    }
    public void UpdateSelected(string name, string protocol, string host, int? port = null, string username = "", string hostKeyFingerprint = "", RdpConnectionOptions? rdpOptions = null, bool? inheritRdpOptions = null,
        bool? inheritRdpDomain = null, bool? inheritRdpDisplay = null, bool? inheritRdpColorDepth = null, bool? inheritRdpRedirection = null,
        bool? inheritRdpGateway = null, bool? inheritRdpAudio = null, bool? inheritRdpSecurity = null, SshConnectionOptions? sshOptions = null, bool? inheritSshOptions = null,
        bool? inheritRdpAudioOutput = null, bool? inheritRdpMicrophone = null)
    {
        EnsureWorkspaceWritable();
        if (Selected is not { IsFolder: false } node) throw new ArgumentException("Select a connection first.");
        protocol = NormalizeProtocol(protocol);
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 256 || string.IsNullOrWhiteSpace(host) || host.Trim().Length > 2048) throw new ArgumentException("Name and host are required and must fit the supported limits.");
        if (username is null || username.Trim().Length > 256) throw new ArgumentException("Username exceeds the supported length.");
        if (port is < 1 or > 65535) throw new ArgumentException("Port must be between 1 and 65535.");
        if (hostKeyFingerprint is null || hostKeyFingerprint.Trim().Length > 128) throw new ArgumentException("The host key fingerprint is too long.");
        if (rdpOptions is not null && !rdpOptions.IsValid()) throw new ArgumentException("RDP settings are invalid.");
        if (sshOptions is not null && !sshOptions.IsValid()) throw new ArgumentException("SSH connection settings are invalid.");
        var priorGatewayTarget = GetGatewayCredentialTarget(node);
        node.Name = name.Trim(); node.Protocol = protocol; node.Host = host.Trim(); node.Port = port; node.Username = username.Trim(); node.HostKeyFingerprint = hostKeyFingerprint.Trim(); if (rdpOptions is not null) node.RdpOptions = rdpOptions with { Domain = rdpOptions.Domain.Trim(), GatewayHost = rdpOptions.GatewayHost.Trim(), GatewayUsername = rdpOptions.GatewayUsername.Trim(), GatewayDomain = rdpOptions.GatewayDomain.Trim() };
        if (sshOptions is not null) node.SshOptions = sshOptions with { TerminalType = sshOptions.TerminalType.Trim() };
        if (inheritSshOptions.HasValue) node.InheritSshOptions = inheritSshOptions.Value;
        if (inheritRdpOptions.HasValue) { node.InheritRdpDomain = node.InheritRdpDisplay = node.InheritRdpColorDepth = node.InheritRdpRedirection = node.InheritRdpGateway = node.InheritRdpSecurity = inheritRdpOptions.Value; node.InheritRdpAudioOutput = node.InheritRdpMicrophone = inheritRdpOptions.Value; node.InheritRdpAudio = false; }
        if (inheritRdpDomain.HasValue) node.InheritRdpDomain = inheritRdpDomain.Value;
        if (inheritRdpDisplay.HasValue) node.InheritRdpDisplay = inheritRdpDisplay.Value;
        if (inheritRdpColorDepth.HasValue) node.InheritRdpColorDepth = inheritRdpColorDepth.Value;
        if (inheritRdpRedirection.HasValue) node.InheritRdpRedirection = inheritRdpRedirection.Value;
        if (inheritRdpGateway.HasValue) node.InheritRdpGateway = inheritRdpGateway.Value;
        if (inheritRdpAudio.HasValue) { node.InheritRdpAudioOutput = node.InheritRdpMicrophone = inheritRdpAudio.Value; node.InheritRdpAudio = false; }
        if (inheritRdpAudioOutput.HasValue) node.InheritRdpAudioOutput = inheritRdpAudioOutput.Value;
        if (inheritRdpMicrophone.HasValue) node.InheritRdpMicrophone = inheritRdpMicrophone.Value;
        if (inheritRdpSecurity.HasValue) node.InheritRdpSecurity = inheritRdpSecurity.Value;
        node.InheritRdpOptions = node.InheritRdpDomain && node.InheritRdpDisplay && node.InheritRdpColorDepth && node.InheritRdpRedirection && node.InheritRdpGateway && node.InheritRdpAudioOutput && node.InheritRdpMicrophone && node.InheritRdpSecurity;
        if (priorGatewayTarget != GetGatewayCredentialTarget(node)) transientConnectionCredentials.Remove(WorkspaceIdentity, node.Id);
        Record("Edited connection", node.Name); Persist(); Refilter(); Changed(nameof(DetailName)); Changed(nameof(DetailInfo));
    }
    private string GetGatewayCredentialTarget(ConnectionNode node)
        => WindowsCredentialStore.GetGatewayTarget(node, GetEffectiveSettings(node.Id)?.Port,
            GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions);
    private void ToggleFavorite()
    {
        if (Selected is not { IsFolder: false } node) return;
        if (IsSqlWorkspace)
        {
            node.IsFavorite = !node.IsFavorite;
            if (node.IsFavorite) sqlFavoriteIds.Add(node.Id); else sqlFavoriteIds.Remove(node.Id);
            SqlFavoriteChanged?.Invoke(node.Id, node.IsFavorite);
            Changed(nameof(Favorites)); Refilter();
            return;
        }
        EnsureWorkspaceWritable();
        node.IsFavorite = !node.IsFavorite; Persist(); Changed(nameof(Favorites)); Refilter();
    }
    private void Duplicate()
    {
        EnsureWorkspaceWritable();
        if (Selected is not { } node) return;
        var parent = FindParent(roots, node.Id, null)?.Parent;
        ICollection<ConnectionNode> siblings = parent is null ? roots : parent.Children;
        var copy = CloneWithNewIds(node);
        string baseName = node.Name + " copy";
        string candidate = baseName;
        int suffix = 2;
        while (siblings.Any(sibling => string.Equals(sibling.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = $"{baseName} ({suffix++})";
        copy.Name = candidate;
        siblings.Add(copy);
        Record(node.IsFolder ? "Duplicated folder" : "Duplicated connection", copy.Name);
        Persist(); Refilter(); Selected = copy;
    }
    private static IEnumerable<ConnectionNode> Flatten(IEnumerable<ConnectionNode> nodes) { foreach (var n in nodes) { yield return n; foreach (var c in Flatten(n.Children)) yield return c; } }
    private readonly List<(ConnectionNode Node, Guid? Parent)> recycleBin = [];
    public IReadOnlyList<ConnectionNode> RecycledItems => recycleBin.AsEnumerable().Reverse().Select(entry => entry.Node).ToArray();
    public bool MoveSelected(Guid? targetFolderId)
    {
        EnsureWorkspaceWritable();
        if (Selected == null) return false;
        var source = FindParent(roots, Selected.Id, null);
        var target = targetFolderId.HasValue ? Find(roots, targetFolderId.Value) : null;
        if (targetFolderId.HasValue && target is not { IsFolder: true }) return false;
        if (source == null || source.Value.Node.Id == targetFolderId) return false;
        if (source.Value.Node.IsFolder && target != null && Contains(source.Value.Node, target.Id)) return false;
        var priorGatewayTargets = CaptureGatewayCredentialTargets(source.Value.Node);
        IList<ConnectionNode> sourceItems = source.Value.Parent is null ? roots : source.Value.Parent.Children;
        IList<ConnectionNode> destinationItems = target is null ? roots : target.Children;
        int sourceIndex = sourceItems.IndexOf(source.Value.Node);
        if (sourceIndex < 0) return false;
        bool? wasExpanded = target?.IsExpanded;
        if (target is not null) target.IsExpanded = true;
        sourceItems.RemoveAt(sourceIndex);
        destinationItems.Add(source.Value.Node);
        try { Persist(); }
        catch
        {
            destinationItems.Remove(source.Value.Node);
            sourceItems.Insert(sourceIndex, source.Value.Node);
            if (target is not null && wasExpanded.HasValue) target.IsExpanded = wasExpanded.Value;
            Refilter();
            throw;
        }
        ClearChangedTransientGatewayCredentials(source.Value.Node, priorGatewayTargets);
        Record("Moved item", source.Value.Node.Name);
        Refilter();
        return true;
    }
    public bool CanMoveSelectedToDropTarget(Guid? targetId, TreeDropPlacement placement)
    {
        bool writable = IsSqlWorkspace ? IsSqlWorkspaceWritable : storageWritable;
        if (!writable || Selected is null || placement is TreeDropPlacement.None) return false;
        var source = FindParent(roots, Selected.Id, null);
        if (source is null) return false;

        ConnectionNode? target = targetId.HasValue ? Find(roots, targetId.Value) : null;
        if (placement == TreeDropPlacement.AppendRoot)
        {
            if (targetId.HasValue) return false;
        }
        else if (target is null) return false;

        if (placement == TreeDropPlacement.Into && target is not { IsFolder: true }) return false;
        if (placement is TreeDropPlacement.Before or TreeDropPlacement.After && target?.Id == source.Value.Node.Id) return false;

        ConnectionNode? destinationParent = placement switch
        {
            TreeDropPlacement.Into => target,
            TreeDropPlacement.AppendRoot => null,
            TreeDropPlacement.Before or TreeDropPlacement.After => FindParent(roots, target!.Id, null)?.Parent,
            _ => null
        };
        if (source.Value.Node.IsFolder && destinationParent is not null && Contains(source.Value.Node, destinationParent.Id)) return false;

        IList<ConnectionNode> sourceItems = source.Value.Parent is null ? roots : source.Value.Parent.Children;
        IList<ConnectionNode> destinationItems = destinationParent is null ? roots : destinationParent.Children;
        int sourceIndex = sourceItems.IndexOf(source.Value.Node);
        int insertionIndex = placement switch
        {
            TreeDropPlacement.Into => destinationItems.Count,
            TreeDropPlacement.AppendRoot => destinationItems.Count,
            TreeDropPlacement.Before => destinationItems.IndexOf(target!),
            TreeDropPlacement.After => destinationItems.IndexOf(target!) + 1,
            _ => -1
        };
        if (sourceIndex < 0 || insertionIndex < 0) return false;
        if (ReferenceEquals(sourceItems, destinationItems) && sourceIndex < insertionIndex) insertionIndex--;
        return !ReferenceEquals(sourceItems, destinationItems) || sourceIndex != insertionIndex;
    }

    public (ConnectionNode? Parent, int Position)? ResolveMoveDestination(Guid? targetId, TreeDropPlacement placement)
    {
        if (!CanMoveSelectedToDropTarget(targetId, placement) || Selected is null) return null;
        var target = targetId.HasValue ? Find(roots, targetId.Value) : null;
        ConnectionNode? parent = placement switch
        {
            TreeDropPlacement.Into => target,
            TreeDropPlacement.AppendRoot => null,
            TreeDropPlacement.Before or TreeDropPlacement.After => FindParent(roots, target!.Id, null)?.Parent,
            _ => null
        };
        IList<ConnectionNode> items = parent is null ? roots : parent.Children;
        int position = placement switch
        {
            TreeDropPlacement.Into or TreeDropPlacement.AppendRoot => items.Count,
            TreeDropPlacement.Before => items.IndexOf(target!),
            TreeDropPlacement.After => items.IndexOf(target!) + 1,
            _ => -1
        };
        var source = FindParent(roots, Selected!.Id, null);
        if (source is not null && ReferenceEquals(source.Value.Parent, parent))
        {
            IList<ConnectionNode> sourceItems = source.Value.Parent is null ? roots : source.Value.Parent.Children;
            int sourceIndex = sourceItems.IndexOf(source.Value.Node);
            if (sourceIndex >= 0 && sourceIndex < position) position--;
        }
        return position < 0 ? null : (parent, position);
    }

    public bool MoveSelectedToDropTarget(Guid? targetId, TreeDropPlacement placement)
    {
        EnsureWorkspaceWritable();
        if (!CanMoveSelectedToDropTarget(targetId, placement) || Selected is null) return false;
        var source = FindParent(roots, Selected.Id, null);
        if (source is null) return false;
        var priorGatewayTargets = CaptureGatewayCredentialTargets(source.Value.Node);
        var target = targetId.HasValue ? Find(roots, targetId.Value) : null;
        ConnectionNode? destinationParent = placement switch
        {
            TreeDropPlacement.Into => target,
            TreeDropPlacement.AppendRoot => null,
            TreeDropPlacement.Before or TreeDropPlacement.After => FindParent(roots, target!.Id, null)?.Parent,
            _ => null
        };
        IList<ConnectionNode> sourceItems = source.Value.Parent is null ? roots : source.Value.Parent.Children;
        IList<ConnectionNode> destinationItems = destinationParent is null ? roots : destinationParent.Children;
        bool? previousTargetExpansion = target?.IsExpanded;
        int insertionIndex = placement switch
        {
            TreeDropPlacement.Into or TreeDropPlacement.AppendRoot => destinationItems.Count,
            TreeDropPlacement.Before => destinationItems.IndexOf(target!),
            TreeDropPlacement.After => destinationItems.IndexOf(target!) + 1,
            _ => -1
        };
        int sourceIndex = sourceItems.IndexOf(source.Value.Node);
        if (ReferenceEquals(sourceItems, destinationItems) && sourceIndex < insertionIndex) insertionIndex--;
        if (placement == TreeDropPlacement.Into && target is not null) target.IsExpanded = true;
        sourceItems.RemoveAt(sourceIndex);
        destinationItems.Insert(insertionIndex, source.Value.Node);
        try { Persist(); }
        catch
        {
            destinationItems.Remove(source.Value.Node);
            sourceItems.Insert(sourceIndex, source.Value.Node);
            if (target is not null && previousTargetExpansion.HasValue) target.IsExpanded = previousTargetExpansion.Value;
            Refilter();
            throw;
        }
        ClearChangedTransientGatewayCredentials(source.Value.Node, priorGatewayTargets);
        Record("Moved item", source.Value.Node.Name);
        Refilter();
        return true;
    }
    private static bool Contains(ConnectionNode root, Guid id) => root.Id == id || root.Children.Any(c => Contains(c, id));
    private Dictionary<Guid, string> CaptureGatewayCredentialTargets(ConnectionNode subtree) =>
        Flatten([subtree]).Where(node => !node.IsFolder).ToDictionary(node => node.Id, GetGatewayCredentialTarget);
    private void ClearChangedTransientGatewayCredentials(ConnectionNode subtree, IReadOnlyDictionary<Guid, string> previousTargets)
    {
        foreach (var node in Flatten([subtree]).Where(node => !node.IsFolder))
            if (previousTargets.TryGetValue(node.Id, out string? previousTarget) && previousTarget != GetGatewayCredentialTarget(node))
                transientConnectionCredentials.Remove(WorkspaceIdentity, node.Id);
    }
    public bool DeleteSelected()
    {
        EnsureWorkspaceWritable();
        if (Selected == null) return false;
        var found = FindParent(roots, Selected.Id, null);
        if (found == null) return false;
        var (node, parent) = found.Value;
        IList<ConnectionNode> sourceItems = parent is null ? roots : parent.Children;
        int sourceIndex = sourceItems.IndexOf(node);
        if (sourceIndex < 0) return false;
        sourceItems.RemoveAt(sourceIndex);
        recycleBin.Add((node, parent?.Id));
        try { Persist(); }
        catch
        {
            recycleBin.RemoveAt(recycleBin.Count - 1);
            sourceItems.Insert(sourceIndex, node);
            Selected = node;
            Refilter();
            Changed(nameof(RecycledItems));
            throw;
        }
        Record("Deleted to recycle bin", node.Name);
        foreach (var descendant in Flatten([node])) transientConnectionCredentials.Remove(WorkspaceIdentity, descendant.Id);
        Selected = null;
        Refilter();
        Changed(nameof(RecycledItems));
        return true;
    }
    public int DeleteConnectionsToRecycleBin(IReadOnlyList<Guid> connectionIds)
    {
        ArgumentNullException.ThrowIfNull(connectionIds);
        EnsureWorkspaceWritable();
        if (connectionIds.Count is 0 or > SqlConnectionReader.MaximumConnectionCount)
            throw new InvalidOperationException("The duplicate cleanup exceeds the safe item limit.");

        var uniqueIds = new HashSet<Guid>(connectionIds);
        if (uniqueIds.Count != connectionIds.Count || uniqueIds.Contains(Guid.Empty))
            throw new InvalidDataException("Duplicate cleanup contains an invalid or repeated connection identifier.");

        var targets = new List<(ConnectionNode Node, ConnectionNode? Parent, IList<ConnectionNode> Siblings, int Index)>(uniqueIds.Count);
        foreach (Guid id in connectionIds)
        {
            var found = FindParent(roots, id, null);
            if (found is null || found.Value.Node.IsFolder)
                throw new InvalidOperationException("A connection selected for duplicate cleanup is no longer in the current workspace.");
            var (node, parent) = found.Value;
            IList<ConnectionNode> siblings = parent is null ? roots : parent.Children;
            int index = siblings.IndexOf(node);
            if (index < 0) throw new InvalidOperationException("A connection selected for duplicate cleanup is no longer in its original folder.");
            targets.Add((node, parent, siblings, index));
        }

        ConnectionNode? previousSelection = Selected;
        int recycleStart = recycleBin.Count;
        try
        {
            foreach (var target in targets.OrderByDescending(target => target.Index))
            {
                if (!target.Siblings.Remove(target.Node))
                    throw new InvalidOperationException("A connection changed while duplicate cleanup was preparing to save.");
                recycleBin.Add((target.Node, target.Parent?.Id));
            }
            Persist();
        }
        catch
        {
            recycleBin.RemoveRange(recycleStart, recycleBin.Count - recycleStart);
            foreach (var target in targets.OrderBy(target => target.Index))
                if (!target.Siblings.Contains(target.Node))
                    target.Siblings.Insert(Math.Min(target.Index, target.Siblings.Count), target.Node);
            Selected = previousSelection;
            Refilter();
            Changed(nameof(RecycledItems));
            throw;
        }

        foreach (var target in targets)
            transientConnectionCredentials.Remove(WorkspaceIdentity, target.Node.Id);
        Selected = previousSelection is not null && uniqueIds.Contains(previousSelection.Id) ? null : previousSelection;
        Record("Deleted duplicate connections", $"{targets.Count} connections");
        Refilter();
        Changed(nameof(RecycledItems));
        return targets.Count;
    }
    public bool RestoreLast()
    {
        EnsureWorkspaceWritable();
        return recycleBin.Count > 0 && RestoreItem(recycleBin[^1].Node.Id);
    }
    public bool RestoreItem(Guid nodeId)
    {
        EnsureWorkspaceWritable();
        int index = recycleBin.FindLastIndex(entry => entry.Node.Id == nodeId);
        if (index < 0) return false;
        var (node, parentId) = recycleBin[index];
        var parent = parentId.HasValue ? Find(roots, parentId.Value) : null;
        if (parentId.HasValue && parent == null) return false;
        recycleBin.RemoveAt(index);
        IList<ConnectionNode> destinationItems = parent is null ? roots : parent.Children;
        destinationItems.Add(node);
        try { Persist(); }
        catch
        {
            destinationItems.Remove(node);
            recycleBin.Insert(index, (node, parentId));
            Refilter();
            Changed(nameof(RecycledItems));
            throw;
        }
        Record("Restored item", node.Name);
        Refilter();
        Changed(nameof(RecycledItems));
        return true;
    }
    private void Record(string action, string item)
    {
        Activity.Insert(0, new ActivityEntry(DateTimeOffset.Now, action, item));
        while (Activity.Count > 500) Activity.RemoveAt(Activity.Count - 1);
        try { connectionRepository.SaveActivity(Activity); }
        catch (Exception ex) { LogAncillaryPersistenceFailure("Workspace activity could not be saved", ex); }
    }
    private static void LogAncillaryPersistenceFailure(string operation, Exception exception)
    {
        try { DiagnosticLog.Write(operation, exception); }
        catch { /* Activity and recent-use metadata are ancillary to the primary operation. */ }
    }
    public void Export(string path) => File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(roots, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    public void Import(string path, Guid? folderId = null)
    {
        EnsureWorkspaceWritable();
        var imported = Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase)
            ? MRemoteNgXmlCodec.Import(path).ToList()
            : System.Text.Json.JsonSerializer.Deserialize<List<ConnectionNode>>(File.ReadAllText(path)) ?? throw new ArgumentException("The file does not contain a connection list.");
        if (imported.Count > 10000) throw new ArgumentException("Import exceeds safe item limits.");
        if (!ValidateStore(imported)) throw new ArgumentException("The import contains invalid items, duplicate identifiers, or excessive folder nesting.");
        var destination = folderId.HasValue ? Find(roots, folderId.Value) : null;
        if (folderId.HasValue && destination is not { IsFolder: true }) throw new ArgumentException("The destination folder no longer exists.");
        var copies = imported.Select(CloneWithNewIds).ToArray();
        var target = destination is null ? roots : null;
        if (target is not null) target.AddRange(copies);
        else foreach (var copy in copies) destination!.Children.Add(copy);
        if (!ValidateStore(roots))
        {
            if (target is not null) foreach (var copy in copies) target.Remove(copy);
            else foreach (var copy in copies) destination!.Children.Remove(copy);
            throw new ArgumentException("The imported connections exceed safe hierarchy or item limits in this folder.");
        }
        try { Persist(); }
        catch
        {
            if (target is not null) foreach (var copy in copies) target.Remove(copy);
            else foreach (var copy in copies) destination!.Children.Remove(copy);
            throw;
        }
        Record("Imported connection data", $"{imported.Count} top-level items"); Refilter();
    }
    private static bool ValidateStore(List<ConnectionNode> nodes) => LocalConnectionRepository.Validate(nodes);
    internal static void ValidateStoreForRestore(string json) => LocalConnectionRepository.ValidateForRestore(json);
    private static ConnectionNode CloneWithNewIds(ConnectionNode node) => new()
    {
        Name = node.Name,
        Protocol = NormalizeProtocol(node.Protocol),
        Host = node.Host,
        Port = node.Port,
        DefaultPort = node.DefaultPort,
        Username = node.Username,
        HostKeyFingerprint = node.HostKeyFingerprint,
        DefaultUsername = node.DefaultUsername,
        DefaultRdpOptions = node.DefaultRdpOptions is null ? null : node.DefaultRdpOptions with { },
        DefaultSshOptions = node.DefaultSshOptions is null ? null : node.DefaultSshOptions with { },
        InheritPort = node.InheritPort,
        InheritUsername = node.InheritUsername,
        InheritSshOptions = node.InheritSshOptions,
        InheritRdpOptions = node.InheritRdpOptions,
        InheritRdpDomain = node.InheritRdpDomain,
        InheritRdpDisplay = node.InheritRdpDisplay,
        InheritRdpColorDepth = node.InheritRdpColorDepth,
        InheritRdpRedirection = node.InheritRdpRedirection,
        InheritRdpGateway = node.InheritRdpGateway,
        InheritRdpAudio = node.InheritRdpAudio,
        InheritRdpAudioOutput = node.InheritRdpAudioOutput,
        InheritRdpMicrophone = node.InheritRdpMicrophone,
        InheritRdpSecurity = node.InheritRdpSecurity,
        IsFavorite = node.IsFavorite,
        Notes = node.Notes,
        RdpOptions = node.RdpOptions with { },
        SshOptions = node.SshOptions with { },
        Children = new(node.Children.Select(CloneWithNewIds))
    };
    private static string NormalizeProtocol(string protocol) => LocalConnectionRepository.NormalizeProtocol(protocol);
    private void Persist()
    {
        if (IsSqlWorkspace) return;
        if (!storageWritable) throw new IOException("The connection store is read-only because its original file could not be preserved safely.");
        connectionRepository.Save(roots, recycleBin);
    }
    private void EnsureWorkspaceWritable()
    {
        if (IsSqlWorkspace)
            throw new IOException(IsSqlWorkspaceWritable ? "Use the SQL workspace writer to save this change." : "The connected SQL workspace is read-only until its WayPoint write safeguards are installed.");
        if (!storageWritable)
            throw new IOException("The connection store is read-only because its original file could not be preserved safely.");
    }
    private static (ConnectionNode Node, ConnectionNode? Parent)? FindParent(IEnumerable<ConnectionNode> nodes, Guid id, ConnectionNode? parent)
    {
        foreach (var node in nodes) { if (node.Id == id) return (node, parent); var result = FindParent(node.Children, id, node); if (result != null) return result; }
        return null;
    }
    public ConnectionNode? FindById(Guid id) => Find(roots, id);
    private static ConnectionNode? Find(IEnumerable<ConnectionNode> nodes, Guid id)
    {
        foreach (var node in nodes) { if (node.Id == id) return node; var child = Find(node.Children, id); if (child != null) return child; }
        return null;
    }
    private void Refilter(bool countMayHaveChanged = true)
    {
        string query = search.Trim();
        bool asyncSearchAvailable = searchTestHooks is not null ||
            searchDispatcher is not null && !searchDispatcher.HasShutdownStarted && !searchDispatcher.HasShutdownFinished;
        if (query.Length == 0 || !asyncSearchAvailable)
        {
            CancelPendingSearch();
            var source = TreeMode switch { "Favorites" => Favorites, "Recent" => RecentlyUsed, _ => roots };
            // Clearing search should restore the original live node references
            // directly. Building a detached full-tree snapshot here would add
            // an O(n) allocation and traversal on the UI thread for no filtering.
            IReadOnlyList<ConnectionNode> result = query.Length == 0
                ? source.ToArray()
                : ConnectionTreeProjection.Search(source, query);
            filteredProjectionFolders = [];
            FilteredRoots = result;
            Changed(nameof(FilteredRoots));
            if (countMayHaveChanged) Changed(nameof(ConnectionCount));
            return;
        }

        ScheduleSearch(query);
        if (countMayHaveChanged) Changed(nameof(ConnectionCount));
    }

    private void ScheduleSearch(string query)
    {
        long requestVersion = Interlocked.Increment(ref searchRequestVersion);
        var cancellation = new SearchCancellation();
        var previous = Interlocked.Exchange(ref pendingSearchCancellation, cancellation);
        previous?.Cancel();
        Guid[] recentSnapshot = (IsSqlWorkspace ? sqlRecentIds : recentIds).ToArray();
        Guid? selectedId = Selected?.Id;
        // The headless test path has no WPF dispatcher to marshal back to after
        // its injected delay. Capture there on the caller thread; production
        // captures after the debounce by invoking the UI dispatcher.
        ConnectionTreeProjection.SearchInput? callerInput =
            searchDispatcher is null ? ConnectionTreeProjection.CaptureSearchInput(roots) : null;
        _ = RunSearchAsync(query, TreeMode, recentSnapshot, selectedId, requestVersion, cancellation, callerInput, searchDispatcher, searchTestHooks);
    }

    private async Task RunSearchAsync(
        string query,
        string mode,
        IReadOnlyList<Guid> recentSnapshot,
        Guid? selectedId,
        long requestVersion,
        SearchCancellation cancellation,
        ConnectionTreeProjection.SearchInput? callerInput,
        Dispatcher? dispatcher,
        ConnectionTreeSearchTestHooks? testHooks)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            if (testHooks is null)
                await Task.Delay(SearchDebounce, token).ConfigureAwait(false);
            else
                await testHooks.DelayAsync(SearchDebounce, token).ConfigureAwait(false);

            ConnectionTreeProjection.SearchInput? searchInput = callerInput;
            if (searchInput is null && dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                searchInput = await dispatcher.InvokeAsync(
                    () => ConnectionTreeProjection.CaptureSearchInput(roots),
                    DispatcherPriority.DataBind,
                    token).Task.ConfigureAwait(false);
            }
            if (searchInput is null) return;
            IReadOnlyList<ConnectionTreeProjection.SearchNodeSnapshot> snapshot = searchInput.Snapshot;

            var result = await Task.Run(
                () => ConnectionTreeProjection.Search(snapshot, query, mode, recentSnapshot, selectedId, token), token)
                .ConfigureAwait(false);

            if (!IsCurrentSearch(requestVersion, token)) return;
            Action publish = () =>
            {
                if (!IsCurrentSearch(requestVersion, token)) return;
                var boundResult = ConnectionTreeProjection.BindToLiveNodes(result, searchInput.LiveNodes);
                Guid? currentSelection = Selected?.Id;
                if (selectedId is Guid oldId && oldId != currentSelection && boundResult.ProjectedFolders.TryGetValue(oldId, out var oldProjection))
                    oldProjection.IsSelected = false;
                if (currentSelection is Guid currentId && boundResult.ProjectedFolders.TryGetValue(currentId, out var selectedProjection))
                    selectedProjection.IsSelected = true;
                filteredProjectionFolders = boundResult.ProjectedFolders;
                FilteredRoots = boundResult.Roots;
                Changed(nameof(FilteredRoots));
            };
            if (testHooks is not null)
            {
                await testHooks.PublishAsync(query, publish, token).ConfigureAwait(false);
            }
            else if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                await dispatcher.InvokeAsync(publish, DispatcherPriority.DataBind, token).Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) when (!IsCurrentSearch(requestVersion, token)) { }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            if (IsCurrentSearch(requestVersion, token)) DiagnosticLog.Write("Connection tree filtering failed", ex);
        }
        finally
        {
            Interlocked.CompareExchange(ref pendingSearchCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private bool IsCurrentSearch(long requestVersion, CancellationToken token)
        => !token.IsCancellationRequested && requestVersion == Volatile.Read(ref searchRequestVersion);

    private void CancelPendingSearch()
    {
        Interlocked.Increment(ref searchRequestVersion);
        Interlocked.Exchange(ref pendingSearchCancellation, null)?.Cancel();
    }

    private sealed class SearchCancellation : IDisposable
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource source = new();
        private bool disposed;

        public CancellationToken Token => source.Token;

        public void Cancel()
        {
            lock (gate)
            {
                if (!disposed) source.Cancel();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                source.Dispose();
            }
        }
    }

    private static bool IsUnmodifiedLegacyDemoWorkspace(List<ConnectionNode> nodes)
    {
        if (nodes.Count == 0) return false;

        static string CanonicalProfileJson(IEnumerable<ConnectionNode> roots)
        {
            string json = System.Text.Json.JsonSerializer.Serialize(roots.Select(LocalConnectionProfileDto.FromNode));
            int id = 0;
            return System.Text.RegularExpressions.Regex.Replace(json, "\"Id\":\"[0-9A-Fa-f-]{36}\"", _ =>
                $"\"Id\":\"{new Guid(id++, 0, 0, new byte[8]):D}\"");
        }

        return string.Equals(CanonicalProfileJson(nodes), CanonicalProfileJson(CreateLegacyDemoData()), StringComparison.Ordinal);
    }

    private static List<ConnectionNode> CreateData() => [];

    private static List<ConnectionNode> CreateLegacyDemoData() =>
    [
        Folder("Production", Folder("Windows servers", Node("Application Server 01", "RDP", "app-01.example.test"), Node("Database Server 01", "RDP", "db-01.example.test")), Folder("Linux servers", Node("Gateway 01", "SSH", "gateway-01.example.test"), Node("Worker 01", "SSH", "worker-01.example.test"))),
        Folder("Staging", Node("Staging Desktop", "RDP", "desktop-stage.example.test"), Node("Web Console", "HTTPS", "console-stage.example.test")),
        Folder("Infrastructure", Node("Network Management", "HTTPS", "network.example.test"), Node("Backup Server", "SSH", "backup.example.test"))
    ];
    private static ConnectionNode Folder(string name, params ConnectionNode[] children) => new() { Name = name, Protocol = "Folder", Children = new(children) };
    private static ConnectionNode Node(string name, string protocol, string host) => new() { Name = name, Protocol = protocol, Host = host };
    private static int CountConnections(IEnumerable<ConnectionNode> nodes) => nodes.Sum(n => n.IsFolder ? CountConnections(n.Children) : 1);
}
