using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WayPoint.App;

/// <summary>Owns protected local connection persistence and its structural validation boundary.</summary>
internal sealed class LocalConnectionRepository(string dataPath)
{
    private sealed record RecycleEntry(LocalConnectionProfileDto Node, Guid? ParentId);
    private sealed record TreeViewState(Guid[]? ExpandedFolders, Guid? SelectedId);
    private sealed record SaveJournal(int Version, bool HadConnections, bool HadRecycleBin, bool Committed);
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint VolumeSerialNumber;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    private static class NativeMethods
    {
        private const uint ShareRead = 0x00000001;
        private const uint ShareWrite = 0x00000002;
        private const uint ShareDelete = 0x00000004;
        private const uint FileReadAttributes = 0x00000080;
        private const uint OpenExisting = 3;
        private const uint BackupSemantics = 0x02000000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

        internal static string GetDirectoryIdentity(string directory)
        {
            using SafeFileHandle handle = CreateFile(directory, FileReadAttributes, ShareRead | ShareWrite | ShareDelete,
                IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("The workspace directory identity could not be opened.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!GetFileInformationByHandle(handle, out var information))
                throw new IOException("The workspace directory identity could not be read.", new Win32Exception(Marshal.GetLastWin32Error()));
            ulong fileIndex = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
            return $"{information.VolumeSerialNumber:X8}:{fileIndex:X16}";
        }
    }

    private sealed class WorkspaceLockState(FileStream stream)
    {
        public FileStream Stream { get; } = stream;
        public int LeaseCount { get; set; } = 1;
    }

    [ThreadStatic]
    private static Dictionary<string, WorkspaceLockState>? heldWorkspaceLocks;

    private byte[]? expectedConnectionsFingerprint;
    private byte[]? expectedRecycleFingerprint;
    private byte[]? expectedRecentFingerprint;
    private Guid[]? expectedRecentIds;
    private byte[]? expectedActivityFingerprint;
    private ActivityEntry[]? expectedActivity;

    public void RecoverPendingSave()
    {
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        expectedConnectionsFingerprint = Fingerprint(dataPath);
        expectedRecycleFingerprint = Fingerprint(dataPath + ".recycle.json");
    }

    public void EstablishBaselineAfterRecovery()
    {
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        expectedConnectionsFingerprint = Fingerprint(dataPath);
        expectedRecycleFingerprint = Fingerprint(dataPath + ".recycle.json");
    }

    public List<ConnectionNode> Load(string? path = null)
    {
        string source = path ?? dataPath;
        using var workspaceLock = path is null ? AcquireWorkspaceLock() : null;
        if (path is null) RecoverInterruptedSave(dataPath);
        var profiles = JsonSerializer.Deserialize<List<LocalConnectionProfileDto>>(ProtectedStoreFile.Read(source))
            ?? throw new InvalidDataException("The connection store must contain a JSON list.");
        var nodes = profiles.Select(profile => profile?.ToNode() ?? throw new InvalidDataException("The connection store contains an empty profile entry.")).ToList();
        if (nodes.Count > 10000 || !Validate(nodes))
            throw new InvalidDataException("The connection store failed structural validation.");
        foreach (var node in nodes) NormalizeStoredProtocols(node);
        if (path is null) expectedConnectionsFingerprint = Fingerprint(dataPath);
        return nodes;
    }

    public List<(ConnectionNode Node, Guid? ParentId)> LoadRecycleBin()
    {
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        string path = dataPath + ".recycle.json";
        var entries = JsonSerializer.Deserialize<List<RecycleEntry>>(ProtectedStoreFile.Read(path)) ?? [];
        if (!ProtectedStoreFile.IsProtected(path)) ProtectedStoreFile.Migrate(path, preserveBackup: false);
        expectedRecycleFingerprint = Fingerprint(path);
        return entries.Select(entry => (entry.Node?.ToNode() ?? throw new InvalidDataException("The recycle bin contains an empty profile entry."), entry.ParentId)).ToList();
    }

    public List<Guid> LoadRecentIds()
    {
        string path = dataPath + ".recent.json";
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        var ids = ReadProtectedList<Guid>(path);
        expectedRecentIds = ids.ToArray();
        expectedRecentFingerprint = Fingerprint(path);
        return ids;
    }

    public List<ActivityEntry> LoadActivity()
    {
        string path = dataPath + ".activity.json";
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        var activity = ReadProtectedList<ActivityEntry>(path);
        expectedActivity = activity.ToArray();
        expectedActivityFingerprint = Fingerprint(path);
        return activity;
    }

    public void SaveRecentIds(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var requested = ids.ToList();
        string path = dataPath + ".recent.json";
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        var current = ReadProtectedList<Guid>(path);
        var currentFingerprint = Fingerprint(path);
        bool mergeStaleSnapshot = expectedRecentIds is not null && !FingerprintsEqual(expectedRecentFingerprint, currentFingerprint);
        var toSave = mergeStaleSnapshot ? MergeRecentIds(expectedRecentIds!, requested, current) : requested;
        SaveProtected(path, JsonSerializer.Serialize(toSave), atomic: true);
        if (!mergeStaleSnapshot)
        {
            expectedRecentIds = toSave.ToArray();
            expectedRecentFingerprint = Fingerprint(path);
        }
    }

    public void SaveActivity(IEnumerable<ActivityEntry> activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        var requested = activity.ToList();
        string path = dataPath + ".activity.json";
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        var current = ReadProtectedList<ActivityEntry>(path);
        var currentFingerprint = Fingerprint(path);
        bool mergeStaleSnapshot = expectedActivity is not null && !FingerprintsEqual(expectedActivityFingerprint, currentFingerprint);
        var toSave = mergeStaleSnapshot ? MergeActivity(expectedActivity!, requested, current) : requested;
        SaveProtected(path, JsonSerializer.Serialize(toSave), atomic: true);
        if (!mergeStaleSnapshot)
        {
            expectedActivity = toSave.ToArray();
            expectedActivityFingerprint = Fingerprint(path);
        }
    }

    public (Guid[]? ExpandedFolders, Guid? SelectedId)? LoadViewState()
    {
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        string path = dataPath + ".view.json";
        if (!File.Exists(path)) return null;
        var state = JsonSerializer.Deserialize<TreeViewState>(ProtectedStoreFile.Read(path));
        if (!ProtectedStoreFile.IsProtected(path)) ProtectedStoreFile.Migrate(path);
        return (state?.ExpandedFolders, state?.SelectedId);
    }

    public void SaveViewState(IEnumerable<Guid> expandedFolderIds, Guid? selectedId)
    {
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        string path = dataPath + ".view.json";
        SaveProtected(path, JsonSerializer.Serialize(new TreeViewState(expandedFolderIds.ToArray(), selectedId)), atomic: true);
    }

    public void Save(IReadOnlyList<ConnectionNode> roots, IEnumerable<(ConnectionNode Node, Guid? Parent)> recycleBin)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(recycleBin);
        using var workspaceLock = AcquireWorkspaceLock();
        RecoverInterruptedSave(dataPath);
        if (!FingerprintsEqual(expectedConnectionsFingerprint, Fingerprint(dataPath)) ||
            !FingerprintsEqual(expectedRecycleFingerprint, Fingerprint(dataPath + ".recycle.json")))
            throw new IOException("This local workspace changed in another WayPoint process. Reload it before saving to avoid overwriting newer changes.");
        if (roots.Count > 10000 || !Validate(roots))
            throw new InvalidDataException("The connection changes failed store validation and were not saved.");

        Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
        string recyclePath = dataPath + ".recycle.json";
        string connectionsTemp = dataPath + ".tmp";
        string recycleTemp = recyclePath + ".tmp";
        string connectionsRollback = dataPath + ".txn-rollback";
        string recycleRollback = recyclePath + ".txn-rollback";
        bool hadConnections = File.Exists(dataPath);
        bool hadRecycleBin = File.Exists(recyclePath);
        string journalPath = dataPath + ".txn";
        string journalTemp = journalPath + ".tmp";
        try
        {
            ProtectedStoreFile.Write(connectionsTemp, JsonSerializer.Serialize(roots.Select(LocalConnectionProfileDto.FromNode)));
            ProtectedStoreFile.Write(recycleTemp, JsonSerializer.Serialize(recycleBin.Select(
                entry => new RecycleEntry(LocalConnectionProfileDto.FromNode(entry.Node), entry.Parent))));
            if (hadConnections)
            {
                File.Copy(dataPath, connectionsRollback, true);
                File.Copy(dataPath, dataPath + ".bak", true);
            }
            if (hadRecycleBin) File.Copy(recyclePath, recycleRollback, true);

            var journal = new SaveJournal(Version: 1, HadConnections: hadConnections, HadRecycleBin: hadRecycleBin, Committed: false);
            ProtectedStoreFile.Write(journalTemp, JsonSerializer.Serialize(journal));
            AtomicFile.Replace(journalTemp, journalPath);
            try
            {
                AtomicFile.Replace(connectionsTemp, dataPath);
                AtomicFile.Replace(recycleTemp, recyclePath);

                journal = journal with { Committed = true };
                ProtectedStoreFile.Write(journalTemp, JsonSerializer.Serialize(journal));
                AtomicFile.Replace(journalTemp, journalPath);
            }
            catch (Exception saveError)
            {
                try
                {
                    RestoreCommittedFile(dataPath, connectionsRollback, hadConnections);
                    RestoreCommittedFile(recyclePath, recycleRollback, hadRecycleBin);
                    TryDelete(journalPath);
                    if (File.Exists(journalPath))
                        throw new IOException("The save rollback completed, but its recovery journal could not be removed.");
                }
                catch (Exception rollbackError)
                {
                    throw new IOException("The connection save failed and its previous files could not be fully restored. Recovery copies were retained.",
                        new AggregateException(saveError, rollbackError));
                }
                throw;
            }
            TryDelete(journalPath);
            expectedConnectionsFingerprint = Fingerprint(dataPath);
            expectedRecycleFingerprint = Fingerprint(recyclePath);
        }
        finally
        {
            TryDelete(connectionsTemp);
            TryDelete(recycleTemp);
            TryDelete(journalTemp);
            if (!File.Exists(journalPath))
            {
                TryDelete(connectionsRollback);
                TryDelete(recycleRollback);
            }
        }
    }

    private IDisposable AcquireWorkspaceLock() => AcquireWorkspaceLock(dataPath);

    internal static IDisposable AcquireWorkspaceLock(string workspacePath)
    {
        string fullPath = Path.GetFullPath(workspacePath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new IOException("The workspace directory could not be resolved.");
        string lockPath = Path.Combine(directory, ".waypoint-workspace.lock");
        Directory.CreateDirectory(directory);
        string reentrancyKey = NativeMethods.GetDirectoryIdentity(directory);
        heldWorkspaceLocks ??= new Dictionary<string, WorkspaceLockState>(StringComparer.Ordinal);
        if (heldWorkspaceLocks.TryGetValue(reentrancyKey, out var existing))
        {
            existing.LeaseCount++;
            return new WorkspaceLockLease(reentrancyKey, existing);
        }

        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 10d);
        while (true)
        {
            try
            {
                // An exclusive handle to a file in the workspace directory is
                // shared across Windows logon sessions and resolves through
                // directory junctions, symlinks and path aliases. Unlike a
                // Global named mutex, it needs no cross-session ACL setup.
                var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                var state = new WorkspaceLockState(stream);
                heldWorkspaceLocks.Add(reentrancyKey, state);
                return new WorkspaceLockLease(reentrancyKey, state);
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                if (Stopwatch.GetTimestamp() >= deadline)
                    throw new IOException("Another WayPoint process is saving or recovering this local workspace. Try again shortly.", ex);
                Thread.Sleep(50);
            }
        }
    }

    private static bool IsSharingViolation(IOException exception)
    {
        int win32Error = exception.HResult & 0xFFFF;
        return win32Error is 32 or 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
    }

    private sealed class WorkspaceLockLease(string key, WorkspaceLockState state) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (heldWorkspaceLocks is null || !heldWorkspaceLocks.TryGetValue(key, out var current) || !ReferenceEquals(current, state))
            {
                state.Stream.Dispose();
                return;
            }
            if (--current.LeaseCount == 0)
            {
                heldWorkspaceLocks.Remove(key);
                current.Stream.Dispose();
            }
        }
    }

    private static byte[]? Fingerprint(string path) => File.Exists(path) ? SHA256.HashData(File.ReadAllBytes(path)) : null;
    private static bool FingerprintsEqual(byte[]? expected, byte[]? actual) =>
        expected is null ? actual is null : actual is not null && CryptographicOperations.FixedTimeEquals(expected, actual);

    private static void RecoverInterruptedSave(string connectionPath)
    {
        WorkspaceBackupService.RecoverInterruptedRestore(Path.GetDirectoryName(Path.GetFullPath(connectionPath))!);
        string recyclePath = connectionPath + ".recycle.json";
        string journalPath = connectionPath + ".txn";
        string connectionsRollback = connectionPath + ".txn-rollback";
        string recycleRollback = recyclePath + ".txn-rollback";
        if (!File.Exists(journalPath))
        {
            // A process may have stopped while staging files or after removing a
            // completed journal. No store replacement starts before the journal
            // is installed, so these files are safe to discard in this state.
            TryDelete(connectionPath + ".tmp");
            TryDelete(recyclePath + ".tmp");
            TryDelete(journalPath + ".tmp");
            TryDelete(connectionsRollback);
            TryDelete(recycleRollback);
            return;
        }

        SaveJournal journal;
        try
        {
            using var document = JsonDocument.Parse(ProtectedStoreFile.Read(journalPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty(nameof(SaveJournal.Version), out var version) || !version.TryGetInt32(out int versionValue) || versionValue != 1 ||
                !root.TryGetProperty(nameof(SaveJournal.HadConnections), out var hadConnections) || hadConnections.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !root.TryGetProperty(nameof(SaveJournal.HadRecycleBin), out var hadRecycleBin) || hadRecycleBin.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !root.TryGetProperty(nameof(SaveJournal.Committed), out var committed) || committed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("The local-store recovery journal is missing required fields or uses an unsupported version.");
            journal = new SaveJournal(versionValue, hadConnections.GetBoolean(), hadRecycleBin.GetBoolean(), committed.GetBoolean());
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or System.Security.Cryptography.CryptographicException or FormatException)
        {
            throw new IOException("The local-store recovery journal could not be validated. The connection files were left untouched.", ex);
        }

        if (!journal.Committed)
        {
            try
            {
                RestoreCommittedFile(connectionPath, connectionsRollback, journal.HadConnections);
                RestoreCommittedFile(recyclePath, recycleRollback, journal.HadRecycleBin);
            }
            catch (Exception ex)
            {
                throw new IOException("An interrupted local-store save could not be fully rolled back. Its journal and recovery copies were retained.", ex);
            }
        }

        TryDelete(journalPath);
        if (File.Exists(journalPath)) return; // Keep rollback copies for the next recovery attempt.
        TryDelete(connectionPath + ".tmp");
        TryDelete(recyclePath + ".tmp");
        TryDelete(journalPath + ".tmp");
        TryDelete(connectionsRollback);
        TryDelete(recycleRollback);
    }

    private static void RestoreCommittedFile(string targetPath, string rollbackPath, bool hadOriginal)
    {
        if (hadOriginal)
        {
            if (!File.Exists(rollbackPath)) throw new IOException("A required local-store recovery copy is missing.");
            string restoreTemp = rollbackPath + ".restore.tmp";
            try
            {
                File.Copy(rollbackPath, restoreTemp, true);
                AtomicFile.Replace(restoreTemp, targetPath);
            }
            finally { TryDelete(restoreTemp); }
        }
        else if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static List<T> ReadProtectedList<T>(string path)
    {
        if (!File.Exists(path)) return [];
        var values = JsonSerializer.Deserialize<List<T>>(ProtectedStoreFile.Read(path)) ?? [];
        if (!ProtectedStoreFile.IsProtected(path)) ProtectedStoreFile.Migrate(path, preserveBackup: false);
        return values;
    }

    private static List<Guid> MergeRecentIds(IReadOnlyList<Guid> baseline, IReadOnlyList<Guid> requested, IReadOnlyList<Guid> current)
    {
        if (requested.Count == 0) return [];

        Guid requestedHead = requested[0];
        var baselineTail = baseline.Where(id => id != requestedHead).Take(requested.Count - 1).ToArray();
        bool isRecentUse = requested.Count <= 20 && requested.Skip(1).SequenceEqual(baselineTail);
        var explicitlyRemoved = baseline.Where(id => !requested.Contains(id)).ToHashSet();

        if (isRecentUse)
        {
            // TrackRecent moves exactly one connection to the front. Retain
            // additions made by another process, then apply the normal 20 item cap.
            return new[] { requestedHead }
                .Concat(current.Where(id => id != requestedHead && !explicitlyRemoved.Contains(id)))
                .Distinct()
                .Take(20)
                .ToList();
        }

        if (IsSubsequence(requested, baseline))
        {
            // A stale subset expresses intentional removals. Remove only the
            // IDs present in the caller's baseline; preserve newer additions.
            return current.Where(id => !explicitlyRemoved.Contains(id)).Distinct().Take(20).ToList();
        }

        // For a general replacement, honor the caller's ordering and removals
        // while preserving items that appeared in storage after its snapshot.
        var requestedSet = requested.ToHashSet();
        var baselineSet = baseline.ToHashSet();
        var externalByNextAnchor = new Dictionary<Guid, List<Guid>>();
        var trailingExternal = new List<Guid>();
        for (int index = 0; index < current.Count; index++)
        {
            Guid id = current[index];
            if (baselineSet.Contains(id) || requestedSet.Contains(id)) continue;
            Guid? nextAnchor = current.Skip(index + 1).FirstOrDefault(candidate => baselineSet.Contains(candidate) && requestedSet.Contains(candidate));
            if (nextAnchor.HasValue && nextAnchor.Value != Guid.Empty)
            {
                if (!externalByNextAnchor.TryGetValue(nextAnchor.Value, out var bucket))
                    externalByNextAnchor[nextAnchor.Value] = bucket = [];
                bucket.Add(id);
            }
            else trailingExternal.Add(id);
        }

        var merged = new List<Guid>();
        foreach (var id in requested)
        {
            if (baselineSet.Contains(id) && externalByNextAnchor.TryGetValue(id, out var beforeAnchor))
                merged.AddRange(beforeAnchor);
            merged.Add(id);
        }
        merged.AddRange(trailingExternal);
        return merged.Distinct().Take(Math.Max(20, requested.Count)).ToList();
    }

    private static bool IsSubsequence<T>(IReadOnlyList<T> candidate, IReadOnlyList<T> source)
    {
        int candidateIndex = 0;
        var comparer = EqualityComparer<T>.Default;
        foreach (var item in source)
            if (candidateIndex < candidate.Count && comparer.Equals(candidate[candidateIndex], item)) candidateIndex++;
        return candidateIndex == candidate.Count;
    }

    private static List<ActivityEntry> MergeActivity(IReadOnlyList<ActivityEntry> baseline,
        IReadOnlyList<ActivityEntry> requested, IReadOnlyList<ActivityEntry> current)
    {
        if (requested.Count == 0) return [];

        var baselineCounts = CountEntries(baseline);
        var requestedCounts = CountEntries(requested);
        var additions = new List<ActivityEntry>();
        foreach (var entry in requested)
        {
            if (baselineCounts.TryGetValue(entry, out int available) && available > 0)
                baselineCounts[entry] = available - 1;
            else
                additions.Add(entry);
        }

        var removals = baselineCounts.Where(pair => pair.Value > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        if (additions.Count == 0 && removals.Count == 0)
            return current.Take(500).ToList();

        var existingCounts = CountEntries(current);
        var nonDuplicateAdditions = new List<ActivityEntry>();
        foreach (var entry in additions)
        {
            if (existingCounts.TryGetValue(entry, out int count) && count > 0)
                existingCounts[entry] = count - 1;
            else
                nonDuplicateAdditions.Add(entry);
        }

        var merged = new List<ActivityEntry>(current.Count + nonDuplicateAdditions.Count);
        merged.AddRange(nonDuplicateAdditions);
        foreach (var entry in current)
        {
            if (removals.TryGetValue(entry, out int remaining) && remaining > 0)
            {
                removals[entry] = remaining - 1;
                continue;
            }
            merged.Add(entry);
        }
        return merged.OrderByDescending(entry => entry.Time).Take(500).ToList();
    }

    private static Dictionary<ActivityEntry, int> CountEntries(IEnumerable<ActivityEntry> entries)
    {
        var counts = new Dictionary<ActivityEntry, int>();
        foreach (var entry in entries) counts[entry] = counts.GetValueOrDefault(entry) + 1;
        return counts;
    }

    private static void SaveProtected(string path, string json, bool atomic = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!atomic)
        {
            ProtectedStoreFile.Write(path, json);
            return;
        }
        string temporaryPath = path + ".tmp";
        ProtectedStoreFile.Write(temporaryPath, json);
        AtomicFile.Replace(temporaryPath, path);
    }

    public static void ValidateForRestore(string json)
    {
        var nodes = JsonSerializer.Deserialize<List<ConnectionNode>>(json)
            ?? throw new InvalidDataException("The backed-up connection store is empty or invalid.");
        if (nodes.Count > 10000 || !Validate(nodes))
            throw new InvalidDataException("The backed-up connection store failed structural validation.");
    }

    public static bool Validate(IReadOnlyList<ConnectionNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        var ids = new HashSet<Guid>();
        int count = 0;
        return nodes.All(node => ValidateNode(node, 0, ids, ref count)) && count <= 50000;
    }

    public static string NormalizeProtocol(string protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol)) throw new ArgumentException("Choose a supported connection protocol.");
        var normalized = protocol.Trim().ToUpperInvariant();
        return normalized switch
        {
            "FOLDER" => "Folder",
            "RDP" or "SSH" or "HTTPS" or "HTTP" or "VNC" or "TELNET" => normalized,
            _ => throw new ArgumentException($"Unsupported connection protocol: {protocol}.")
        };
    }

    private static void NormalizeStoredProtocols(ConnectionNode node)
    {
        node.Protocol = NormalizeProtocol(node.Protocol);
        foreach (var child in node.Children) NormalizeStoredProtocols(child);
    }

    private static bool ValidateNode(ConnectionNode? node, int depth, HashSet<Guid> ids, ref int count)
    {
        if (node is null || depth > 32 || ++count > 50000 || node.Id == Guid.Empty || !ids.Add(node.Id) ||
            node.Name is null || node.Host is null || node.Username is null || node.HostKeyFingerprint is null || node.DefaultUsername is null || node.Notes is null || node.Protocol is null ||
            node.RdpOptions is null || !node.RdpOptions.IsValid() || node.SshOptions is null || !node.SshOptions.IsValid() ||
            (node.DefaultRdpOptions is not null && !node.DefaultRdpOptions.IsValid()) ||
            (node.DefaultSshOptions is not null && !node.DefaultSshOptions.IsValid()) ||
            string.IsNullOrWhiteSpace(node.Name) || node.Name.Length > 256 || node.Host.Length > 2048 || node.Username.Length > 256 || node.HostKeyFingerprint.Length > 128 || node.DefaultUsername.Length > 256 || node.Notes.Length > 10000 ||
            node.Port is < 1 or > 65535 || node.DefaultPort is < 1 or > 65535 || node.Children is null) return false;

        if (node.IsFolder)
        {
            if (!node.Protocol.Equals("Folder", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var child in node.Children)
                if (!ValidateNode(child, depth + 1, ids, ref count)) return false;
            return true;
        }

        return !node.Children.Any() && !string.IsNullOrWhiteSpace(node.Host) &&
            new[] { "RDP", "SSH", "HTTPS", "HTTP", "VNC", "Telnet" }.Contains(node.Protocol, StringComparer.OrdinalIgnoreCase);
    }
}
