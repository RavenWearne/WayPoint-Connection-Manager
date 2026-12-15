using System.IO.Compression;
using System.Runtime.InteropServices;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;

namespace WayPoint.App;

/// <summary>Creates same-user, same-machine backups from the DPAPI-protected local workspace stores.</summary>
public static class WorkspaceBackupService
{
    private const string ManifestName = "waypoint-backup.json";
    private const int MaxEntryBytes = 32 * 1024 * 1024;
    private const int MaxBackupBytes = 64 * 1024 * 1024;
    private const string RestoreJournalName = ".waypoint-restore.txn";
    private static readonly string[] StoreNames =
    [
        "connections.json", "connections.json.bak", "connections.json.recycle.json",
        "connections.json.recent.json", "connections.json.activity.json", "connections.json.view.json",
        "templates.json", "templates.json.bak", "settings.json", "settings.json.bak"
    ];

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
        private const uint CreateNew = 1;
        private const uint BackupSemantics = 0x02000000;
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileAttributeTemporary = 0x00000100;
        private const uint FileFlagOpenReparsePoint = 0x00200000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

        internal static SafeFileHandle CreateNewTemporaryFile(string path) => CreateFile(path,
            GenericRead | GenericWrite, 0, IntPtr.Zero, CreateNew,
            FileAttributeTemporary | FileFlagOpenReparsePoint, IntPtr.Zero);

        internal static string GetDirectoryIdentity(string directory)
        {
            using SafeFileHandle handle = CreateFile(directory, FileReadAttributes, ShareRead | ShareWrite | ShareDelete,
                IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("The backup destination directory could not be safely resolved.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!GetFileInformationByHandle(handle, out var information))
                throw new IOException("The backup destination directory identity could not be read.", new Win32Exception(Marshal.GetLastWin32Error()));
            ulong fileIndex = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
            return $"{information.VolumeSerialNumber:X8}:{fileIndex:X16}";
        }

        internal static string GetFileIdentity(string file)
        {
            using SafeFileHandle handle = CreateFile(file, FileReadAttributes, ShareRead | ShareWrite | ShareDelete,
                IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("The backup destination identity could not be safely resolved.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!GetFileInformationByHandle(handle, out var information))
                throw new IOException("The backup destination identity could not be read.", new Win32Exception(Marshal.GetLastWin32Error()));
            ulong fileIndex = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
            return $"{information.VolumeSerialNumber:X8}:{fileIndex:X16}";
        }
    }

    // Internal fault seam for exercising disk-error recovery without altering production file behavior.
    internal static Action<string, int>? RestoreFaultInjector { get; set; }
    internal static Action<long>? RestoreStageBytesWritten { get; set; }
    internal static Action<string>? BackupTempCandidateObserver { get; set; }

    private sealed record Manifest(string Product, int Format, string[] Files);
    private sealed record RestoreJournal(int Version, string RollbackDirectory, bool Committed);

    public static void Create(string workspaceRoot, string destination)
    {
        var root = Path.GetFullPath(workspaceRoot);
        Directory.CreateDirectory(root);
        using var workspaceLock = LocalConnectionRepository.AcquireWorkspaceLock(Path.Combine(root, "connections.json"));
        RecoverInterruptedRestore(root);
        var files = StoreNames.Where(name => File.Exists(Path.Combine(root, name))).ToArray();
        if (!files.Contains("connections.json", StringComparer.Ordinal)) throw new InvalidDataException("The workspace has no connection store to back up.");
        foreach (var name in files)
        {
            var path = Path.Combine(root, name);
            if (!ProtectedStoreFile.IsProtected(path)) throw new InvalidDataException($"The local store {name} has not been encrypted yet. Open the workspace once and try again.");
            ValidateContent(name, ProtectedStoreFile.Read(path));
        }

        var target = Path.GetFullPath(destination);
        string targetDirectory = Path.GetDirectoryName(target)
            ?? throw new ArgumentException("Choose a backup destination with a parent directory.", nameof(destination));
        Directory.CreateDirectory(targetDirectory);
        EnsureDestinationIsSeparateFromWorkspaceStores(root, target);
        if (files.Any(name => new FileInfo(Path.Combine(root, name)).Length > MaxEntryBytes))
            throw new InvalidDataException("A workspace file exceeds the supported backup size.");
        if (files.Sum(name => new FileInfo(Path.Combine(root, name)).Length) > MaxBackupBytes)
            throw new InvalidDataException("The workspace exceeds the supported backup size.");
        string temp = "";
        bool ownsTemp = false;
        try
        {
            using (var stream = CreateExclusiveTemporaryFile(target, out temp))
            {
                ownsTemp = true;
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    using (var writer = new StreamWriter(archive.CreateEntry(ManifestName).Open()))
                        writer.Write(JsonSerializer.Serialize(new Manifest("WayPoint Connection Manager", 1, files)));
                    foreach (var name in files)
                    {
                        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                        using var output = entry.Open();
                        using var input = File.OpenRead(Path.Combine(root, name));
                        input.CopyTo(output);
                    }
                }
            }
            AtomicFile.Replace(temp, target);
        }
        finally { if (ownsTemp) TryDeleteFileEntry(temp); }
    }

    /// <summary>Validates the complete archive before changing any workspace files and keeps a rollback copy.</summary>
    public static string Restore(string workspaceRoot, string archivePath)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var archiveFullPath = Path.GetFullPath(archivePath);
        Directory.CreateDirectory(root);
        using var workspaceLock = LocalConnectionRepository.AcquireWorkspaceLock(Path.Combine(root, "connections.json"));
        RecoverInterruptedRestore(root);
        var stage = Path.Combine(root, ".waypoint-restore-" + Guid.NewGuid().ToString("N"));
        var rollback = Path.Combine(root, "pre-restore-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-ffff") + "-" + Guid.NewGuid().ToString("N")[..8]);
        var stagedFiles = new List<string>();
        long total = 0;
        try
        {
            Directory.CreateDirectory(stage);
            using var stream = File.OpenRead(archiveFullPath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count is < 2 or > 16 || archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.Ordinal).Count() != archive.Entries.Count)
                throw new InvalidDataException("The backup archive has an invalid number of entries.");
            var entries = archive.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
            if (!entries.TryGetValue(ManifestName, out var manifestEntry) || manifestEntry.Length is <= 0 or > 64 * 1024)
                throw new InvalidDataException("The backup manifest is missing or too large.");
            Manifest manifest;
            using (var manifestStream = new MemoryStream(ReadEntryBytesBounded(manifestEntry, 64 * 1024)))
                manifest = JsonSerializer.Deserialize<Manifest>(manifestStream) ?? throw new InvalidDataException("The backup manifest is invalid.");
            if (manifest.Product != "WayPoint Connection Manager" || manifest.Format != 1 || manifest.Files is null ||
                manifest.Files.Length == 0 || manifest.Files.Length > StoreNames.Length ||
                !manifest.Files.Contains("connections.json", StringComparer.Ordinal) ||
                manifest.Files.Distinct(StringComparer.Ordinal).Count() != manifest.Files.Length ||
                manifest.Files.Any(name => !StoreNames.Contains(name, StringComparer.Ordinal)) ||
                entries.Keys.Except([ManifestName, ..manifest.Files], StringComparer.Ordinal).Any() ||
                manifest.Files.Any(name => !entries.ContainsKey(name)))
                throw new InvalidDataException("The backup manifest contains unsupported or missing workspace files.");

            foreach (var name in manifest.Files)
            {
                var entry = entries[name];
                if (entry.Length is <= 0 or > MaxEntryBytes || total + entry.Length > MaxBackupBytes) throw new InvalidDataException("The backup exceeds the supported size.");
                var stagedPath = Path.Combine(stage, name);
                using (var input = entry.Open())
                using (var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    CopyEntryBounded(input, output, entry.Length, name, ref total);
                if (!ProtectedStoreFile.IsProtected(stagedPath)) throw new InvalidDataException($"The backup file {name} is not protected for the current Windows user.");
                ValidateContent(name, ProtectedStoreFile.Read(stagedPath));
                stagedFiles.Add(name);
            }

            Directory.CreateDirectory(rollback);
            var existingFiles = StoreNames.Where(name => File.Exists(Path.Combine(root, name))).ToArray();
            foreach (var name in existingFiles) File.Copy(Path.Combine(root, name), Path.Combine(rollback, name));
            string journalPath = Path.Combine(root, RestoreJournalName);
            string journalTemp = journalPath + ".tmp";
            ProtectedStoreFile.Write(journalTemp, JsonSerializer.Serialize(new RestoreJournal(1, Path.GetFileName(rollback), false)));
            AtomicFile.Replace(journalTemp, journalPath);
            try
            {
                int restoreOperation = 0;
                foreach (var name in StoreNames)
                {
                    RestoreFaultInjector?.Invoke("restore", restoreOperation++);
                    var target = Path.Combine(root, name);
                    if (stagedFiles.Contains(name, StringComparer.Ordinal)) AtomicFile.Replace(Path.Combine(stage, name), target);
                    else if (File.Exists(target)) File.Delete(target);
                }
                ProtectedStoreFile.Write(journalTemp, JsonSerializer.Serialize(new RestoreJournal(1, Path.GetFileName(rollback), true)));
                AtomicFile.Replace(journalTemp, journalPath);
            }
            catch
            {
                RestoreFromRollback(root, rollback);
                TryDelete(journalPath);
                throw;
            }
            TryDelete(journalPath);
            TryDelete(journalTemp);
            return rollback;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            if (Directory.Exists(rollback) && !Directory.EnumerateFileSystemEntries(rollback).Any()) Directory.Delete(rollback);
        }
    }

    /// <summary>Recovers an interrupted multi-file restore while the workspace mutex is held.</summary>
    internal static void RecoverInterruptedRestore(string workspaceRoot)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var journalPath = Path.Combine(root, RestoreJournalName);
        if (!File.Exists(journalPath))
        {
            TryDelete(journalPath + ".tmp");
            return;
        }

        RestoreJournal journal;
        try
        {
            journal = JsonSerializer.Deserialize<RestoreJournal>(ProtectedStoreFile.Read(journalPath))
                ?? throw new InvalidDataException("The workspace restore journal is empty.");
            if (journal.Version != 1 || string.IsNullOrWhiteSpace(journal.RollbackDirectory) ||
                Path.GetFileName(journal.RollbackDirectory) != journal.RollbackDirectory ||
                !journal.RollbackDirectory.StartsWith("pre-restore-", StringComparison.Ordinal) ||
                journal.RollbackDirectory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("The workspace restore journal is invalid.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or System.Security.Cryptography.CryptographicException or FormatException)
        {
            throw new IOException("The workspace restore journal could not be validated. Workspace files were left untouched.", ex);
        }

        if (!journal.Committed)
        {
            var rollback = Path.Combine(root, journal.RollbackDirectory);
            if (!Directory.Exists(rollback)) throw new IOException("An interrupted workspace restore is missing its rollback copy. Workspace files were left untouched.");
            RestoreFromRollback(root, rollback);
        }
        TryDelete(journalPath);
        if (File.Exists(journalPath)) throw new IOException("Workspace restore recovery could not clear its journal; recovery copies were retained.");
        TryDelete(journalPath + ".tmp");
    }

    private static void RestoreFromRollback(string root, string rollback)
    {
        int rollbackOperation = 0;
        foreach (var name in StoreNames)
        {
            RestoreFaultInjector?.Invoke("rollback", rollbackOperation++);
            var target = Path.Combine(root, name);
            var prior = Path.Combine(rollback, name);
            if (File.Exists(prior))
            {
                string temp = target + ".restore.tmp";
                try
                {
                    File.Copy(prior, temp, true);
                    AtomicFile.Replace(temp, target);
                }
                finally { TryDelete(temp); }
            }
            else if (File.Exists(target)) File.Delete(target);
        }
    }

    private static void EnsureDestinationIsSeparateFromWorkspaceStores(string root, string target)
    {
        string targetName = Path.GetFileName(target);
        string targetDirectory = Path.GetDirectoryName(target)
            ?? throw new ArgumentException("Choose a backup destination with a parent directory.", nameof(target));
        if (targetName.Length == 0 || targetName.Contains(':') ||
            targetName.EndsWith(' ') || targetName.EndsWith('.'))
            throw new ArgumentException("Choose a backup destination with an unambiguous Windows file name.", nameof(target));

        var workspaceDirectoryIdentity = NativeMethods.GetDirectoryIdentity(root);
        var targetDirectoryIdentity = NativeMethods.GetDirectoryIdentity(targetDirectory);
        bool destinationIsWorkspaceDirectory = string.Equals(
            workspaceDirectoryIdentity, targetDirectoryIdentity, StringComparison.OrdinalIgnoreCase);

        if (destinationIsWorkspaceDirectory && IsReservedWorkspaceFileName(targetName))
            throw new ArgumentException("Choose a backup destination that does not conflict with a workspace store or recovery file.", nameof(target));

        if (!File.Exists(target)) return;

        var targetAttributes = File.GetAttributes(target);
        if ((targetAttributes & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("A backup destination cannot replace a symbolic link or other reparse point.", nameof(target));

        string targetFileIdentity = NativeMethods.GetFileIdentity(target);
        foreach (string name in EnumerateReservedWorkspaceFileNames())
        {
            string workspacePath = Path.Combine(root, name);
            if (!File.Exists(workspacePath)) continue;
            if (string.Equals(targetFileIdentity, NativeMethods.GetFileIdentity(workspacePath), StringComparison.Ordinal))
                throw new ArgumentException("Choose a backup destination that is not an alias of a workspace store or recovery file.", nameof(target));
        }
    }

    private static bool IsReservedWorkspaceFileName(string fileName)
    {
        if (EnumerateReservedWorkspaceFileNames().Contains(fileName, StringComparer.OrdinalIgnoreCase)) return true;

        // These names are allocated dynamically by restore and backup operations.
        return fileName.StartsWith(".waypoint-restore-", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("pre-restore-", StringComparison.OrdinalIgnoreCase) ||
               (fileName.StartsWith(".waypoint-backup-", StringComparison.OrdinalIgnoreCase) &&
                fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> EnumerateReservedWorkspaceFileNames()
    {
        foreach (string name in StoreNames)
        {
            yield return name;
            yield return name + ".tmp";
            yield return name + ".protect.tmp";
            yield return name + ".restore.tmp";
            yield return name + ".txn";
            yield return name + ".txn.tmp";
            yield return name + ".txn-rollback";
            yield return name + ".txn-rollback.restore.tmp";
        }

        yield return ".waypoint-workspace.lock";
        yield return RestoreJournalName;
        yield return RestoreJournalName + ".tmp";
    }

    private static FileStream CreateExclusiveTemporaryFile(string target, out string tempPath)
    {
        string directory = Path.GetDirectoryName(target)
            ?? throw new ArgumentException("Choose a backup destination with a parent directory.", nameof(target));
        for (int attempt = 0; attempt < 8; attempt++)
        {
            tempPath = Path.Combine(directory, $".waypoint-backup-{Guid.NewGuid():N}.tmp");
            BackupTempCandidateObserver?.Invoke(tempPath);
            SafeFileHandle handle = NativeMethods.CreateNewTemporaryFile(tempPath);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error is 80 or 183) continue; // ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS
                throw new IOException("A private workspace backup temporary file could not be created.", new Win32Exception(error));
            }

            try { return new FileStream(handle, FileAccess.ReadWrite, bufferSize: 4096, isAsync: false); }
            catch
            {
                handle.Dispose();
                TryDeleteFileEntry(tempPath);
                throw;
            }
        }
        tempPath = "";
        throw new IOException("A unique workspace backup temporary file could not be allocated.");
    }

    private static void TryDeleteFileEntry(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private static byte[] ReadEntryBytesBounded(ZipArchiveEntry entry, int maximumBytes)
    {
        if (entry.Length <= 0 || entry.Length > maximumBytes)
            throw new InvalidDataException("The backup manifest exceeds the supported size.");
        using var input = entry.Open();
        using var output = new MemoryStream((int)entry.Length);
        var buffer = new byte[81920];
        long actual = 0;
        while (true)
        {
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            actual += read;
            if (actual > maximumBytes || actual > entry.Length)
                throw new InvalidDataException("The backup manifest exceeds its declared or supported size.");
            output.Write(buffer, 0, read);
        }
        if (actual != entry.Length) throw new InvalidDataException("The backup manifest length does not match its ZIP metadata.");
        return output.ToArray();
    }

    private static void CopyEntryBounded(Stream input, Stream output, long expectedLength, string name, ref long totalBytes)
    {
        var buffer = new byte[81920];
        long copied = 0;
        while (true)
        {
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            long next = copied + read;
            if (next > expectedLength || next > MaxEntryBytes || totalBytes + next > MaxBackupBytes)
                throw new InvalidDataException($"The backup file {name} exceeds its declared or supported size.");
            output.Write(buffer, 0, read);
            copied = next;
            RestoreStageBytesWritten?.Invoke(totalBytes + copied);
        }
        if (copied != expectedLength)
            throw new InvalidDataException($"The backup file {name} length does not match its ZIP metadata.");
        totalBytes += copied;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void ValidateContent(string name, string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 40 });
        var root = document.RootElement;
        if (name is "connections.json" or "connections.json.bak") WorkspaceViewModel.ValidateStoreForRestore(json);
        if (name is "templates.json" or "templates.json.bak")
            LocalTemplateRepository.ValidateAll(JsonSerializer.Deserialize<List<ConnectionTemplate>>(json) ?? throw new InvalidDataException("The backed-up template file is invalid."));
        bool valid = name switch
        {
            "connections.json" or "connections.json.bak" or "connections.json.recycle.json" or "connections.json.recent.json" or "connections.json.activity.json" => root.ValueKind == JsonValueKind.Array,
            "connections.json.view.json" or "settings.json" or "settings.json.bak" => root.ValueKind == JsonValueKind.Object,
            "templates.json" or "templates.json.bak" => root.ValueKind == JsonValueKind.Array,
            _ => false
        };
        if (!valid) throw new InvalidDataException($"The backup file {name} has an invalid data shape.");
    }
}
