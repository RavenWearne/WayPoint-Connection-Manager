using System.Data;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

/// <summary>Explicit, transactional preparation of an mRemoteNG database for WayPoint-owned writes.</summary>
public sealed class SqlWorkspaceSchemaManager
{
    public const int CurrentSchemaVersion = 5;
    internal static Func<SqlConnection, SqlTransaction, CancellationToken, Task>? BeforeContractValidationTestHook { get; set; }
    private const string VersionTable = "WayPointSchemaVersion";
    private const string RevisionTable = "WayPointWorkspaceRevision";
    private const string RevisionTrigger = "TR_WayPoint_tblCons_Revision";
    private const string ArchiveTable = "WayPointConnectionArchive";
    private const string AuditTable = "WayPointConnectionAudit";
    private const string VersionColumn = "WayPointRowVersion";

    /// <summary>Creates a new, mRemote-compatible WayPoint store only when the selected database has no user tables.</summary>
    public async Task InitializeEmptyDatabaseAsync(SqlServerProfile profile, string? sessionPassword = null, CancellationToken cancellationToken = default)
    {
        var report = await new SqlSchemaInspector().InspectAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false);
        if (report.LooksLikeMRemoteNg || report.UserTableCount != 0)
            throw new InvalidOperationException("Initialization is available only for a database with no user tables. Existing database contents were left unchanged.");

        await using var connection = new SqlConnection(BuildReadWriteConnectionString(profile, sessionPassword));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var appLock = connection.CreateCommand())
            {
                appLock.Transaction = transaction;
                appLock.CommandText = "DECLARE @result int; EXEC @result=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=8000; SELECT @result;";
                appLock.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = $"WayPoint.Schema.{profile.Database.Trim()}" });
                if (Convert.ToInt32(await appLock.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) < 0)
                    throw new TimeoutException("Another WayPoint operation is preparing this database.");
            }
            await using (var guard = connection.CreateCommand())
            {
                guard.Transaction = transaction;
                guard.CommandText = "SELECT COUNT_BIG(*) FROM sys.objects WHERE is_ms_shipped=0 AND type IN ('U','V','P','FN','IF','TF','SN');";
                if (Convert.ToInt64(await guard.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) != 0)
                    throw new InvalidOperationException("The database gained user tables during preparation. No changes were made.");
            }

            const string coreSchema = """
                CREATE TABLE [dbo].[tblCons](
                  [ConstantID] varchar(128) NULL,[ParentID] varchar(128) NULL,[PositionID] int NOT NULL CONSTRAINT [DF_tblCons_PositionID] DEFAULT(0),
                  [LastChange] datetime NOT NULL CONSTRAINT [DF_tblCons_LastChange] DEFAULT(GETDATE()),[Name] varchar(128) NOT NULL,
                  [Type] varchar(32) NOT NULL,[Expanded] bit NOT NULL CONSTRAINT [DF_tblCons_Expanded] DEFAULT(0),[Description] nvarchar(max) NULL,
                  [Hostname] varchar(512) NULL,[Protocol] varchar(32) NOT NULL,[Port] int NOT NULL CONSTRAINT [DF_tblCons_Port] DEFAULT(3389),
                  [Username] varchar(512) NULL,[Password] nvarchar(max) NULL,[DomainName] nvarchar(255) NULL,[Colors] varchar(32) NULL,[Resolution] varchar(32) NULL,
                  [RedirectDiskDrives] bit NULL,[RedirectPrinters] bit NULL,[RedirectClipboard] bit NULL,[RedirectSound] varchar(32) NULL,
                  [RedirectAudioCapture] bit NULL,[UseCredSsp] bit NULL,[RDGatewayUsageMethod] varchar(32) NULL,[RDGatewayHostname] nvarchar(512) NULL,
                  [RDGatewayUsername] nvarchar(512) NULL,[RDGatewayDomain] nvarchar(255) NULL,[RDGatewayPassword] nvarchar(max) NULL,
                  [RDGatewayUseConnectionCredentials] varchar(8) NULL,[VNCProxyPassword] nvarchar(max) NULL,
                  [InheritPort] bit NOT NULL CONSTRAINT [DF_tblCons_InheritPort] DEFAULT(0),[InheritUsername] bit NOT NULL CONSTRAINT [DF_tblCons_InheritUsername] DEFAULT(0),
                  [InheritPassword] bit NOT NULL CONSTRAINT [DF_tblCons_InheritPassword] DEFAULT(0),[InheritDomain] bit NOT NULL CONSTRAINT [DF_tblCons_InheritDomain] DEFAULT(0),
                  [InheritResolution] bit NOT NULL CONSTRAINT [DF_tblCons_InheritResolution] DEFAULT(0),[InheritColors] bit NOT NULL CONSTRAINT [DF_tblCons_InheritColors] DEFAULT(0),
                  [InheritRedirectDiskDrives] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRedirectDiskDrives] DEFAULT(0),[InheritRedirectPrinters] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRedirectPrinters] DEFAULT(0),
                  [InheritRedirectClipboard] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRedirectClipboard] DEFAULT(0),[InheritRedirectSound] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRedirectSound] DEFAULT(0),
                  [InheritRedirectAudioCapture] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRedirectAudioCapture] DEFAULT(0),[InheritUseCredSsp] bit NOT NULL CONSTRAINT [DF_tblCons_InheritUseCredSsp] DEFAULT(0),
                  [InheritRDGatewayUsageMethod] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRDGatewayUsageMethod] DEFAULT(0),[InheritRDGatewayHostname] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRDGatewayHostname] DEFAULT(0),
                  [InheritRDGatewayUsername] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRDGatewayUsername] DEFAULT(0),[InheritRDGatewayDomain] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRDGatewayDomain] DEFAULT(0),
                  [InheritRDGatewayPassword] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRDGatewayPassword] DEFAULT(0),[InheritRDGatewayUseConnectionCredentials] bit NOT NULL CONSTRAINT [DF_tblCons_InheritRDGatewayUseConnectionCredentials] DEFAULT(0),
                  [WayPointRowVersion] rowversion NOT NULL
                );
                CREATE TABLE [dbo].[tblRoot]([Name] varchar(2048) NOT NULL,[Export] bit NOT NULL,[Protected] varchar(4048) NOT NULL,[ConfVersion] float NOT NULL);
                CREATE TABLE [dbo].[tblUpdate]([LastUpdate] datetime NULL);
                """;
            await ExecuteAsync(connection, transaction, coreSchema, cancellationToken).ConfigureAwait(false);
            await using (var root = connection.CreateCommand())
            {
                root.Transaction = transaction;
                root.CommandText = "INSERT INTO [dbo].[tblRoot] ([Name],[Export],[Protected],[ConfVersion]) VALUES (@name,0,@protected,@version); INSERT INTO [dbo].[tblUpdate] ([LastUpdate]) VALUES (SYSUTCDATETIME());";
                root.Parameters.Add(new SqlParameter("@name", SqlDbType.VarChar, 2048) { Value = "WayPoint" });
                root.Parameters.Add(new SqlParameter("@protected", SqlDbType.VarChar, 4048) { Value = MRemoteNgSqlCredentialCrypto.Encrypt("ThisIsNotProtected", MRemoteNgSqlCredentialCrypto.DefaultRootKey) });
                root.Parameters.Add(new SqlParameter("@version", SqlDbType.Float) { Value = 2.0d });
                await root.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            var columns = await ReadCurrentColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureUniqueConstantIdIndexAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "IF COL_LENGTH(N'dbo.tblCons', N'WayPointOptions') IS NULL ALTER TABLE [dbo].[tblCons] ADD [WayPointOptions] nvarchar(max) NULL; IF OBJECT_ID(N'dbo.WayPointConnectionArchive',N'U') IS NOT NULL AND COL_LENGTH(N'dbo.WayPointConnectionArchive',N'WayPointOptions') IS NULL ALTER TABLE [dbo].[WayPointConnectionArchive] ADD [WayPointOptions] nvarchar(max) NULL;", cancellationToken).ConfigureAwait(false);
            columns = await ReadCurrentColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureArchiveTableAsync(connection, transaction, columns, cancellationToken).ConfigureAwait(false);
            await EnsureAuditTableAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureVersionTableAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureWorkspaceRevisionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureWorkspaceRevisionTriggerAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureCreateProcedureAsync(connection, transaction, columns, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureUpdateProcedureAsync(connection, transaction, columns, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureDeleteProcedureAsync(connection, transaction, columns, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureMoveProcedureAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureRestoreProcedureAsync(connection, transaction, columns, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureArchiveSummaryProcedureAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureOperatorRoleAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await ValidatePreparedContractAsync(connection, transaction, profile.Database.Trim(), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch (SqlException) { }
            throw;
        }
    }

    public async Task ApplyAsync(SqlServerProfile profile, string? sessionPassword = null, CancellationToken cancellationToken = default)
    {
        var report = await new SqlSchemaInspector().InspectAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false);
        if (!report.LooksLikeMRemoteNg) throw new InvalidDataException("The target database is not a supported mRemoteNG schema.");
        var connections = report.Tables.Values.Single(table => table.Name.Equals("tblCons", StringComparison.OrdinalIgnoreCase));
        if (!connections.Schema.Equals("dbo", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Only dbo.tblCons can be prepared for WayPoint writes.");
        if (!HasValidBaseSchema(report)) throw new InvalidDataException("The mRemoteNG base schema does not match a supported write-compatible contract. No schema changes were made.");
        var columns = connections.ColumnDetails ?? throw new InvalidDataException("The SQL Server did not return the connection table column details.");
        foreach (var required in new[] { "ConstantID", "ParentID", "PositionID", "LastChange", "Name", "Type", "Hostname", "Protocol", "Port", "Username" })
            if (!columns.Any(column => column.Name.Equals(required, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException($"The mRemoteNG table is missing required column {required}.");

        string connectionString = BuildReadWriteConnectionString(profile, sessionPassword);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var appLock = connection.CreateCommand())
            {
                appLock.Transaction = transaction;
                appLock.CommandText = "DECLARE @result int; EXEC @result = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000; SELECT @result;";
                appLock.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = $"WayPoint.Schema.{profile.Database.Trim()}" });
                if (Convert.ToInt32(await appLock.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) < 0)
                    throw new TimeoutException("Another WayPoint database operation is preparing this schema.");
            }

            await ValidateUniqueConnectionIdsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var latest = await ReadCurrentColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var rowVersion = latest.FirstOrDefault(column => column.Name.Equals(VersionColumn, StringComparison.OrdinalIgnoreCase));
            if (rowVersion is null)
            {
                await ExecuteAsync(connection, transaction, $"ALTER TABLE [dbo].[tblCons] ADD [{VersionColumn}] rowversion NOT NULL;", cancellationToken).ConfigureAwait(false);
            }
            else if (!rowVersion.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) && !rowVersion.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"dbo.tblCons.{VersionColumn} exists but is not a SQL Server rowversion column.");
            }

            await EnsureUniqueConstantIdIndexAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "IF COL_LENGTH(N'dbo.tblCons',N'WayPointOptions') IS NULL ALTER TABLE [dbo].[tblCons] ADD [WayPointOptions] nvarchar(max) NULL; IF OBJECT_ID(N'dbo.WayPointConnectionArchive',N'U') IS NOT NULL AND COL_LENGTH(N'dbo.WayPointConnectionArchive',N'WayPointOptions') IS NULL ALTER TABLE [dbo].[WayPointConnectionArchive] ADD [WayPointOptions] nvarchar(max) NULL;", cancellationToken).ConfigureAwait(false);
            latest = await ReadCurrentColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureArchiveTableAsync(connection, transaction, latest, cancellationToken).ConfigureAwait(false);
            await EnsureAuditTableAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureVersionTableAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureWorkspaceRevisionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureWorkspaceRevisionTriggerAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureCreateProcedureAsync(connection, transaction, latest, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureUpdateProcedureAsync(connection, transaction, latest, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureDeleteProcedureAsync(connection, transaction, latest, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureMoveProcedureAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureRestoreProcedureAsync(connection, transaction, latest, cancellationToken).ConfigureAwait(false);
            await SqlMutationProcedureInstaller.EnsureArchiveSummaryProcedureAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await EnsureOperatorRoleAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var beforeContractValidationTestHook = BeforeContractValidationTestHook;
            if (beforeContractValidationTestHook is not null)
                await beforeContractValidationTestHook(connection, transaction, cancellationToken).ConfigureAwait(false);
            await ValidatePreparedContractAsync(connection, transaction, profile.Database.Trim(), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch (SqlException) { }
            throw;
        }
    }

    public async Task<bool> IsReadyAsync(SqlServerProfile profile, string? sessionPassword = null, CancellationToken cancellationToken = default)
    {
        var report = await new SqlSchemaInspector().InspectAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false);
        if (!HasValidPreparedSchema(report)) return false;
        return await HasSupportTablesAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false);
    }

    internal static bool HasValidPreparedSchema(SqlSchemaReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.LooksLikeMRemoteNg || !report.Tables.TryGetValue("dbo.tblCons", out var connections)) return false;
        static SqlColumnSchema? Column(SqlTableSchema table, string name) =>
            table.ColumnDetails?.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        static bool HasColumn(SqlTableSchema table, string name, string type, short? length = null,
            bool? nullable = null, bool? identity = null)
        {
            var column = Column(table, name);
            return column is not null && column.DataType.Equals(type, StringComparison.OrdinalIgnoreCase) &&
                (length is null || column.MaxLengthBytes == length.Value) &&
                (nullable is null || column.IsNullable == nullable.Value) &&
                (identity is null || column.IsIdentity == identity.Value);
        }

        if (!report.Tables.TryGetValue("dbo.tblRoot", out var root) ||
            !report.Tables.TryGetValue("dbo.tblUpdate", out var update)) return false;
        if (!HasValidBaseSchema(report)) return false;

        bool hasVersion = HasColumn(connections, VersionColumn, "timestamp", 8, nullable: false, identity: false) ||
            HasColumn(connections, VersionColumn, "rowversion", 8, nullable: false, identity: false);
        bool uniqueId = connections.Indexes?.Any(index => index.IsUnique && !index.IsDisabled && !index.HasFilter && !index.IsHypothetical && index.Columns.Count == 1 &&
            index.Columns[0].Equals("ConstantID", StringComparison.OrdinalIgnoreCase)) == true;
        if (!HasColumn(connections, "WayPointOptions", "nvarchar", -1, nullable: true) ||
            !hasVersion || !uniqueId || !report.Tables.TryGetValue($"dbo.{ArchiveTable}", out var archive) ||
            !report.Tables.TryGetValue($"dbo.{AuditTable}", out var audit) ||
            !report.Tables.TryGetValue($"dbo.{VersionTable}", out var version) ||
            !report.Tables.TryGetValue($"dbo.{RevisionTable}", out var workspaceRevision)) return false;

        if (!HasColumn(archive, "ArchiveId", "bigint", nullable: false, identity: true) ||
            !HasColumn(archive, "ArchiveBatchId", "uniqueidentifier", nullable: false) ||
            !HasColumn(archive, "ArchivedAt", "datetime2", nullable: false) ||
            !HasColumn(archive, "Operation", "varchar", 16, nullable: false) ||
            !HasColumn(archive, "Actor", "nvarchar", 256, nullable: false) ||
            !HasColumn(archive, "WayPointOptions", "nvarchar", -1, nullable: true) ||
            !HasColumn(audit, "AuditId", "bigint", nullable: false, identity: true) ||
            !HasColumn(audit, "OperationId", "uniqueidentifier", nullable: false) ||
            !HasColumn(audit, "Operation", "varchar", 16, nullable: false) ||
            !HasColumn(audit, "ConnectionId", "uniqueidentifier", nullable: true) ||
            !HasColumn(audit, "ParentId", "uniqueidentifier", nullable: true) ||
            !HasColumn(audit, "OccurredAt", "datetime2", nullable: false) ||
            !HasColumn(audit, "Actor", "nvarchar", 256, nullable: false) ||
            !HasColumn(audit, "BeforeVersion", "varbinary", 8, nullable: true) ||
            !HasColumn(audit, "AfterVersion", "varbinary", 8, nullable: true) ||
            !HasColumn(audit, "ItemCount", "int", nullable: false) ||
            !HasColumn(version, "Version", "int", nullable: false) ||
            !HasColumn(version, "InstalledAt", "datetime2", nullable: false) ||
            !HasColumn(version, "InstalledBy", "nvarchar", 256, nullable: false) ||
            !HasColumn(workspaceRevision, "Id", "tinyint", 1, nullable: false) ||
            !HasColumn(workspaceRevision, "Revision", "bigint", 8, nullable: false)) return false;

        bool archiveKeys = archive.Indexes?.Any(index => index.IsPrimaryKey && index.IsUnique && !index.IsDisabled && !index.HasFilter && !index.IsHypothetical &&
                index.Columns.SequenceEqual(new[] { "ArchiveId" }, StringComparer.OrdinalIgnoreCase)) == true &&
            archive.Indexes.Any(index => !index.IsUnique && !index.IsDisabled && !index.HasFilter && !index.IsHypothetical &&
                index.Columns.SequenceEqual(new[] { "ArchiveBatchId", "ArchiveId" }, StringComparer.OrdinalIgnoreCase));
        bool auditKeys = audit.Indexes?.Any(index => index.IsPrimaryKey && index.IsUnique && !index.IsDisabled && !index.HasFilter && !index.IsHypothetical &&
                index.Columns.SequenceEqual(new[] { "AuditId" }, StringComparer.OrdinalIgnoreCase)) == true &&
            audit.Indexes.Any(index => !index.IsUnique && !index.IsDisabled && !index.HasFilter && !index.IsHypothetical &&
                index.Columns.SequenceEqual(new[] { "OperationId", "AuditId" }, StringComparer.OrdinalIgnoreCase));
        bool versionKey = version.Indexes?.Any(index => index.IsPrimaryKey && index.IsUnique && !index.IsDisabled && !index.HasFilter && !index.IsHypothetical &&
            index.Columns.SequenceEqual(new[] { "Version" }, StringComparer.OrdinalIgnoreCase)) == true;
        bool revisionKey = workspaceRevision.Indexes?.Any(index => index.IsPrimaryKey && index.IsUnique && !index.IsDisabled && !index.HasFilter && !index.IsHypothetical &&
            index.Columns.SequenceEqual(new[] { "Id" }, StringComparer.OrdinalIgnoreCase)) == true;
        if (!archiveKeys || !auditKeys || !versionKey || !revisionKey || connections.ColumnDetails is null ||
            archive.ColumnDetails is null || audit.ColumnDetails is null) return false;

        var archivedConnectionColumns = connections.ColumnDetails
            .Where(column => !column.IsIdentity &&
                !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) &&
                !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var expectedArchiveColumns = archivedConnectionColumns.Select(column => column.Name)
            .Concat(["ArchiveId", "ArchiveBatchId", "ArchivedAt", "Operation", "Actor"])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (archive.ColumnDetails.Any(column => !expectedArchiveColumns.Contains(column.Name))) return false;

        foreach (var column in archivedConnectionColumns)
        {
            var archived = Column(archive, column.Name);
            if (archived is null || !archived.DataType.Equals(column.DataType, StringComparison.OrdinalIgnoreCase) ||
                archived.MaxLengthBytes != column.MaxLengthBytes || archived.Precision != column.Precision ||
                archived.Scale != column.Scale || archived.IsNullable != column.IsNullable ||
                archived.IsIdentity != column.IsIdentity || archived.IsComputed) return false;
            if (IsCharacterColumn(column.DataType) &&
                (string.IsNullOrWhiteSpace(column.Collation) || string.IsNullOrWhiteSpace(archived.Collation) ||
                 !column.Collation.Equals(archived.Collation, StringComparison.OrdinalIgnoreCase))) return false;
        }

        var expectedAuditColumns = new HashSet<string>(
            ["AuditId", "OperationId", "Operation", "ConnectionId", "ParentId", "OccurredAt", "Actor", "BeforeVersion", "AfterVersion", "ItemCount"],
            StringComparer.OrdinalIgnoreCase);
        if (audit.ColumnDetails.Any(column => !expectedAuditColumns.Contains(column.Name) &&
                !column.IsNullable && !column.IsIdentity && !column.IsComputed && string.IsNullOrWhiteSpace(column.DefaultDefinition))) return false;

        return true;
    }

    private static bool IsCharacterColumn(string dataType) => dataType.Equals("char", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("varchar", StringComparison.OrdinalIgnoreCase) || dataType.Equals("nchar", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("nvarchar", StringComparison.OrdinalIgnoreCase) || dataType.Equals("text", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("ntext", StringComparison.OrdinalIgnoreCase);

    internal static bool HasValidBaseSchema(SqlSchemaReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.LooksLikeMRemoteNg || !report.Tables.TryGetValue("dbo.tblCons", out var connections) ||
            !report.Tables.TryGetValue("dbo.tblRoot", out var root) || !report.Tables.TryGetValue("dbo.tblUpdate", out var update) ||
            connections.ColumnDetails is null) return false;
        var mappedFields = SqlConnectionWriter.GetWriteFieldNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (connections.ColumnDetails.Any(column => mappedFields.Contains(column.Name) && column.IsComputed)) return false;
        bool HasColumn(SqlTableSchema table, string name, string type, short length, bool nullable)
        {
            var column = table.ColumnDetails?.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            return column is not null && column.DataType.Equals(type, StringComparison.OrdinalIgnoreCase) &&
                column.MaxLengthBytes == length && column.IsNullable == nullable && !column.IsIdentity && !column.IsComputed;
        }
        return HasColumn(connections, "ConstantID", "varchar", 128, true) &&
            HasColumn(connections, "ParentID", "varchar", 128, true) &&
            HasColumn(connections, "PositionID", "int", 4, false) &&
            HasColumn(connections, "LastChange", "datetime", 8, false) &&
            HasColumn(connections, "Name", "varchar", 128, false) &&
            HasColumn(connections, "Type", "varchar", 32, false) &&
            HasColumn(connections, "Hostname", "varchar", 512, true) &&
            HasColumn(connections, "Protocol", "varchar", 32, false) &&
            HasColumn(connections, "Port", "int", 4, false) &&
            HasColumn(connections, "Username", "varchar", 512, true) &&
            HasColumn(root, "Name", "varchar", 2048, false) &&
            HasColumn(root, "Export", "bit", 1, false) &&
            HasColumn(root, "Protected", "varchar", 4048, false) &&
            HasColumn(root, "ConfVersion", "float", 8, false) &&
            HasColumn(update, "LastUpdate", "datetime", 8, true);
    }

    private static async Task ValidatePreparedContractAsync(SqlConnection connection, SqlTransaction transaction,
        string databaseName, CancellationToken cancellationToken)
    {
        var report = await new SqlSchemaInspector().InspectAsync(connection, transaction, databaseName, cancellationToken).ConfigureAwait(false);
        if (!HasValidPreparedSchema(report))
            throw new InvalidDataException("The resulting SQL schema does not satisfy the complete WayPoint write contract. Preparation was rolled back.");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT CASE WHEN EXISTS
            (
                SELECT 1 FROM sys.triggers AS t
                INNER JOIN sys.sql_modules AS m ON m.object_id=t.object_id
                WHERE t.[object_id]=OBJECT_ID(N'dbo.{RevisionTrigger}') AND t.[parent_id]=OBJECT_ID(N'dbo.tblCons') AND t.[is_disabled]=0
                  AND CHARINDEX(N'AFTER INSERT, UPDATE, DELETE',m.[definition])>0
                  AND CHARINDEX(N'UPDATE [dbo].[{RevisionTable}] SET [Revision]=[Revision]+1',m.[definition])>0
                  AND CHARINDEX(N'@@ROWCOUNT<>1 THROW 51100',m.[definition])>0
            ) AND EXISTS (SELECT 1 FROM [dbo].[{RevisionTable}] WHERE [Id]=1) THEN 1 ELSE 0 END;
            """;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) != 1)
            throw new InvalidDataException("The SQL workspace revision trigger or singleton row is missing or disabled. Preparation was rolled back.");
    }

    private static async Task<bool> HasSupportTablesAsync(SqlServerProfile profile, string? sessionPassword, CancellationToken cancellationToken)
    {
        string connectionString = SqlSchemaInspector.BuildConnectionString(profile, sessionPassword);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await HasRequiredWritePermissionsAsync(connection, cancellationToken).ConfigureAwait(false)) return false;
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT CASE WHEN
              OBJECT_ID(N'dbo.{ArchiveTable}',N'U') IS NOT NULL AND
              OBJECT_ID(N'dbo.{AuditTable}',N'U') IS NOT NULL AND
              OBJECT_ID(N'dbo.{VersionTable}',N'U') IS NOT NULL AND
              OBJECT_ID(N'dbo.{RevisionTable}',N'U') IS NOT NULL AND
              EXISTS (SELECT 1 FROM sys.triggers AS t
                WHERE t.[object_id]=OBJECT_ID(N'dbo.{RevisionTrigger}') AND t.[parent_id]=OBJECT_ID(N'dbo.tblCons') AND t.[is_disabled]=0) AND
              EXISTS (SELECT 1 FROM [dbo].[{VersionTable}] WHERE [Version]=@version) AND
              EXISTS (SELECT 1 FROM [dbo].[{RevisionTable}] WHERE [Id]=1) AND
              EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.{ArchiveTable}') AND name=N'ArchiveId') AND
              EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.{ArchiveTable}') AND name=N'ArchiveBatchId') AND
              EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.{ArchiveTable}') AND name=N'ArchivedAt') AND
              EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.{AuditTable}') AND name=N'OperationId') AND
              EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.{AuditTable}') AND name=N'BeforeVersion')
            THEN 1 ELSE 0 END;
            """;
        command.Parameters.Add(new SqlParameter("@version", SqlDbType.Int) { Value = CurrentSchemaVersion });
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    internal static async Task<bool> HasRequiredWritePermissionsAsync(SqlConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != System.Data.ConnectionState.Open) throw new InvalidOperationException("The SQL connection must be open before checking write permissions.");
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT CASE WHEN
              HAS_PERMS_BY_NAME(N'dbo.tblCons',N'OBJECT',N'SELECT')=1 AND
              HAS_PERMS_BY_NAME(N'dbo.tblRoot',N'OBJECT',N'SELECT')=1 AND
              HAS_PERMS_BY_NAME(N'dbo.tblUpdate',N'OBJECT',N'SELECT')=1 AND
              HAS_PERMS_BY_NAME(N'dbo.{AuditTable}',N'OBJECT',N'SELECT')=1 AND
              HAS_PERMS_BY_NAME(N'dbo.{VersionTable}',N'OBJECT',N'SELECT')=1 AND
              HAS_PERMS_BY_NAME(N'dbo.{RevisionTable}',N'OBJECT',N'SELECT')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.CreateProcedureName}',N'OBJECT',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.UpdateProcedureName}',N'OBJECT',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.MoveProcedureName}',N'OBJECT',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.DeleteProcedureName}',N'OBJECT',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.DeleteBatchProcedureName}',N'OBJECT',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.RestoreProcedureName}',N'OBJECT',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.ArchiveSummaryProcedureName}',N'OBJECT',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.ValuesTypeName}',N'TYPE',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.ValuesTypeName}',N'TYPE',N'REFERENCES')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.MoveTypeName}',N'TYPE',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.MoveTypeName}',N'TYPE',N'REFERENCES')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.DeleteBatchTypeName}',N'TYPE',N'EXECUTE')=1 AND
              HAS_PERMS_BY_NAME(N'{SqlMutationProcedureInstaller.DeleteBatchTypeName}',N'TYPE',N'REFERENCES')=1
            THEN 1 ELSE 0 END;
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    private static async Task EnsureOperatorRoleAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        const string sql = """
            IF DATABASE_PRINCIPAL_ID(N'WayPoint_Operators') IS NULL CREATE ROLE [WayPoint_Operators];
            GRANT SELECT ON OBJECT::[dbo].[tblCons] TO [WayPoint_Operators];
            GRANT SELECT ON OBJECT::[dbo].[tblRoot] TO [WayPoint_Operators];
            GRANT SELECT ON OBJECT::[dbo].[tblUpdate] TO [WayPoint_Operators];
            GRANT SELECT ON OBJECT::[dbo].[WayPointConnectionAudit] TO [WayPoint_Operators];
            GRANT SELECT ON OBJECT::[dbo].[WayPointSchemaVersion] TO [WayPoint_Operators];
            GRANT SELECT ON OBJECT::[dbo].[WayPointWorkspaceRevision] TO [WayPoint_Operators];
            GRANT EXECUTE ON OBJECT::[dbo].[WayPointCreateConnection] TO [WayPoint_Operators];
            GRANT EXECUTE ON OBJECT::[dbo].[WayPointUpdateConnection] TO [WayPoint_Operators];
            GRANT EXECUTE ON OBJECT::[dbo].[WayPointMoveConnections] TO [WayPoint_Operators];
            GRANT EXECUTE ON OBJECT::[dbo].[WayPointDeleteConnection] TO [WayPoint_Operators];
            GRANT EXECUTE ON OBJECT::[dbo].[WayPointDeleteConnections] TO [WayPoint_Operators];
            GRANT EXECUTE ON OBJECT::[dbo].[WayPointRestoreBatch] TO [WayPoint_Operators];
            GRANT EXECUTE ON OBJECT::[dbo].[WayPointListRestorableArchives] TO [WayPoint_Operators];
            GRANT REFERENCES ON TYPE::[dbo].[WayPointWriteValue] TO [WayPoint_Operators];
            GRANT REFERENCES ON TYPE::[dbo].[WayPointMoveChange] TO [WayPoint_Operators];
            GRANT EXECUTE ON TYPE::[dbo].[WayPointWriteValue] TO [WayPoint_Operators];
            GRANT EXECUTE ON TYPE::[dbo].[WayPointMoveChange] TO [WayPoint_Operators];
            GRANT REFERENCES ON TYPE::[dbo].[WayPointDeleteValue] TO [WayPoint_Operators];
            GRANT EXECUTE ON TYPE::[dbo].[WayPointDeleteValue] TO [WayPoint_Operators];
            DENY INSERT, UPDATE, DELETE ON OBJECT::[dbo].[tblCons] TO [WayPoint_Operators];
            DENY INSERT, UPDATE, DELETE ON OBJECT::[dbo].[tblRoot] TO [WayPoint_Operators];
            DENY INSERT, UPDATE, DELETE ON OBJECT::[dbo].[tblUpdate] TO [WayPoint_Operators];
            DENY INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WayPointConnectionArchive] TO [WayPoint_Operators];
            DENY SELECT ON OBJECT::[dbo].[WayPointConnectionArchive] TO [WayPoint_Operators];
            DENY INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WayPointConnectionAudit] TO [WayPoint_Operators];
            DENY INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WayPointSchemaVersion] TO [WayPoint_Operators];
            DENY INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WayPointWorkspaceRevision] TO [WayPoint_Operators];
            """;
        await ExecuteAsync(connection, transaction, sql, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateUniqueConnectionIdsAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CASE WHEN EXISTS (SELECT 1 FROM [dbo].[tblCons] WHERE [ConstantID] IS NULL OR TRY_CONVERT(uniqueidentifier, [ConstantID]) IS NULL) OR EXISTS (SELECT [ConstantID] FROM [dbo].[tblCons] GROUP BY [ConstantID] HAVING COUNT_BIG(*) > 1) THEN 1 ELSE 0 END;";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) != 0)
            throw new InvalidDataException("The connection table contains a missing, invalid or duplicate ConstantID. No schema was changed.");
    }

    private static async Task<IReadOnlyList<SqlColumnSchema>> ReadCurrentColumnsAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        const string sql = "SELECT c.name, ty.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, dc.definition, c.collation_name, c.is_computed FROM sys.columns c JOIN sys.types ty ON c.user_type_id=ty.user_type_id LEFT JOIN sys.default_constraints dc ON dc.object_id=c.default_object_id WHERE c.object_id=OBJECT_ID(N'dbo.tblCons') ORDER BY c.column_id;";
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        var columns = new List<SqlColumnSchema>();
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            columns.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), reader.GetBoolean(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetBoolean(9)));
        return columns;
    }

    private static async Task EnsureUniqueConstantIdIndexAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        const string check = "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE i.object_id=OBJECT_ID(N'dbo.tblCons') AND i.is_unique=1 AND i.is_disabled=0 AND i.has_filter=0 AND i.is_hypothetical=0 AND ic.key_ordinal=1 AND c.name=N'ConstantID' AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic2 WHERE ic2.object_id=i.object_id AND ic2.index_id=i.index_id AND ic2.key_ordinal>1)) THEN 1 ELSE 0 END;";
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = check;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 0)
            await ExecuteAsync(connection, transaction, "CREATE UNIQUE INDEX [UX_WayPoint_tblCons_ConstantID] ON [dbo].[tblCons] ([ConstantID]);", cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureArchiveTableAsync(SqlConnection connection, SqlTransaction transaction, IReadOnlyList<SqlColumnSchema> columns, CancellationToken cancellationToken)
    {
        var copied = columns.Where(column => !column.IsIdentity && !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) && !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!await TableExistsAsync(connection, transaction, ArchiveTable, cancellationToken).ConfigureAwait(false))
        {
            string projection = string.Join(",", copied.Select(column => $"[{QuoteSqlName(column.Name)}]"));
            await ExecuteAsync(connection, transaction, $"SELECT TOP(0) {projection} INTO [dbo].[{ArchiveTable}] FROM [dbo].[tblCons];", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"ALTER TABLE [dbo].[{ArchiveTable}] ADD [ArchiveId] bigint IDENTITY(1,1) NOT NULL, [ArchiveBatchId] uniqueidentifier NOT NULL, [ArchivedAt] datetime2(3) NOT NULL, [Operation] varchar(16) NOT NULL, [Actor] nvarchar(256) NOT NULL;", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"ALTER TABLE [dbo].[{ArchiveTable}] ADD CONSTRAINT [PK_{ArchiveTable}] PRIMARY KEY CLUSTERED ([ArchiveId]);", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"CREATE INDEX [IX_{ArchiveTable}_Batch] ON [dbo].[{ArchiveTable}] ([ArchiveBatchId], [ArchiveId]);", cancellationToken).ConfigureAwait(false);
            return;
        }

        // Existing archives predate later mRemoteNG columns. Add only genuinely
        // missing source columns, inside the caller's schema transaction. A
        // required column without a source default cannot be populated for old
        // archived rows, so reject it before committing any part of the upgrade.
        var archiveColumns = await ReadColumnsForTableAsync(connection, transaction, ArchiveTable, cancellationToken).ConfigureAwait(false);
        var archiveByName = archiveColumns.ToDictionary(column => column.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var source in copied)
        {
            if (archiveByName.TryGetValue(source.Name, out var archived))
            {
                if (!CompatibleArchiveColumn(source, archived))
                    throw new InvalidDataException($"The recovery archive column '{source.Name}' is incompatible with dbo.tblCons. No schema changes were committed.");
                continue;
            }

            string sqlType;
            try { sqlType = SqlMutationProcedureInstaller.SqlType(source); }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"The recovery archive cannot safely add dbo.tblCons column '{source.Name}': {exception.Message}", exception);
            }
            if (!source.IsNullable && string.IsNullOrWhiteSpace(source.DefaultDefinition))
                throw new InvalidDataException($"The recovery archive cannot add required dbo.tblCons column '{source.Name}' because it has no default for existing archived rows. Add a compatible default or migrate the archive explicitly; no schema changes were committed.");

            string columnName = QuoteSqlName(source.Name);
            string nullability = source.IsNullable ? " NULL" : " NOT NULL";
            string defaultClause = source.DefaultDefinition is { Length: > 0 } defaultDefinition
                ? $" CONSTRAINT [{QuoteSqlName(ArchiveDefaultConstraintName(source.Name))}] DEFAULT {defaultDefinition}"
                : "";
            string withValues = !source.IsNullable && defaultClause.Length > 0 ? " WITH VALUES" : "";
            await ExecuteAsync(connection, transaction,
                $"ALTER TABLE [dbo].[{ArchiveTable}] ADD [{columnName}] {sqlType}{nullability}{defaultClause}{withValues};",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<SqlColumnSchema>> ReadColumnsForTableAsync(SqlConnection connection, SqlTransaction transaction, string tableName, CancellationToken cancellationToken)
    {
        const string sql = "SELECT c.name,ty.name,c.max_length,c.precision,c.scale,c.is_nullable,c.is_identity,dc.definition,c.collation_name,c.is_computed FROM sys.columns c JOIN sys.types ty ON c.user_type_id=ty.user_type_id LEFT JOIN sys.default_constraints dc ON dc.object_id=c.default_object_id WHERE c.object_id=OBJECT_ID(@objectName,N'U') ORDER BY c.column_id;";
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.Add(new SqlParameter("@objectName", SqlDbType.NVarChar, 256) { Value = $"dbo.{tableName}" });
        var result = new List<SqlColumnSchema>();
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), reader.GetBoolean(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetBoolean(9)));
        return result;
    }

    private static bool CompatibleArchiveColumn(SqlColumnSchema source, SqlColumnSchema archive) =>
        source.DataType.Equals(archive.DataType, StringComparison.OrdinalIgnoreCase) &&
        source.MaxLengthBytes == archive.MaxLengthBytes && source.Precision == archive.Precision &&
        source.Scale == archive.Scale && source.IsNullable == archive.IsNullable &&
        source.IsIdentity == archive.IsIdentity &&
        !archive.IsComputed &&
        (!IsCharacterColumn(source.DataType) ||
         !string.IsNullOrWhiteSpace(source.Collation) && !string.IsNullOrWhiteSpace(archive.Collation) &&
         source.Collation.Equals(archive.Collation, StringComparison.OrdinalIgnoreCase));

    private static string QuoteSqlName(string value) => value.Replace("]", "]]", StringComparison.Ordinal);

    private static string ArchiveDefaultConstraintName(string columnName)
    {
        string suffix = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(columnName)))[..10];
        string prefix = "DF_WayPointConnectionArchive_";
        int available = 128 - prefix.Length - suffix.Length - 1;
        string safeColumn = columnName.Length <= available ? columnName : columnName[..available];
        return $"{prefix}{safeColumn}_{suffix}";
    }

    private static async Task EnsureAuditTableAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (await TableExistsAsync(connection, transaction, AuditTable, cancellationToken).ConfigureAwait(false)) return;
        await ExecuteAsync(connection, transaction, $"CREATE TABLE [dbo].[{AuditTable}] ([AuditId] bigint IDENTITY(1,1) NOT NULL CONSTRAINT [PK_{AuditTable}] PRIMARY KEY, [OperationId] uniqueidentifier NOT NULL, [Operation] varchar(16) NOT NULL, [ConnectionId] uniqueidentifier NULL, [ParentId] uniqueidentifier NULL, [OccurredAt] datetime2(3) NOT NULL, [Actor] nvarchar(256) NOT NULL, [BeforeVersion] varbinary(8) NULL, [AfterVersion] varbinary(8) NULL, [ItemCount] int NOT NULL); CREATE INDEX [IX_{AuditTable}_Operation] ON [dbo].[{AuditTable}] ([OperationId], [AuditId]);", cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureVersionTableAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, transaction, VersionTable, cancellationToken).ConfigureAwait(false))
            await ExecuteAsync(connection, transaction, $"CREATE TABLE [dbo].[{VersionTable}] ([Version] int NOT NULL CONSTRAINT [PK_{VersionTable}] PRIMARY KEY, [InstalledAt] datetime2(3) NOT NULL, [InstalledBy] nvarchar(256) NOT NULL);", cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"IF NOT EXISTS (SELECT 1 FROM [dbo].[{VersionTable}] WHERE [Version]=@version) INSERT INTO [dbo].[{VersionTable}] ([Version],[InstalledAt],[InstalledBy]) VALUES (@version,SYSUTCDATETIME(),@actor);";
        command.Parameters.Add(new SqlParameter("@version", SqlDbType.Int) { Value = CurrentSchemaVersion });
        command.Parameters.Add(new SqlParameter("@actor", SqlDbType.NVarChar, 128) { Value = Environment.UserName });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureWorkspaceRevisionAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, transaction, RevisionTable, cancellationToken).ConfigureAwait(false))
            await ExecuteAsync(connection, transaction,
                $"CREATE TABLE [dbo].[{RevisionTable}] ([Id] tinyint NOT NULL CONSTRAINT [PK_{RevisionTable}] PRIMARY KEY, [Revision] bigint NOT NULL CONSTRAINT [CK_{RevisionTable}_NonNegative] CHECK ([Revision]>=0), CONSTRAINT [CK_{RevisionTable}_Singleton] CHECK ([Id]=1));",
                cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction,
            $"IF NOT EXISTS (SELECT 1 FROM [dbo].[{RevisionTable}] WHERE [Id]=1) INSERT INTO [dbo].[{RevisionTable}] ([Id],[Revision]) VALUES (1,0);",
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureWorkspaceRevisionTriggerAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, $"""
            CREATE OR ALTER TRIGGER [dbo].[{RevisionTrigger}]
            ON [dbo].[tblCons]
            AFTER INSERT, UPDATE, DELETE
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)
                BEGIN
                    UPDATE [dbo].[{RevisionTable}] SET [Revision]=[Revision]+1 WHERE [Id]=1;
                    IF @@ROWCOUNT<>1 THROW 51100, 'The WayPoint workspace revision row is missing or ambiguous.', 1;
                END;
            END;
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TableExistsAsync(SqlConnection connection, SqlTransaction transaction, string name, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CASE WHEN OBJECT_ID(@name, 'U') IS NULL THEN 0 ELSE 1 END;";
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 256) { Value = $"dbo.{name}" });
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 20;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildReadWriteConnectionString(SqlServerProfile profile, string? sessionPassword)
    {
        var builder = new SqlConnectionStringBuilder(SqlSchemaInspector.BuildConnectionString(profile, sessionPassword))
        {
            ApplicationIntent = ApplicationIntent.ReadWrite,
            ApplicationName = "WayPoint Connection Manager - schema preparation"
        };
        return builder.ConnectionString;
    }
}
