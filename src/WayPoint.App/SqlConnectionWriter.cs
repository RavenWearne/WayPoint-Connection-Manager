using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

/// <summary>Targeted mRemoteNG table mutations with rowversion checks, transactional archive, and audit.</summary>
public sealed class SqlConnectionWriter
{
    private const string ArchiveTable = "WayPointConnectionArchive";
    private const string AuditTable = "WayPointConnectionAudit";
    private const string VersionColumn = "WayPointRowVersion";
    private const int MaximumMutationSize = SqlConnectionReader.MaximumConnectionCount;
    private readonly SqlServerProfile profile;
    private readonly string? sessionPassword;
    private readonly string? mRemoteRootPassword;

    // Internal fault-injection seam for isolated transaction tests. A test can
    // commit and then throw to model a lost acknowledgement from SQL Server.
    internal static Func<SqlTransaction, CancellationToken, Task>? CommitTestHook { get; set; }

    public SqlConnectionWriter(SqlServerProfile profile, string? sessionPassword = null, string? mRemoteRootPassword = null)
    {
        this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.sessionPassword = sessionPassword;
        this.mRemoteRootPassword = mRemoteRootPassword;
    }

    public async Task<IReadOnlyList<SqlArchiveBatch>> GetRestorableArchivesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = SqlMutationProcedureInstaller.ArchiveSummaryProcedureName;
        command.CommandTimeout = 20;
        var batches = new List<SqlArchiveBatch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            batches.Add(new SqlArchiveBatch(reader.GetGuid(0), reader.GetDateTime(1), reader.GetString(2), reader.GetInt64(3))
            { SqlWorkspaceIdentity = SqlWorkspaceKey.For(profile) });
        return batches;
    }

    public Task CreateAsync(ConnectionNode node, ConnectionNode? parent, string actor, CancellationToken cancellationToken = default) =>
        CreateWithCredentialsAsync(node, parent, actor, SqlCredentialWriteInput.Empty, cancellationToken);

    internal async Task CreateWithCredentialsAsync(ConnectionNode node, ConnectionNode? parent, string actor, SqlCredentialWriteInput credentialInput, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(credentialInput);
        if (!ValidNode(node) || (parent is not null && !parent.IsFolder)) throw new ArgumentException("The connection or destination folder is invalid.");
        if (parent is not null) RequireWorkspaceNode(profile, parent);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(credentialInput.Password) || !string.IsNullOrEmpty(credentialInput.GatewayPassword))
                await VerifyCurrentRootKeyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var columns = await ReadColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            ValidateWriteSchema(columns);
            await ValidateParentAsync(connection, transaction, parent?.SqlConstantId, cancellationToken).ConfigureAwait(false);
            await ValidateCreateLimitsAsync(connection, transaction, parent?.SqlConstantId, cancellationToken).ConfigureAwait(false);
            int position = await NextPositionAsync(connection, transaction, parent?.SqlConstantId, cancellationToken).ConfigureAwait(false);
            string newConstantId = node.Id.ToString("B").ToUpperInvariant();
            if (await ConstantIdExistsAsync(connection, transaction, newConstantId, cancellationToken).ConfigureAwait(false)) throw new DBConcurrencyException("The new connection identifier already exists.");
            node.SqlInheritPassword = parent?.SqlHasEffectivePassword == true && string.IsNullOrEmpty(credentialInput.Password);
            node.SqlInheritGatewayPassword = parent?.SqlHasEffectiveGatewayPassword == true && string.IsNullOrEmpty(credentialInput.GatewayPassword);
            var values = GetValues(node, parent?.SqlConstantId, position, includeCredentialColumns: true, credentialInput: credentialInput);
            ValidateReadFieldLimits(values);
            var insertable = columns.Where(column => !column.IsIdentity && !column.IsComputed && !column.Name.Equals(VersionColumn, StringComparison.OrdinalIgnoreCase) && !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) && !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
            string[] requiredUnknown = insertable.Where(column => !values.ContainsKey(column.Name) && !column.IsNullable && column.DefaultDefinition is null).Select(column => column.Name).ToArray();
            if (requiredUnknown.Length > 0)
                throw new InvalidDataException($"This database requires unsupported fields ({string.Join(", ", requiredUnknown)}). No connection was created; add an explicit WayPoint mapping before retrying.");
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = SqlMutationProcedureInstaller.CreateProcedureName;
            command.CommandTimeout = 20;
            var valueTable = SqlMutationProcedureInstaller.BuildValuesTable(values, columns);
            command.Parameters.Add(new SqlParameter("@Values", SqlDbType.Structured)
            {
                TypeName = SqlMutationProcedureInstaller.ValuesTypeName,
                Value = valueTable
            });
            var version = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
            if (version is null || version.Length != 8) throw new DBConcurrencyException("The new connection was not written exactly once.");
            await VerifyStoredStringValuesAsync(connection, transaction, columns, newConstantId, values, cancellationToken).ConfigureAwait(false);
            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            node.SqlConstantId = newConstantId;
            node.SqlRowVersion = version.ToArray();
            node.SqlWorkspaceIdentity = SqlWorkspaceKey.For(profile);
        }
        catch (SqlException ex) when (ex.Number == 51007)
        {
            await RollbackAsync(transaction).ConfigureAwait(false);
            throw new InvalidDataException("A connection value does not fit the SQL schema or would be changed when stored. No changes were committed.", ex);
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    /// <summary>
    /// Imports a flat batch in one serializable transaction. Duplicate detection,
    /// folder resolution and inserts share the WayPoint mutation lock so other
    /// WayPoint clients cannot race the check and create duplicate rows.
    /// </summary>
    internal async Task<SqlConnectionImportResult> ImportConnectionsAsync(
        IReadOnlyList<SqlConnectionImportItem> items, ConnectionNode? destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count is 0 or > WayPointConnectionImportFile.MaximumRecords)
            throw new ArgumentException("The import batch is empty or exceeds the supported record limit.", nameof(items));
        if (destination is not null)
        {
            if (!destination.IsFolder) throw new ArgumentException("The import destination must be a folder.", nameof(destination));
            RequireWorkspaceNode(profile, destination);
        }
        foreach (var item in items)
        {
            if (item is null || item.Node is null || !ValidNode(item.Node) || item.Node.IsFolder ||
                (item.Password?.Length ?? 0) > 16_384 || item.FolderPath.Count > SqlConnectionReader.MaximumHierarchyDepth ||
                item.FolderPath.Any(segment => !ValidImportFolderName(segment)))
                throw new InvalidDataException("The import contains an invalid connection or folder path.");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (items.Any(item => !string.IsNullOrEmpty(item.Password)))
                await VerifyCurrentRootKeyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

            var columns = await ReadColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            ValidateWriteSchema(columns);
            await ValidateParentAsync(connection, transaction, destination?.SqlConstantId, cancellationToken).ConfigureAwait(false);

            var duplicateKeys = new HashSet<SqlImportIdentity>(SqlImportIdentityComparer.Instance);
            var foldersByParentAndName = new Dictionary<SqlImportFolderKey, List<string>>(SqlImportFolderKeyComparer.Instance);
            string domainExpression = columns.FirstOrDefault(column => column.Name.Equals("DomainName", StringComparison.OrdinalIgnoreCase)) is { } domainColumn
                ? $"[{domainColumn.Name.Replace("]", "]]", StringComparison.Ordinal)}]"
                : "CAST(N'' AS nvarchar(256))";
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandTimeout = 30;
                read.CommandText = $"SELECT [ConstantID],[ParentID],[Name],[Type],[Hostname],[Protocol],[Port],[Username],{domainExpression} FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK);";
                // Duplicate detection reads selected values out of ordinal order (for example,
                // Hostname after Port). SequentialAccess rejects those reads on SqlClient.
                await using var reader = await read.ExecuteReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    string id = ReadSqlText(reader, 0);
                    string parentId = NormalizeSqlParentId(ReadSqlText(reader, 1));
                    string name = ReadSqlText(reader, 2);
                    string type = ReadSqlText(reader, 3);
                    if (type.Equals("Container", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = new SqlImportFolderKey(parentId, name.Trim());
                        if (!foldersByParentAndName.TryGetValue(key, out var ids)) foldersByParentAndName.Add(key, ids = []);
                        ids.Add(id);
                    }
                    else if (type.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                    {
                        string protocol = NormalizeImportProtocol(ReadSqlText(reader, 5));
                        int port = reader.IsDBNull(6) ? DefaultPort(protocol) : Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture);
                        if (port <= 0) port = DefaultPort(protocol);
                        duplicateKeys.Add(new SqlImportIdentity(name.Trim(), protocol, ReadSqlText(reader, 4).Trim(), port,
                            ReadSqlText(reader, 7).Trim(), protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase) ? ReadSqlText(reader, 8).Trim() : ""));
                    }
                }
            }

            int importedCount = 0;
            int skippedCount = 0;
            int createdFolders = 0;
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidateIdentity = SqlImportIdentity.From(item.Node);
                if (!duplicateKeys.Add(candidateIdentity))
                {
                    skippedCount++;
                    continue;
                }

                string? parentId = destination?.SqlConstantId;
                foreach (string segment in item.FolderPath)
                {
                    var folderKey = new SqlImportFolderKey(NormalizeSqlParentId(parentId), segment.Trim());
                    if (foldersByParentAndName.TryGetValue(folderKey, out var matches))
                    {
                        if (matches.Count != 1)
                            throw new DBConcurrencyException("The import path matches more than one SQL folder with the same name. Rename or move the duplicate folders, refresh, and retry the import.");
                        parentId = matches[0];
                        continue;
                    }

                    var folder = new ConnectionNode { Name = segment.Trim(), Protocol = "Folder", RdpOptions = new(), InheritPort = true, InheritUsername = true };
                    string newFolderId = await InsertImportedRowAsync(connection, transaction, columns, folder, parentId, SqlCredentialWriteInput.Empty, cancellationToken).ConfigureAwait(false);
                    parentId = newFolderId;
                    foldersByParentAndName.Add(folderKey, [newFolderId]);
                    createdFolders++;
                }

                await InsertImportedRowAsync(connection, transaction, columns, item.Node, parentId,
                    new SqlCredentialWriteInput(item.Password, null), cancellationToken).ConfigureAwait(false);
                importedCount++;
            }

            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return new SqlConnectionImportResult(importedCount, skippedCount, createdFolders);
        }
        catch (SqlException ex) when (ex.Number == 51007)
        {
            await RollbackAsync(transaction).ConfigureAwait(false);
            throw new InvalidDataException("An imported connection value does not fit the SQL schema or would be changed when stored. The complete import was rolled back.", ex);
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    private async Task<string> InsertImportedRowAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> columns, ConnectionNode node, string? parentId,
        SqlCredentialWriteInput credentialInput, CancellationToken cancellationToken)
    {
        if (!ValidNode(node)) throw new InvalidDataException("The import contains a connection or folder value that is not supported.");
        await ValidateParentAsync(connection, transaction, parentId, cancellationToken).ConfigureAwait(false);
        await ValidateCreateLimitsAsync(connection, transaction, parentId, cancellationToken).ConfigureAwait(false);
        int position = await NextPositionAsync(connection, transaction, parentId, cancellationToken).ConfigureAwait(false);
        string constantId = node.Id.ToString("B").ToUpperInvariant();
        if (await ConstantIdExistsAsync(connection, transaction, constantId, cancellationToken).ConfigureAwait(false))
            throw new DBConcurrencyException("A generated import identifier already exists. The import was rolled back; retry it.");

        node.SqlInheritPassword = false;
        node.SqlInheritGatewayPassword = false;
        var values = GetValues(node, parentId, position, includeCredentialColumns: true, credentialInput: credentialInput);
        ValidateReadFieldLimits(values);
        var insertable = columns.Where(column => !column.IsIdentity && !column.IsComputed && !column.Name.Equals(VersionColumn, StringComparison.OrdinalIgnoreCase) && !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) && !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
        string[] requiredUnknown = insertable.Where(column => !values.ContainsKey(column.Name) && !column.IsNullable && column.DefaultDefinition is null).Select(column => column.Name).ToArray();
        if (requiredUnknown.Length > 0)
            throw new InvalidDataException($"This database requires unsupported fields ({string.Join(", ", requiredUnknown)}). No import changes were committed.");

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = SqlMutationProcedureInstaller.CreateProcedureName;
        command.CommandTimeout = 30;
        command.Parameters.Add(new SqlParameter("@Values", SqlDbType.Structured)
        {
            TypeName = SqlMutationProcedureInstaller.ValuesTypeName,
            Value = SqlMutationProcedureInstaller.BuildValuesTable(values, columns)
        });
        var version = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
        if (version is not { Length: 8 }) throw new DBConcurrencyException("An imported row was not written exactly once. The complete import was rolled back.");
        await VerifyStoredStringValuesAsync(connection, transaction, columns, constantId, values, cancellationToken).ConfigureAwait(false);
        node.SqlConstantId = constantId;
        node.SqlRowVersion = version.ToArray();
        node.SqlWorkspaceIdentity = SqlWorkspaceKey.For(profile);
        return constantId;
    }

    private static bool ValidImportFolderName(string value) => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 256 &&
        value.Trim() is not "." and not ".." && !value.Any(char.IsControl) && !value.Contains('/') && !value.Contains('\\') && !value.Contains(':');

    private static string NormalizeImportProtocol(string value) => value.Trim().Equals("SSH2", StringComparison.OrdinalIgnoreCase)
        ? "SSH"
        : LocalConnectionRepository.NormalizeProtocol(value);

    private static string ReadSqlText(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal)
        ? ""
        : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture) ?? "";

    private static string NormalizeSqlParentId(string? value) => string.IsNullOrWhiteSpace(value) || value == "0" ? "" : value.Trim();

    public async Task UpdateAsync(ConnectionNode node, string actor, CancellationToken cancellationToken = default)
        => await UpdateWithCredentialsAsync(node, actor, SqlCredentialWriteInput.Empty, cancellationToken).ConfigureAwait(false);

    internal async Task UpdateWithCredentialsAsync(ConnectionNode node, string actor, SqlCredentialWriteInput credentialInput, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(credentialInput);
        RequireWorkspaceNode(profile, node);
        RequireVersion(node);
        if (!ValidNode(node)) throw new ArgumentException("The connection properties are invalid.");
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if ((credentialInput.UpdatePassword && !string.IsNullOrEmpty(credentialInput.Password)) ||
                (credentialInput.UpdateGatewayPassword && !string.IsNullOrEmpty(credentialInput.GatewayPassword)))
                await VerifyCurrentRootKeyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var columns = await ReadColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            ValidateWriteSchema(columns);
            var values = GetValues(node, null, null, includeCredentialColumns: false, omitCredentialColumns: true);
            var original = node.SqlOriginalNode;
            if (original is not null)
            {
                var before = GetValues(original, null, null, includeCredentialColumns: false, omitCredentialColumns: true);
                foreach (var key in values.Keys.ToArray())
                    if (before.TryGetValue(key, out var previous) && Equals(values[key], previous)) values.Remove(key);
            }
            if (credentialInput.UpdatePassword || credentialInput.UpdateGatewayPassword)
            {
                using var credentialCrypto =
                    (credentialInput.UpdatePassword && !string.IsNullOrEmpty(credentialInput.Password) ||
                     credentialInput.UpdateGatewayPassword && !string.IsNullOrEmpty(credentialInput.GatewayPassword))
                        ? MRemoteNgSqlCredentialCrypto.CreateWriteContext(mRemoteRootPassword)
                        : null;
                if (credentialInput.UpdatePassword)
                    values["Password"] = EncryptCredential(credentialInput.Password, credentialCrypto, node.Id, "Password");
                if (credentialInput.UpdateGatewayPassword)
                    values["RDGatewayPassword"] = EncryptCredential(credentialInput.GatewayPassword, credentialCrypto, node.Id, "RDGatewayPassword");
            }
            values.Remove("ParentID");
            values.Remove("PositionID");
            values.Remove("ConstantID");
            values.Remove("Type");
            values.Remove("LastChange");
            ValidateReadFieldLimits(values);
            string[] updates = values.Keys.Where(name => columns.Any(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (updates.Length == 0) { await CommitAsync(transaction, cancellationToken).ConfigureAwait(false); return; }
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = SqlMutationProcedureInstaller.UpdateProcedureName;
            command.CommandTimeout = 20;
            command.Parameters.Add(new SqlParameter("@ConstantId", SqlDbType.VarChar, 128) { Value = node.SqlConstantId! });
            command.Parameters.Add(new SqlParameter("@ExpectedVersion", SqlDbType.Binary, 8) { Value = node.SqlRowVersion! });
            command.Parameters.Add(new SqlParameter("@Values", SqlDbType.Structured)
            {
                TypeName = SqlMutationProcedureInstaller.ValuesTypeName,
                Value = SqlMutationProcedureInstaller.BuildValuesTable(values, columns, updates.ToHashSet(StringComparer.OrdinalIgnoreCase))
            });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new DBConcurrencyException("This connection changed in the database. Refresh the SQL tree and retry.");
            var oldVersion = (byte[])reader.GetValue(0);
            var newVersion = (byte[])reader.GetValue(1);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new DBConcurrencyException("The connection identifier is ambiguous; the update was rolled back.");
            await reader.CloseAsync().ConfigureAwait(false);
            await VerifyStoredStringValuesAsync(connection, transaction, columns, node.SqlConstantId!,
                values.Where(value => updates.Contains(value.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(value => value.Key, value => value.Value, StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            node.SqlRowVersion = newVersion;
        }
        catch (SqlException ex) when (ex.Number == 51013)
        {
            await RollbackAsync(transaction).ConfigureAwait(false);
            throw new DBConcurrencyException("This connection changed in the database. Refresh the SQL tree and retry.", ex);
        }
        catch (SqlException ex) when (ex.Number == 51007)
        {
            await RollbackAsync(transaction).ConfigureAwait(false);
            throw new InvalidDataException("A connection value does not fit the SQL schema or would be changed when stored. No changes were committed.", ex);
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    public async Task MoveAsync(ConnectionNode node, ConnectionNode? destination, int position, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        RequireWorkspaceNode(profile, node);
        if (destination is not null) RequireWorkspaceNode(profile, destination);
        RequireVersion(node);
        if (position < 0 || (destination is not null && !destination.IsFolder) || (destination is not null && destination.Id == node.Id)) throw new ArgumentException("The destination is invalid.");
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await ValidateParentAsync(connection, transaction, destination?.SqlConstantId, cancellationToken).ConfigureAwait(false);
            if (node.IsFolder && destination is not null && await IsDescendantAsync(connection, transaction, node.SqlConstantId!, destination.SqlConstantId!, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("A folder cannot be moved inside itself or one of its descendants.");
            var selected = await ReadCurrentNodeVersionAsync(connection, transaction, node.SqlConstantId!, cancellationToken).ConfigureAwait(false)
                ?? throw new DBConcurrencyException("This connection no longer exists in the database.");
            if (!selected.Version.AsSpan().SequenceEqual(node.SqlRowVersion)) throw new DBConcurrencyException("This connection changed in the database. Refresh the SQL tree and retry.");
            await ValidateMoveDepthAsync(connection, transaction, node.SqlConstantId!, destination?.SqlConstantId, cancellationToken).ConfigureAwait(false);
            var sourceSiblings = await ReadSiblingsAsync(connection, transaction, selected.ParentId, cancellationToken).ConfigureAwait(false);
            var destinationParentId = destination?.SqlConstantId;
            var targetSiblings = SameParent(selected.ParentId, destinationParentId)
                ? sourceSiblings
                : await ReadSiblingsAsync(connection, transaction, destinationParentId, cancellationToken).ConfigureAwait(false);
            sourceSiblings.RemoveAll(sibling => sibling.ConstantId.Equals(node.SqlConstantId, StringComparison.OrdinalIgnoreCase));
            targetSiblings.RemoveAll(sibling => sibling.ConstantId.Equals(node.SqlConstantId, StringComparison.OrdinalIgnoreCase));
            int insertionIndex = Math.Min(position, targetSiblings.Count);
            var moved = selected;
            targetSiblings.Insert(insertionIndex, moved);
            var changes = new List<(SqlSibling Row, int Position, string? Parent)>();
            if (ReferenceEquals(sourceSiblings, targetSiblings))
                changes.AddRange(targetSiblings.Select((row, index) => (row, index,
                    row.ConstantId.Equals(node.SqlConstantId, StringComparison.OrdinalIgnoreCase) ? destinationParentId : row.ParentId)));
            else
            {
                changes.AddRange(sourceSiblings.Select((row, index) => (row, index, selected.ParentId)));
                changes.AddRange(targetSiblings.Select((row, index) => (row, index, destinationParentId)));
            }
            bool hasChanges = changes.Any(change => change.Row.Position != change.Position ||
                !string.Equals(change.Row.ParentId, change.Parent, StringComparison.OrdinalIgnoreCase));
            byte[] newNodeVersion = node.SqlRowVersion!;
            if (hasChanges)
            {
                var moveRows = new DataTable();
                moveRows.Columns.Add("ConstantID", typeof(string));
                moveRows.Columns.Add("ParentID", typeof(string));
                moveRows.Columns.Add("PositionID", typeof(int));
                moveRows.Columns.Add("ExpectedVersion", typeof(byte[]));
                foreach (var change in changes)
                    moveRows.Rows.Add(change.Row.ConstantId, (object?)change.Parent ?? DBNull.Value, change.Position, change.Row.Version);

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = SqlMutationProcedureInstaller.MoveProcedureName;
                command.CommandTimeout = 20;
                command.Parameters.Add(new SqlParameter("@MovedId", SqlDbType.VarChar, 128) { Value = node.SqlConstantId! });
                command.Parameters.Add(new SqlParameter("@DestinationId", SqlDbType.VarChar, 128) { Value = (object?)destination?.SqlConstantId ?? DBNull.Value });
                command.Parameters.Add(new SqlParameter("@Changes", SqlDbType.Structured)
                {
                    TypeName = SqlMutationProcedureInstaller.MoveTypeName,
                    Value = moveRows
                });
                try { newNodeVersion = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[] ?? throw new DBConcurrencyException("The move did not return the moved connection's new rowversion."); }
                catch (SqlException ex) when (ex.Number is 51032 or 51033 or 51034)
                { throw new DBConcurrencyException("A connection or destination changed while the move was being saved. Refresh the SQL tree and retry.", ex); }
            }
            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            node.SqlRowVersion = newNodeVersion;
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    public async Task<bool> SortAlphanumericallyAsync(IReadOnlyList<ConnectionNode> roots, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var plan = ConnectionTreeSorter.CreatePlan(roots);
        if (!plan.NeedsSorting) return false;

        var sqlIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in plan.Nodes)
        {
            RequireWorkspaceNode(profile, node);
            RequireVersion(node);
            if (!Guid.TryParse(node.SqlConstantId, out var parsedId) || parsedId != node.Id || !sqlIds.Add(node.SqlConstantId!))
                throw new InvalidDataException("The SQL tree contains an invalid or duplicate database identifier. Refresh the tree before sorting.");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            foreach (var group in plan.Groups.Where(group => group.NeedsSorting))
            {
                string? parentId = group.Parent?.SqlConstantId;
                if (group.Parent is not null)
                {
                    RequireWorkspaceNode(profile, group.Parent);
                    RequireVersion(group.Parent);
                }

                var databaseSiblings = await ReadSiblingsAsync(connection, transaction, parentId, cancellationToken).ConfigureAwait(false);
                if (databaseSiblings.Count != group.CurrentOrder.Count)
                    throw new DBConcurrencyException("A folder's contents changed in SQL. Refresh the tree before sorting.");

                var databaseById = databaseSiblings.ToDictionary(row => row.ConstantId, StringComparer.OrdinalIgnoreCase);
                foreach (var node in group.CurrentOrder)
                {
                    if (!databaseById.TryGetValue(node.SqlConstantId!, out var databaseRow) ||
                        !databaseRow.Version.AsSpan().SequenceEqual(node.SqlRowVersion) ||
                        !string.Equals(databaseRow.ParentId, node.SqlParentId, StringComparison.OrdinalIgnoreCase) ||
                        (group.Parent is null ? !IsRootParent(databaseRow.ParentId) :
                            !string.Equals(databaseRow.ParentId, parentId, StringComparison.OrdinalIgnoreCase)))
                        throw new DBConcurrencyException("A connection or folder changed in SQL. Refresh the tree before sorting.");
                }

                var moveRows = new DataTable();
                moveRows.Columns.Add("ConstantID", typeof(string));
                moveRows.Columns.Add("ParentID", typeof(string));
                moveRows.Columns.Add("PositionID", typeof(int));
                moveRows.Columns.Add("ExpectedVersion", typeof(byte[]));
                ConnectionNode? movedNode = null;
                for (int position = 0; position < group.SortedOrder.Count; position++)
                {
                    var node = group.SortedOrder[position];
                    var current = databaseById[node.SqlConstantId!];
                    moveRows.Rows.Add(current.ConstantId, (object?)current.ParentId ?? DBNull.Value, position, current.Version);
                    if (movedNode is null && current.Position != position) movedNode = node;
                }

                // A differing order must imply at least one changed PositionID.
                // Keep this explicit so the installed move procedure can return
                // the new rowversion for a row it actually updated.
                if (movedNode is null)
                    throw new DBConcurrencyException("The SQL sibling positions no longer match the loaded tree. Refresh and retry the sort.");
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = SqlMutationProcedureInstaller.MoveProcedureName;
                command.CommandTimeout = 30;
                command.Parameters.Add(new SqlParameter("@MovedId", SqlDbType.VarChar, 128) { Value = movedNode.SqlConstantId! });
                command.Parameters.Add(new SqlParameter("@DestinationId", SqlDbType.VarChar, 128) { Value = (object?)parentId ?? DBNull.Value });
                command.Parameters.Add(new SqlParameter("@Changes", SqlDbType.Structured)
                {
                    TypeName = SqlMutationProcedureInstaller.MoveTypeName,
                    Value = moveRows
                });
                try
                {
                    _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[]
                        ?? throw new DBConcurrencyException("The SQL sort did not return the updated rowversion. No changes were committed.");
                }
                catch (SqlException ex) when (ex.Number is >= 51032 and <= 51043)
                {
                    throw new DBConcurrencyException("The SQL connection tree changed or could not be safely reordered. Refresh the tree and retry; no changes were committed.", ex);
                }
            }

            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    /// <summary>Archives an explicit set of leaf connections atomically with rowversion checks.</summary>
    internal async Task<Guid> DeleteConnectionsAsync(
        IReadOnlyList<ConnectionNode> connections,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connections);
        if (connections.Count is 0 or > MaximumMutationSize)
            throw new InvalidOperationException("The duplicate cleanup exceeds the safe item limit.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ConnectionNode node in connections)
        {
            if (node is null || node.IsFolder) throw new InvalidDataException("Duplicate cleanup can only target connection records.");
            RequireWorkspaceNode(profile, node);
            RequireVersion(node);
            if (!ids.Add(node.SqlConstantId!))
                throw new InvalidDataException("Duplicate cleanup contains the same database record more than once.");
        }

        Guid batch = Guid.NewGuid();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var columns = await ReadColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            ValidateWriteSchema(columns);

            foreach (ConnectionNode node in connections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = await ReadCurrentNodeVersionAsync(connection, transaction, node.SqlConstantId!, cancellationToken).ConfigureAwait(false);
                if (current is null || !current.Version.AsSpan().SequenceEqual(node.SqlRowVersion))
                    throw new DBConcurrencyException("A connection changed or disappeared during duplicate cleanup. Refresh the tree and run the check again; no changes were committed.");

                await using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandType = CommandType.StoredProcedure;
                delete.CommandText = SqlMutationProcedureInstaller.DeleteProcedureName;
                delete.CommandTimeout = 30;
                delete.Parameters.Add(new SqlParameter("@ConstantId", SqlDbType.VarChar, 128) { Value = node.SqlConstantId! });
                delete.Parameters.Add(new SqlParameter("@ExpectedVersion", SqlDbType.Binary, 8) { Value = node.SqlRowVersion! });
                delete.Parameters.Add(new SqlParameter("@ArchiveBatchId", SqlDbType.UniqueIdentifier) { Value = batch });
                try { await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
                catch (SqlException ex) when (ex.Number is 51022 or 51023)
                {
                    throw new DBConcurrencyException("A duplicate connection changed or gained child rows before deletion. Refresh the tree and run the check again; no changes were committed.", ex);
                }
            }

            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return batch;
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    public async Task<Guid> DeleteSubtreeAsync(ConnectionNode selected, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var nodes = Flatten(selected).ToArray();
        if (nodes.Length is 0 or > MaximumMutationSize) throw new InvalidOperationException("The selected deletion exceeds the safe item limit.");
        foreach (var node in nodes)
        {
            RequireWorkspaceNode(profile, node);
            RequireVersion(node);
        }
        Guid batch = Guid.NewGuid();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var columns = await ReadColumnsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            ValidateWriteSchema(columns);
            var actual = await ReadSubtreeIdsAsync(connection, transaction, selected.SqlConstantId!, cancellationToken).ConfigureAwait(false);
            var expected = nodes.Select(node => node.SqlConstantId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!actual.SetEquals(expected)) throw new DBConcurrencyException("The folder contents changed in the database. Refresh the tree before deleting it.");
            var values = new DataTable();
            values.Columns.Add("ConstantID", typeof(string));
            values.Columns.Add("ExpectedVersion", typeof(byte[]));
            foreach (var node in nodes)
                values.Rows.Add(node.SqlConstantId!, node.SqlRowVersion!);
            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandType = CommandType.StoredProcedure;
                delete.CommandText = SqlMutationProcedureInstaller.DeleteBatchProcedureName;
                delete.CommandTimeout = 60;
                delete.Parameters.Add(new SqlParameter("@RootId", SqlDbType.VarChar, 128) { Value = selected.SqlConstantId! });
                delete.Parameters.Add(new SqlParameter("@ArchiveBatchId", SqlDbType.UniqueIdentifier) { Value = batch });
                delete.Parameters.Add(new SqlParameter("@Connections", SqlDbType.Structured)
                {
                    TypeName = SqlMutationProcedureInstaller.DeleteBatchTypeName,
                    Value = values
                });
                try { await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
                catch (SqlException ex) when (ex.Number == 51022)
                { throw new DBConcurrencyException("The selected subtree or one of its rows changed before deletion. Refresh and retry; no changes were committed.", ex); }
            }
            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return batch;
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    public Task<int> RestoreAsync(SqlArchiveBatch archiveBatch, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archiveBatch);
        RequireWorkspaceIdentity(profile, archiveBatch.SqlWorkspaceIdentity);
        return RestoreAsync(archiveBatch.Id, actor, cancellationToken);
    }

    internal async Task<int> RestoreAsync(Guid archiveBatchId, string actor, CancellationToken cancellationToken = default)
    {
        if (archiveBatchId == Guid.Empty) throw new ArgumentException("An archive batch is required.", nameof(archiveBatchId));
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await using var restore = connection.CreateCommand();
            restore.Transaction = transaction;
            restore.CommandText = SqlMutationProcedureInstaller.RestoreProcedureName;
            restore.CommandType = CommandType.StoredProcedure;
            restore.CommandTimeout = 30;
            restore.Parameters.Add(new SqlParameter("@ArchiveBatchId", SqlDbType.UniqueIdentifier) { Value = archiveBatchId });
            int restored;
            try { restored = Convert.ToInt32(await restore.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture); }
            catch (SqlException ex) when (ex.Number is >= 51050 and <= 51060)
            {
                if (ex.Number is 51056 or 51057) throw new DBConcurrencyException(ex.Message, ex);
                if (ex.Number == 51058) throw new InvalidDataException(ex.Message, ex);
                throw new InvalidOperationException(ex.Message, ex);
            }
            if (restored < 1 || restored > MaximumMutationSize) throw new DBConcurrencyException("The archive batch was not restored within the supported limits.");
            await CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return restored;
        }
        catch { await RollbackAsync(transaction).ConfigureAwait(false); throw; }
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (!await new SqlWorkspaceSchemaManager().IsReadyAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("This database does not meet WayPoint's safe-write requirements. Connect in read-only mode until the required safeguards are present.");
        var builder = new SqlConnectionStringBuilder(SqlSchemaInspector.BuildConnectionString(profile, sessionPassword))
        {
            ApplicationIntent = ApplicationIntent.ReadWrite,
            ApplicationName = "WayPoint Connection Manager - targeted SQL writes"
        };
        var connection = new SqlConnection(builder.ConnectionString);
        try { await connection.OpenAsync(cancellationToken).ConfigureAwait(false); return connection; }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static async Task LockAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DECLARE @result int; EXEC @result=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=8000; SELECT @result;";
        command.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = "WayPoint.SqlConnectionMutations" });
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) < 0) throw new TimeoutException("Another WayPoint user is changing this connection tree.");
    }

    private async Task VerifyCurrentRootKeyAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mRemoteRootPassword))
            throw new InvalidOperationException("Unlock the mRemoteNG connection-list key before saving a SQL credential. No changes were committed.");

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 8;
        command.CommandText = "SELECT [Protected] FROM [dbo].[tblRoot] WITH (UPDLOCK,HOLDLOCK);";
        var markers = new List<string>(2);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0))
                    throw new InvalidDataException("The SQL connection-list key marker is invalid. No credential was changed.");
                markers.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "");
                if (markers.Count > 1)
                    throw new InvalidDataException("The SQL workspace has multiple connection-list key markers. No credential was changed.");
            }
        }

        if (markers.Count != 1)
            throw new InvalidDataException("The SQL workspace does not have exactly one connection-list key marker. No credential was changed.");
        if (!MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(markers[0], mRemoteRootPassword))
            throw new InvalidOperationException("The SQL connection-list key changed or no longer matches this database. Reconnect with the current key before saving credentials; no changes were committed.");
    }

    private static async Task<IReadOnlyList<SqlColumnSchema>> ReadColumnsAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        const string sql = "SELECT c.name,ty.name,c.max_length,c.precision,c.scale,c.is_nullable,c.is_identity,dc.definition,c.collation_name,c.is_computed FROM sys.columns c JOIN sys.types ty ON c.user_type_id=ty.user_type_id LEFT JOIN sys.default_constraints dc ON dc.object_id=c.default_object_id WHERE c.object_id=OBJECT_ID(N'dbo.tblCons') ORDER BY c.column_id;";
        await using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        var result = new List<SqlColumnSchema>(); await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4), reader.GetBoolean(5), reader.GetBoolean(6),
            reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetBoolean(9)));
        return result;
    }

    private static void ValidateWriteSchema(IReadOnlyList<SqlColumnSchema> columns)
    {
        if (!columns.Any(column => column.Name.Equals(VersionColumn, StringComparison.OrdinalIgnoreCase) && column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The SQL rowversion safeguard is missing.");
        var mappedFields = GetWriteFieldNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] computedFields = columns.Where(column => column.IsComputed && mappedFields.Contains(column.Name))
            .Select(column => column.Name).ToArray();
        if (computedFields.Length > 0)
            throw new InvalidDataException($"The SQL connection table contains computed fields that WayPoint must write ({string.Join(", ", computedFields)}). No connection changes were made.");
        foreach (var required in new[] { "ConstantID", "ParentID", "PositionID", "LastChange", "Name", "Type", "Hostname", "Protocol", "Port", "Username" })
            if (!columns.Any(column => column.Name.Equals(required, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException($"The mRemoteNG table is missing required column {required}.");
    }

    internal Dictionary<string, object?> GetValues(ConnectionNode node, string? parentId, int? position, bool includeCredentialColumns, bool omitCredentialColumns = false, SqlCredentialWriteInput? credentialInput = null)
    {
        bool hasCredentialValues = includeCredentialColumns
            ? !string.IsNullOrEmpty(credentialInput?.Password) || !string.IsNullOrEmpty(credentialInput?.GatewayPassword)
            : !omitCredentialColumns && (!string.IsNullOrEmpty(credentialInput?.Password) || !string.IsNullOrEmpty(credentialInput?.GatewayPassword));
        using var credentialCrypto = hasCredentialValues ? MRemoteNgSqlCredentialCrypto.CreateWriteContext(mRemoteRootPassword) : null;
        var options = node.IsFolder ? node.DefaultRdpOptions ?? node.RdpOptions : node.RdpOptions;
        string resolution = options.SmartSizing ? "SmartSize" : options.DesktopWidth > 0 ? $"Res{options.DesktopWidth}x{options.DesktopHeight}" : "FitToWindow";
        string sound = options.AudioRedirection switch { RdpAudioRedirection.Disabled => "DoNotPlay", RdpAudioRedirection.PlayOnRemote => "LeaveAtRemote", _ => "PlayOnLocal" };
        string gateway = options.GatewayUsage switch { RdpGatewayUsageMethod.Always => "Always", RdpGatewayUsageMethod.Detect => "Detect", _ => "Never" };
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["WayPointOptions"] = SqlExtraOptions.Serialize(node),
            ["ConstantID"] = node.Id.ToString("B").ToUpperInvariant(), ["ParentID"] = parentId, ["PositionID"] = position ?? 0,
            ["LastChange"] = DateTime.UtcNow, ["Name"] = node.Name.Trim(), ["Type"] = node.IsFolder ? "Container" : "Connection",
            // These fields belong to mRemoteNG's wider record model and are not
            // exposed by WayPoint. Set the documented mRemoteNG v1 defaults so a
            // fresh compatible table does not need an existing row to clone.
            ["Icon"] = "mRemoteNG", ["Panel"] = "General", ["ConnectToConsole"] = false,
            ["ICAEncryptionStrength"] = "EncrBasic", ["RDPAuthenticationLevel"] = RdpOptionChoices.ToMRemoteServerAuthentication(options.ServerAuthenticationLevel),
            ["RDPMinutesToIdleTimeout"] = 0, ["RDPAlertIdleTimeout"] = false,
            ["AutomaticResize"] = true, ["CacheBitmaps"] = false, ["DisplayWallpaper"] = false,
            ["DisplayThemes"] = false, ["EnableFontSmoothing"] = false, ["EnableDesktopComposition"] = false,
            ["RedirectKeys"] = false, ["RedirectPorts"] = false, ["RedirectSmartCards"] = false,
            ["SoundQuality"] = "Dynamic", ["Connected"] = false,
            ["RenderingEngine"] = "IE", ["ExtApp"] = "", ["PuttySession"] = "Default Settings",
            ["PreExtApp"] = "", ["PostExtApp"] = "", ["MacAddress"] = "", ["UserField"] = "",
            ["LoadBalanceInfo"] = "", ["VNCCompression"] = "CompNone", ["VNCEncoding"] = "EncHextile",
            ["VNCAuthMode"] = "AuthVNC", ["VNCProxyType"] = "ProxyNone", ["VNCProxyIP"] = "",
            ["VNCProxyPort"] = 0, ["VNCProxyUsername"] = "", ["VNCColors"] = "ColNormal",
            ["VNCSmartSizeMode"] = "SmartSAspect", ["VNCViewOnly"] = false,
            ["InheritCacheBitmaps"] = false, ["InheritDescription"] = false,
            ["InheritDisplayThemes"] = false, ["InheritDisplayWallpaper"] = false,
            ["InheritEnableFontSmoothing"] = false, ["InheritEnableDesktopComposition"] = false,
            ["InheritIcon"] = false, ["InheritPanel"] = false, ["InheritProtocol"] = false,
            ["InheritPuttySession"] = false, ["InheritRedirectKeys"] = false,
            ["InheritRedirectPorts"] = false, ["InheritRedirectSmartCards"] = false,
            ["InheritSoundQuality"] = false, ["InheritUseConsoleSession"] = false,
            ["InheritRenderingEngine"] = false, ["InheritICAEncryptionStrength"] = false,
            ["InheritRDPAuthenticationLevel"] = node.InheritRdpOptions || node.InheritRdpSecurity, ["InheritRDPMinutesToIdleTimeout"] = false,
            ["InheritRDPAlertIdleTimeout"] = false, ["InheritPreExtApp"] = false,
            ["InheritPostExtApp"] = false, ["InheritMacAddress"] = false,
            ["InheritUserField"] = false, ["InheritExtApp"] = false,
            ["InheritVNCCompression"] = false, ["InheritVNCEncoding"] = false,
            ["InheritVNCAuthMode"] = false, ["InheritVNCProxyType"] = false,
            ["InheritVNCProxyIP"] = false, ["InheritVNCProxyPort"] = false,
            ["InheritVNCProxyUsername"] = false, ["InheritVNCColors"] = false,
            ["InheritVNCSmartSizeMode"] = false, ["InheritVNCViewOnly"] = false,
            ["Expanded"] = node.IsFolder && node.IsExpanded, ["Description"] = node.Notes, ["Hostname"] = node.IsFolder ? "" : node.Host,
            ["Protocol"] = node.IsFolder ? "RDP" : node.Protocol, ["Port"] = node.IsFolder ? node.DefaultPort ?? 3389 : node.Port ?? DefaultPort(node.Protocol),
            ["Username"] = node.IsFolder ? node.DefaultUsername : node.Username, ["DomainName"] = options.Domain,
            ["Colors"] = $"{options.ColorDepth}Colors", ["Resolution"] = resolution,
            ["RedirectDiskDrives"] = options.RedirectDrives, ["RedirectPrinters"] = options.RedirectPrinters,
            ["RedirectClipboard"] = options.RedirectClipboard, ["RedirectSound"] = sound,
            ["RedirectAudioCapture"] = options.RedirectMicrophone, ["UseCredSsp"] = options.EnableNetworkLevelAuthentication,
            ["RDGatewayUsageMethod"] = gateway, ["RDGatewayHostname"] = options.GatewayHost,
            ["RDGatewayUsername"] = options.GatewayUsername, ["RDGatewayDomain"] = options.GatewayDomain,
            ["RDGatewayUseConnectionCredentials"] = options.UseConnectionCredentials ? "Yes" : "No",
            ["InheritPort"] = node.InheritPort, ["InheritUsername"] = node.InheritUsername,
            ["InheritDomain"] = node.InheritRdpOptions || node.InheritRdpDomain, ["InheritResolution"] = node.InheritRdpOptions || node.InheritRdpDisplay,
            ["InheritColors"] = node.InheritRdpOptions || node.InheritRdpColorDepth,
            ["InheritRedirectDiskDrives"] = node.InheritRdpOptions || node.InheritRdpRedirection,
            ["InheritRedirectPrinters"] = node.InheritRdpOptions || node.InheritRdpRedirection,
            ["InheritRedirectClipboard"] = node.InheritRdpOptions || node.InheritRdpRedirection,
            ["InheritRedirectSound"] = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpAudioOutput,
            ["InheritRedirectAudioCapture"] = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpMicrophone,
            ["InheritUseCredSsp"] = node.InheritRdpOptions || node.InheritRdpSecurity,
            ["InheritRDGatewayUsageMethod"] = node.InheritRdpOptions || node.InheritRdpGateway,
            ["InheritRDGatewayHostname"] = node.InheritRdpOptions || node.InheritRdpGateway,
            ["InheritRDGatewayUsername"] = node.InheritRdpOptions || node.InheritRdpGateway,
            ["InheritRDGatewayDomain"] = node.InheritRdpOptions || node.InheritRdpGateway,
            ["InheritRDGatewayUseConnectionCredentials"] = node.InheritRdpOptions || node.InheritRdpGateway
        };
        if (node.SqlInheritanceFlags is not null && node.SqlOriginalInheritanceGroups is not null)
        {
            var groups = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["Domain"] = node.InheritRdpDomain, ["Display"] = node.InheritRdpDisplay, ["Colors"] = node.InheritRdpColorDepth,
                ["Redirection"] = node.InheritRdpRedirection, ["Gateway"] = node.InheritRdpGateway,
                ["AudioOutput"] = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpAudioOutput,
                ["Microphone"] = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpMicrophone,
                ["Security"] = node.InheritRdpSecurity
            };
            foreach (var (flag, original) in node.SqlInheritanceFlags)
            {
                string? group = flag switch
                {
                    "InheritDomain" => "Domain", "InheritResolution" => "Display", "InheritColors" => "Colors",
                    "InheritRedirectDiskDrives" or "InheritRedirectPrinters" or "InheritRedirectClipboard" => "Redirection",
                    "InheritRedirectSound" => "AudioOutput", "InheritRedirectAudioCapture" => "Microphone",
                    "InheritUseCredSsp" or "InheritRDPAuthenticationLevel" => "Security",
                    "InheritRDGatewayUsageMethod" or "InheritRDGatewayHostname" or "InheritRDGatewayUsername" or "InheritRDGatewayDomain" or "InheritRDGatewayUseConnectionCredentials" => "Gateway",
                    _ => null
                };
                if (group is null || (node.SqlOriginalInheritanceGroups.TryGetValue(group, out bool before) && groups[group] == before)) values[flag] = original;
            }
        }
        if (includeCredentialColumns)
        {
            values["Password"] = EncryptCredential(credentialInput?.Password, credentialCrypto, node.Id, "Password");
            values["RDGatewayPassword"] = EncryptCredential(credentialInput?.GatewayPassword, credentialCrypto, node.Id, "RDGatewayPassword");
            values["VNCProxyPassword"] = "";
            values["InheritPassword"] = node.SqlInheritPassword;
            values["InheritRDGatewayPassword"] = node.SqlInheritGatewayPassword;
            values["InheritVNCProxyPassword"] = false;
        }
        else if (!omitCredentialColumns)
        {
            if (credentialInput?.Password is not null) values["Password"] = EncryptCredential(credentialInput.Password, credentialCrypto, node.Id, "Password");
            if (credentialInput?.GatewayPassword is not null) values["RDGatewayPassword"] = EncryptCredential(credentialInput.GatewayPassword, credentialCrypto, node.Id, "RDGatewayPassword");
        }
        if (parentId is not null) values["ParentID"] = parentId;
        return values;
    }

    internal static IReadOnlyList<string> GetWriteFieldNames()
    {
        var probe = new ConnectionNode { Name = "Schema probe", Host = "127.0.0.1", Protocol = "RDP" };
        return new SqlConnectionWriter(new SqlServerProfile("schema-probe", "schema-probe", true))
            .GetValues(probe, null, 0, includeCredentialColumns: true).Keys.ToArray();
    }

    private static string EncryptCredential(string? plaintext, SqlCredentialCryptoContext? cryptoContext, Guid connectionId, string purpose)
        => string.IsNullOrEmpty(plaintext)
            ? ""
            : (cryptoContext ?? throw new InvalidOperationException("A private authenticated SQL credential key is required before saving a password.")).EncryptForConnection(plaintext, connectionId, purpose);

    private static async Task<int> NextPositionAsync(SqlConnection connection, SqlTransaction transaction, string? parentId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT ISNULL(MAX([PositionID]),-1)+1 FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE ((@parent IS NULL AND ([ParentID] IS NULL OR [ParentID]='' OR [ParentID]='0')) OR [ParentID]=@parent);";
        command.Parameters.Add(new SqlParameter("@parent", SqlDbType.VarChar, 128) { Value = (object?)parentId ?? DBNull.Value });
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task ValidateCreateLimitsAsync(SqlConnection connection, SqlTransaction transaction, string? parentId, CancellationToken cancellationToken)
    {
        long count = await CountConnectionsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (count >= SqlConnectionReader.MaximumConnectionCount) throw new InvalidOperationException("The connection tree is at its supported item limit.");
        int parentDepth = parentId is null ? 0 : await GetCurrentDepthAsync(connection, transaction, parentId, cancellationToken).ConfigureAwait(false);
        if (parentDepth + 1 > SqlConnectionReader.MaximumHierarchyDepth) throw new InvalidOperationException("The destination would exceed the supported connection tree depth.");
    }

    private static async Task ValidateMoveDepthAsync(SqlConnection connection, SqlTransaction transaction, string nodeId, string? destinationId, CancellationToken cancellationToken)
    {
        int destinationDepth = destinationId is null ? 0 : await GetCurrentDepthAsync(connection, transaction, destinationId, cancellationToken).ConfigureAwait(false);
        int subtreeHeight = await GetSubtreeHeightAsync(connection, transaction, nodeId, cancellationToken).ConfigureAwait(false);
        if (destinationDepth + subtreeHeight > SqlConnectionReader.MaximumHierarchyDepth)
            throw new InvalidOperationException("The move would exceed the supported connection tree depth.");
    }

    private static async Task ValidateRestoreCapacityAsync(SqlConnection connection, SqlTransaction transaction, int restoredCount, CancellationToken cancellationToken)
    {
        long currentCount = await CountConnectionsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (currentCount + restoredCount > SqlConnectionReader.MaximumConnectionCount)
            throw new InvalidOperationException("The restore would exceed the supported connection count.");
    }

    private static async Task ValidateRestoreDepthAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<ArchivedConnection> rows, IReadOnlyList<string> restoreOrder, CancellationToken cancellationToken)
    {
        var rowsById = rows.ToDictionary(row => row.ConstantId, StringComparer.OrdinalIgnoreCase);
        var depthById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string constantId in restoreOrder)
        {
            var row = rowsById[constantId];
            int depth;
            if (string.IsNullOrWhiteSpace(row.ParentId) || row.ParentId == "0") depth = 1;
            else if (depthById.TryGetValue(row.ParentId, out int archivedParentDepth)) depth = archivedParentDepth + 1;
            else depth = await GetCurrentDepthAsync(connection, transaction, row.ParentId, cancellationToken).ConfigureAwait(false) + 1;
            if (depth > SqlConnectionReader.MaximumHierarchyDepth)
                throw new InvalidOperationException("The restore would exceed the supported connection tree depth.");
            depthById.Add(row.ConstantId, depth);
        }
    }

    private static async Task<long> CountConnectionsAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK);";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task<int> GetCurrentDepthAsync(SqlConnection connection, SqlTransaction transaction, string constantId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "WITH Ancestors AS (SELECT [ConstantID],[ParentID],1 AS [Depth] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id UNION ALL SELECT parent.[ConstantID],parent.[ParentID],child.[Depth]+1 FROM [dbo].[tblCons] parent WITH (UPDLOCK,HOLDLOCK) JOIN Ancestors child ON child.[ParentID]=parent.[ConstantID] WHERE child.[Depth]<257) SELECT ISNULL(MAX([Depth]),0) FROM Ancestors OPTION (MAXRECURSION 257);";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = constantId });
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task<int> GetSubtreeHeightAsync(SqlConnection connection, SqlTransaction transaction, string constantId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "WITH Tree AS (SELECT [ConstantID],1 AS [Depth] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id UNION ALL SELECT child.[ConstantID],parent.[Depth]+1 FROM [dbo].[tblCons] child WITH (UPDLOCK,HOLDLOCK) JOIN Tree parent ON child.[ParentID]=parent.[ConstantID] WHERE parent.[Depth]<257) SELECT ISNULL(MAX([Depth]),0) FROM Tree OPTION (MAXRECURSION 257);";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = constantId });
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task ValidateParentAsync(SqlConnection connection, SqlTransaction transaction, string? parentId, CancellationToken cancellationToken)
    {
        if (parentId is null) return;
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id AND [Type]='Container';";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = parentId });
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 1) throw new DBConcurrencyException("The destination folder no longer exists in SQL.");
    }

    private static async Task<bool> ConstantIdExistsAsync(SqlConnection connection, SqlTransaction transaction, string id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id;";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = id });
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<bool> IsDescendantAsync(SqlConnection connection, SqlTransaction transaction, string ancestor, string candidate, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "WITH Tree AS (SELECT [ConstantID],[ParentID],0 AS [Depth] FROM [dbo].[tblCons] WHERE [ConstantID]=@ancestor UNION ALL SELECT child.[ConstantID],child.[ParentID],parent.[Depth]+1 FROM [dbo].[tblCons] child JOIN Tree parent ON child.[ParentID]=parent.[ConstantID] WHERE parent.[Depth]<256) SELECT CASE WHEN EXISTS (SELECT 1 FROM Tree WHERE [ConstantID]=@candidate) THEN 1 ELSE 0 END OPTION (MAXRECURSION 257);";
        command.Parameters.Add(new SqlParameter("@ancestor", SqlDbType.VarChar, 128) { Value = ancestor }); command.Parameters.Add(new SqlParameter("@candidate", SqlDbType.VarChar, 128) { Value = candidate });
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<SqlSibling?> ReadCurrentNodeVersionAsync(SqlConnection connection, SqlTransaction transaction, string constantId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = $"SELECT [ConstantID],[ParentID],[PositionID],[{VersionColumn}] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id;";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = constantId });
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var result = new SqlSibling(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2), ((byte[])reader.GetValue(3)).ToArray());
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new DBConcurrencyException("The connection identifier is ambiguous.");
        return result;
    }

    private static async Task<List<SqlSibling>> ReadSiblingsAsync(SqlConnection connection, SqlTransaction transaction, string? parentId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = $"SELECT [ConstantID],[ParentID],[PositionID],[{VersionColumn}] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE ((@parent IS NULL AND ([ParentID] IS NULL OR [ParentID]='' OR [ParentID]='0')) OR [ParentID]=@parent) ORDER BY [PositionID],[ConstantID];";
        string? normalizedParent = IsRootParent(parentId) ? null : parentId;
        command.Parameters.Add(new SqlParameter("@parent", SqlDbType.VarChar, 128) { Value = (object?)normalizedParent ?? DBNull.Value });
        var result = new List<SqlSibling>(); await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (result.Count >= MaximumMutationSize) throw new InvalidOperationException("The sibling group exceeds the safe move limit.");
            result.Add(new SqlSibling(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2), ((byte[])reader.GetValue(3)).ToArray()));
        }
        return result;
    }

    private static bool SameParent(string? left, string? right) =>
        (IsRootParent(left) && IsRootParent(right)) || string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsRootParent(string? parentId) =>
        string.IsNullOrWhiteSpace(parentId) || parentId == "0";

    private static async Task<HashSet<string>> ReadSubtreeIdsAsync(SqlConnection connection, SqlTransaction transaction, string id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "WITH Tree AS (SELECT [ConstantID],[ParentID],0 AS [Depth] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id UNION ALL SELECT child.[ConstantID],child.[ParentID],parent.[Depth]+1 FROM [dbo].[tblCons] child WITH (UPDLOCK,HOLDLOCK) JOIN Tree parent ON child.[ParentID]=parent.[ConstantID] WHERE parent.[Depth]<256) SELECT [ConstantID] FROM Tree OPTION (MAXRECURSION 257);";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = id });
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase); await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) { if (result.Count >= MaximumMutationSize) throw new InvalidOperationException("The selected folder exceeds the safe deletion limit."); result.Add(reader.GetString(0)); }
        return result;
    }

    private static async Task<List<ArchivedConnection>> ReadArchiveBatchAsync(SqlConnection connection, SqlTransaction transaction, Guid batch, IReadOnlyList<SqlColumnSchema> columns, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT [ArchiveId],[ConstantID],[ParentID],[PositionID],[Name],[Type],[ArchivedAt] FROM [dbo].[{ArchiveTable}] WITH (UPDLOCK,HOLDLOCK) WHERE [ArchiveBatchId]=@batch ORDER BY [PositionID],[ConstantID];";
        command.Parameters.Add(new SqlParameter("@batch", SqlDbType.UniqueIdentifier) { Value = batch });
        var result = new List<ArchivedConnection>();
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new ArchivedConnection(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetDateTime(6)));
        if (!columns.Any(column => column.Name.Equals("ConstantID", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("The archived mRemoteNG schema is incompatible.");
        return result;
    }

    private static async Task<bool> HasNewerArchiveAsync(SqlConnection connection, SqlTransaction transaction, ArchivedConnection row, Guid batch, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT_BIG(*) FROM [dbo].[{ArchiveTable}] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id AND [ArchivedAt]>@archivedAt;";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = row.ConstantId });
        command.Parameters.Add(new SqlParameter("@archivedAt", SqlDbType.DateTime2) { Value = row.ArchivedAt });
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<string[]> ResolveRestoreOrderAsync(SqlConnection connection, SqlTransaction transaction, IReadOnlyList<ArchivedConnection> rows, CancellationToken cancellationToken)
    {
        var rowIds = rows.Select(row => row.ConstantId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = rows.ToDictionary(row => row.ConstantId, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(rows.Count);
        while (pending.Count > 0)
        {
            bool progressed = false;
            foreach (var row in pending.Values.OrderBy(row => row.Position).ThenBy(row => row.ConstantId, StringComparer.OrdinalIgnoreCase).ToArray())
            {
                if (string.IsNullOrWhiteSpace(row.ParentId) || row.ParentId == "0")
                {
                    result.Add(row.ConstantId);
                    pending.Remove(row.ConstantId);
                    progressed = true;
                }
                else if (rowIds.Contains(row.ParentId))
                {
                    if (result.Contains(row.ParentId, StringComparer.OrdinalIgnoreCase))
                    {
                        result.Add(row.ConstantId);
                        pending.Remove(row.ConstantId);
                        progressed = true;
                    }
                }
                else if (await IsFolderIdAsync(connection, transaction, row.ParentId, cancellationToken).ConfigureAwait(false))
                {
                    result.Add(row.ConstantId);
                    pending.Remove(row.ConstantId);
                    progressed = true;
                }
            }
            if (!progressed) throw new InvalidDataException("The archived folder hierarchy contains a missing parent or cycle. No rows were restored.");
        }
        return result.ToArray();
    }

    private static async Task<bool> IsFolderIdAsync(SqlConnection connection, SqlTransaction transaction, string id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@id AND [Type]='Container';";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = id });
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    private static void AddParameter(SqlCommand command, IReadOnlyList<SqlColumnSchema> columns, string name, string parameter, object? value)
    {
        var column = columns.First(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var type = column.DataType.ToLowerInvariant() switch
        {
            "varchar" => SqlDbType.VarChar, "nvarchar" => SqlDbType.NVarChar, "char" => SqlDbType.Char, "nchar" => SqlDbType.NChar,
            "int" => SqlDbType.Int, "bigint" => SqlDbType.BigInt, "smallint" => SqlDbType.SmallInt, "tinyint" => SqlDbType.TinyInt,
            "bit" => SqlDbType.Bit, "datetime" => SqlDbType.DateTime, "datetime2" => SqlDbType.DateTime2, "float" => SqlDbType.Float,
            _ => throw new InvalidDataException($"The mRemoteNG column {name} uses unsupported type {column.DataType}.")
        };
        int size = type switch
        {
            SqlDbType.VarChar or SqlDbType.NVarChar => -1,
            SqlDbType.Char => column.MaxLengthBytes,
            SqlDbType.NChar => column.MaxLengthBytes / 2,
            _ => 0
        };
        command.Parameters.Add(new SqlParameter(parameter, type, size) { Value = value ?? DBNull.Value });
    }

    private static async Task VerifyStoredStringValuesAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> columns, string constantId, IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        string[] stringColumns = values.Keys.Where(name => columns.Any(column =>
            column.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            column.DataType.ToLowerInvariant() is "varchar" or "nvarchar" or "char" or "nchar"))
            .ToArray();
        if (stringColumns.Length == 0) return;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {string.Join(",", stringColumns.Select(name => $"[{Quote(name)}]"))} FROM [dbo].[tblCons] WHERE [ConstantID]=@id;";
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = constantId });
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new DBConcurrencyException("The written SQL row could not be read back for validation.");
        for (int index = 0; index < stringColumns.Length; index++)
        {
            object? expected = values[stringColumns[index]];
            bool matches = expected is null
                ? reader.IsDBNull(index)
                : !reader.IsDBNull(index) && reader.GetString(index).Equals((string)expected, StringComparison.Ordinal);
            if (!matches) throw new InvalidDataException($"SQL column {stringColumns[index]} cannot store this value without changing it. No changes were committed.");
        }
    }

    private static IEnumerable<ConnectionNode> Flatten(ConnectionNode root)
    {
        var stack = new Stack<ConnectionNode>(); stack.Push(root);
        while (stack.TryPop(out var item)) { yield return item; foreach (var child in item.Children.Reverse()) stack.Push(child); }
    }

    private static bool ValidNode(ConnectionNode node) => !string.IsNullOrWhiteSpace(node.Name) && node.Name.Trim().Length <= 256 &&
        (node.IsFolder || (!string.IsNullOrWhiteSpace(node.Host) && node.Host.Trim().Length <= 2048 && node.Protocol.Length <= 32)) &&
        (node.Port is null or >= 1 and <= 65535) && node.RdpOptions.IsValid();

    internal static void ValidateReadFieldLimits(IReadOnlyDictionary<string, object?> values)
    {
        foreach (var pair in values)
        {
            if (pair.Value is not string text) continue;
            int limit = pair.Key.Equals("WayPointOptions", StringComparison.OrdinalIgnoreCase)
                ? 32_768
                : SqlConnectionReader.MaximumTextFieldCharacters;
            if (text.Length > limit)
                throw new InvalidDataException($"Connection field {pair.Key} exceeds the supported SQL read size ({limit} characters). No changes were committed.");
        }
    }
    private static void RequireVersion(ConnectionNode node)
    {
        if (string.IsNullOrWhiteSpace(node.SqlConstantId) || node.SqlRowVersion is not { Length: 8 }) throw new InvalidOperationException("This row has no verified SQL identity/version. Refresh the SQL tree before editing it.");
    }

    internal static void RequireWorkspaceNode(SqlServerProfile profile, ConnectionNode node)
    {
        RequireWorkspaceIdentity(profile, node.SqlWorkspaceIdentity);
    }

    internal static void RequireWorkspaceIdentity(SqlServerProfile profile, string? workspaceIdentity)
    {
        if (!string.Equals(workspaceIdentity, SqlWorkspaceKey.For(profile), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This connection belongs to a different SQL workspace. Refresh the active tree before changing it.");
    }
    private static int DefaultPort(string protocol) => protocol.ToUpperInvariant() switch { "RDP" => 3389, "SSH" or "SSH2" => 22, "VNC" => 5900, "HTTP" => 80, "HTTPS" => 443, "TELNET" => 23, _ => 0 };
    private static string ParameterName(string name) => "@v_" + name;
    private static string Quote(string identifier) => identifier.Replace("]", "]]", StringComparison.Ordinal);
    private static async Task CommitAsync(SqlTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            var testHook = CommitTestHook;
            if (testHook is null)
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            else
                await testHook(transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IOException("The SQL commit outcome is unknown. Refresh the database tree and recycle bin, inspect the target records, and do not repeat the operation until you confirm whether it committed.", ex);
        }
    }

    private static async Task RollbackAsync(SqlTransaction transaction)
    {
        try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
        // Rollback is best-effort on error paths. In particular, a lost COMMIT
        // acknowledgement can leave the transaction already committed or the
        // connection broken; never replace that original outcome with a cleanup
        // exception.
        catch (Exception) { }
    }
    private readonly record struct SqlImportFolderKey(string ParentId, string Name);
    private sealed class SqlImportFolderKeyComparer : IEqualityComparer<SqlImportFolderKey>
    {
        internal static SqlImportFolderKeyComparer Instance { get; } = new();
        public bool Equals(SqlImportFolderKey left, SqlImportFolderKey right) =>
            left.ParentId.Equals(right.ParentId, StringComparison.OrdinalIgnoreCase) && left.Name.Equals(right.Name, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(SqlImportFolderKey value) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(value.ParentId), StringComparer.OrdinalIgnoreCase.GetHashCode(value.Name));
    }

    private sealed record ArchivedConnection(long ArchiveId, string ConstantId, string? ParentId, int Position, string Name, string Type, DateTime ArchivedAt);
    private sealed record SqlSibling(string ConstantId, string? ParentId, int Position, byte[] Version);
}

public sealed record SqlArchiveBatch(Guid Id, DateTime ArchivedAt, string Operation, long ItemCount)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? SqlWorkspaceIdentity { get; init; }
    public string Display => $"{ArchivedAt.ToLocalTime():g}  ·  {ItemCount:N0} item{(ItemCount == 1 ? "" : "s")}  ·  {Operation}";
}
