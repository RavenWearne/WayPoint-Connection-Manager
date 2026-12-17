using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

public sealed record SqlCredentialRotationResult(Guid OperationId, int LiveConnectionsUpdated, int ArchivedConnectionsUpdated);

public sealed class SqlCredentialRotationOutcomeUnknownException : Exception
{
    public Guid OperationId { get; }
    public SqlCredentialRotationResult RotationResult { get; }

    internal SqlCredentialRotationOutcomeUnknownException(SqlCredentialRotationResult result, Exception innerException)
        : base($"SQL did not confirm whether credential rotation operation {result.OperationId} committed. Reconnect and verify the root marker before retrying.", innerException)
    {
        OperationId = result.OperationId;
        RotationResult = result;
    }
}

public sealed class SqlCredentialRotationRollbackOutcomeUnknownException : Exception
{
    public Exception RollbackFailure { get; }

    internal SqlCredentialRotationRollbackOutcomeUnknownException(Exception originalFailure, Exception rollbackFailure)
        : base("SQL did not confirm whether the credential rotation was rolled back. Reconnect and verify the root marker before retrying.", originalFailure)
    {
        RollbackFailure = rollbackFailure;
    }
}

/// <summary>
/// Re-encrypts the connection-list key marker and every live/archive credential in one
/// serializable transaction. This is a privileged maintenance operation; operator-only
/// SQL accounts intentionally cannot read or update archive payloads.
/// </summary>
public sealed class SqlCredentialRotationService
{
    private const int BatchSize = 256;
    private const string RollbackConfirmedDataKey = "WayPoint.SqlCredentialRotation.RollbackConfirmed";
    private const string OutcomeUnknownDataKey = "WayPoint.SqlCredentialRotation.OutcomeUnknown";
    private static readonly string[] CredentialColumns = ["Password", "RDGatewayPassword", "VNCProxyPassword"];
    private readonly Func<SqlConnection, CancellationToken, Task>? afterOpenTestHook;
    internal static Func<SqlConnection, SqlTransaction, SqlCredentialRotationResult, CancellationToken, Task>? BeforeCommitTestHook { get; set; }
    internal static Func<SqlConnection, SqlTransaction, CancellationToken, Task>? CommitAsyncTestHook { get; set; }
    internal static Func<SqlTransaction, CancellationToken, Task>? RollbackAsyncTestHook { get; set; }

    internal static bool WasRollbackConfirmed(Exception exception) => exception.Data[RollbackConfirmedDataKey] is true;
    internal static bool HasUnknownOutcome(Exception exception) => exception is SqlCredentialRotationOutcomeUnknownException or SqlCredentialRotationRollbackOutcomeUnknownException || exception.Data[OutcomeUnknownDataKey] is true;

    public SqlCredentialRotationService() { }

    internal SqlCredentialRotationService(Func<SqlConnection, CancellationToken, Task>? afterOpenTestHook)
        => this.afterOpenTestHook = afterOpenTestHook;

    public async Task<SqlCredentialRotationResult> RotateAsync(SqlServerProfile profile, string? sessionPassword,
        string currentRootPassword, string newRootPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentRootPassword);
        ArgumentException.ThrowIfNullOrWhiteSpace(newRootPassword);
        if (newRootPassword.Length < 32)
            throw new ArgumentException("Use a new connection-list key with at least 32 characters. A long random key is recommended.", nameof(newRootPassword));
        if (MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(newRootPassword))
            throw new ArgumentException("The public mRemoteNG default key cannot be used as a new connection-list key.", nameof(newRootPassword));
        if (string.Equals(currentRootPassword, newRootPassword, StringComparison.Ordinal))
            throw new ArgumentException("The new connection-list key must differ from the current key.", nameof(newRootPassword));
        if (!await new SqlWorkspaceSchemaManager().IsReadyAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Prepare the SQL database for WayPoint before rotating its connection-list key.");

        var report = await new SqlSchemaInspector().InspectAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false);
        if (!report.Tables.TryGetValue("dbo.tblCons", out var connectionTable) ||
            !report.Tables.TryGetValue("dbo.WayPointConnectionArchive", out var archiveTable))
            throw new InvalidDataException("The prepared SQL workspace is missing the connection or archive table.");
        var connectionColumns = connectionTable.ColumnDetails ?? throw new InvalidDataException("The SQL Server did not return dbo.tblCons column types.");
        var archiveColumns = archiveTable.ColumnDetails ?? throw new InvalidDataException("The SQL Server did not return archive column types.");
        string[] requiredConnectionColumns = ["ConstantID", "WayPointRowVersion", .. CredentialColumns];
        foreach (string name in requiredConnectionColumns)
            if (!connectionTable.Columns.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"dbo.tblCons is missing required credential-rotation field {name}.");
        string[] requiredArchiveColumns = ["ArchiveId", "ConstantID", .. CredentialColumns];
        foreach (string name in requiredArchiveColumns)
            if (!archiveTable.Columns.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"dbo.WayPointConnectionArchive is missing required credential-rotation field {name}.");

        await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile, sessionPassword));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (afterOpenTestHook is not null)
            await afterOpenTestHook(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        bool commitAttempted = false;
        try
        {
            await AcquireMutationLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            string oldProtected = await ReadProtectedMarkerAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (!MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(oldProtected, currentRootPassword))
                throw new InvalidOperationException("The current connection-list key did not authenticate against dbo.tblRoot. No credentials were changed.");

            // A workspace may have authenticated WayPoint envelopes written while it retained
            // mRemoteNG's public default root key. Legacy rows still use the CBC fallback in
            // Reencrypt; this context is needed only for authenticated WayPoint envelopes.
            using var oldCrypto = new SqlCredentialCryptoContext(currentRootPassword);
            using var newCrypto = new SqlCredentialCryptoContext(newRootPassword);
            Guid operationId = Guid.NewGuid();
            int liveUpdated = await RotateLiveRowsAsync(connection, transaction, connectionColumns, oldCrypto,
                currentRootPassword, newCrypto, operationId, cancellationToken).ConfigureAwait(false);
            int archiveUpdated = await RotateArchiveRowsAsync(connection, transaction, archiveColumns, oldCrypto,
                currentRootPassword, newCrypto, operationId, cancellationToken).ConfigureAwait(false);

            string markerPlaintext = MRemoteNgSqlCredentialCrypto.Decrypt(oldProtected, currentRootPassword);
            string newProtected = MRemoteNgSqlCredentialCrypto.Encrypt(markerPlaintext, newRootPassword);
            await ReplaceProtectedMarkerAsync(connection, transaction, oldProtected, newProtected, cancellationToken).ConfigureAwait(false);

            var result = new SqlCredentialRotationResult(operationId, liveUpdated, archiveUpdated);
            var hook = BeforeCommitTestHook;
            if (hook is not null) await hook(connection, transaction, result, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            commitAttempted = true;
            try
            {
                var commitHook = CommitAsyncTestHook;
                if (commitHook is null)
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                else
                    await commitHook(connection, transaction, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new SqlCredentialRotationOutcomeUnknownException(result, ex);
            }
            return result;
        }
        catch (Exception ex)
        {
            if (!commitAttempted)
            {
                try
                {
                    var rollbackHook = RollbackAsyncTestHook;
                    if (rollbackHook is null)
                        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    else
                        await rollbackHook(transaction, CancellationToken.None).ConfigureAwait(false);
                    ex.Data[RollbackConfirmedDataKey] = true;
                }
                catch (Exception rollbackException)
                {
                    ex.Data[OutcomeUnknownDataKey] = true;
                    throw new SqlCredentialRotationRollbackOutcomeUnknownException(ex, rollbackException);
                }
            }
            throw;
        }
    }

    private static async Task<int> RotateLiveRowsAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> columns, SqlCredentialCryptoContext? oldCrypto, string oldKey,
        SqlCredentialCryptoContext newCrypto, Guid operationId, CancellationToken cancellationToken)
    {
        int offset = 0, updatedCount = 0;
        string selectedCredentials = string.Join(",", CredentialColumns.Select(name => $"[{name}]"));
        while (true)
        {
            var rows = new List<CredentialRow>(BatchSize);
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandTimeout = 30;
                select.CommandText = $"SELECT [ConstantID],[WayPointRowVersion],{selectedCredentials} FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) ORDER BY [ConstantID] OFFSET @offset ROWS FETCH NEXT @count ROWS ONLY;";
                select.Parameters.Add(new SqlParameter("@offset", SqlDbType.Int) { Value = offset });
                select.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = BatchSize });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    for (int index = 0; index < CredentialColumns.Length; index++)
                        values.Add(CredentialColumns[index], reader.IsDBNull(index + 2) ? null : reader.GetString(index + 2));
                    string constantId = reader.GetString(0);
                    if (!Guid.TryParse(constantId, out Guid connectionId) || connectionId == Guid.Empty)
                        throw new InvalidDataException("A live SQL credential has an invalid connection identifier; key rotation was stopped.");
                    rows.Add(new CredentialRow(constantId, connectionId, (byte[])reader.GetValue(1), null, values));
                }
            }
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var encrypted = Reencrypt(row.Values, row.ConnectionId, oldCrypto, oldKey, newCrypto);
                if (encrypted is null) continue;
                await UpdateLiveRowAsync(connection, transaction, columns, row, encrypted, operationId, cancellationToken).ConfigureAwait(false);
                updatedCount++;
            }
            offset = checked(offset + rows.Count);
            if (rows.Count < BatchSize) break;
        }
        return updatedCount;
    }

    private static async Task<int> RotateArchiveRowsAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> columns, SqlCredentialCryptoContext? oldCrypto, string oldKey,
        SqlCredentialCryptoContext newCrypto, Guid operationId, CancellationToken cancellationToken)
    {
        long afterId = 0;
        int updatedCount = 0;
        string selectedCredentials = string.Join(",", CredentialColumns.Select(name => $"[{name}]"));
        while (true)
        {
            var rows = new List<CredentialRow>(BatchSize);
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandTimeout = 30;
                select.CommandText = $"SELECT TOP (@count) [ArchiveId],[ConstantID],{selectedCredentials} FROM [dbo].[WayPointConnectionArchive] WITH (UPDLOCK,HOLDLOCK) WHERE [ArchiveId]>@after ORDER BY [ArchiveId];";
                select.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = BatchSize });
                select.Parameters.Add(new SqlParameter("@after", SqlDbType.BigInt) { Value = afterId });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    for (int index = 0; index < CredentialColumns.Length; index++)
                        values.Add(CredentialColumns[index], reader.IsDBNull(index + 2) ? null : reader.GetString(index + 2));
                    long archiveId = reader.GetInt64(0);
                    if (reader.IsDBNull(1) || !Guid.TryParse(reader.GetString(1), out Guid connectionId) || connectionId == Guid.Empty)
                        throw new InvalidDataException("An archived SQL credential has an invalid connection identifier; key rotation was stopped.");
                    rows.Add(new CredentialRow(reader.GetString(1), connectionId, null, archiveId, values));
                }
            }
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var encrypted = Reencrypt(row.Values, row.ConnectionId, oldCrypto, oldKey, newCrypto);
                if (encrypted is null) continue;
                await UpdateArchiveRowAsync(connection, transaction, columns, row, encrypted, cancellationToken).ConfigureAwait(false);
                updatedCount++;
            }
            afterId = rows[^1].ArchiveId!.Value;
            if (rows.Count < BatchSize) break;
        }
        if (updatedCount > 0)
            await InsertArchiveRotationAuditAsync(connection, transaction, operationId, updatedCount, cancellationToken).ConfigureAwait(false);
        return updatedCount;
    }

    internal static Dictionary<string, string?>? Reencrypt(IReadOnlyDictionary<string, string?> current,
        Guid connectionId, SqlCredentialCryptoContext? oldCrypto, string oldKey, SqlCredentialCryptoContext newCrypto)
    {
        var changed = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (string column in CredentialColumns)
        {
            string? cipher = current[column];
            if (string.IsNullOrEmpty(cipher)) continue;
            string purpose = column;
            string plaintext = SqlCredentialCryptoContext.IsAuthenticatedEnvelope(cipher)
                ? (oldCrypto ?? throw new CryptographicException("A WayPoint credential cannot be decrypted with the public mRemoteNG default key.")).DecryptForConnection(cipher, connectionId, purpose)
                : MRemoteNgSqlCredentialCrypto.DecryptLegacy(cipher, oldKey);
            changed[column] = newCrypto.EncryptForConnection(plaintext, connectionId, purpose);
        }
        return changed.Count == 0 ? null : changed;
    }

    private static async Task UpdateLiveRowAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> columns, CredentialRow row, IReadOnlyDictionary<string, string?> encrypted,
        Guid operationId, CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandTimeout = 30;
        update.CommandText = "DECLARE @versions TABLE ([BeforeVersion] binary(8) NOT NULL,[AfterVersion] binary(8) NOT NULL); UPDATE [dbo].[tblCons] SET [Password]=@password,[RDGatewayPassword]=@gateway,[VNCProxyPassword]=@vnc,[LastChange]=SYSUTCDATETIME() OUTPUT DELETED.[WayPointRowVersion],INSERTED.[WayPointRowVersion] INTO @versions([BeforeVersion],[AfterVersion]) WHERE [ConstantID]=@id AND [WayPointRowVersion]=@version; SELECT [BeforeVersion],[AfterVersion] FROM @versions;";
        AddCredentialParameter(update, columns, "Password", "@password", encrypted.GetValueOrDefault("Password", row.Values["Password"]));
        AddCredentialParameter(update, columns, "RDGatewayPassword", "@gateway", encrypted.GetValueOrDefault("RDGatewayPassword", row.Values["RDGatewayPassword"]));
        AddCredentialParameter(update, columns, "VNCProxyPassword", "@vnc", encrypted.GetValueOrDefault("VNCProxyPassword", row.Values["VNCProxyPassword"]));
        update.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = row.ConstantId });
        update.Parameters.Add(new SqlParameter("@version", SqlDbType.Binary, 8) { Value = row.RowVersion! });
        byte[] before, after;
        await using (var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new DBConcurrencyException("A live SQL credential changed during key rotation. The entire rotation was rolled back.");
            before = (byte[])reader.GetValue(0); after = (byte[])reader.GetValue(1);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new DBConcurrencyException("A live SQL credential identifier is ambiguous. The entire rotation was rolled back.");
        }
        await using var audit = connection.CreateCommand();
        audit.Transaction = transaction;
        audit.CommandText = "INSERT INTO [dbo].[WayPointConnectionAudit] ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount]) VALUES (@operation,'ROTATEKEY',TRY_CONVERT(uniqueidentifier,@id),NULL,SYSUTCDATETIME(),LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),@before,@after,1);";
        audit.Parameters.Add(new SqlParameter("@operation", SqlDbType.UniqueIdentifier) { Value = operationId });
        audit.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = row.ConstantId });
        audit.Parameters.Add(new SqlParameter("@before", SqlDbType.Binary, 8) { Value = before });
        audit.Parameters.Add(new SqlParameter("@after", SqlDbType.Binary, 8) { Value = after });
        if (await audit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new DBConcurrencyException("The credential rotation audit record was not written exactly once.");

        string[] changedColumns = CredentialColumns.Where(encrypted.ContainsKey).ToArray();
        await using var verify = connection.CreateCommand();
        verify.Transaction = transaction;
        verify.CommandTimeout = 30;
        verify.CommandText = $"SELECT {string.Join(",", changedColumns.Select(name => $"[{name}]"))} FROM [dbo].[tblCons] WHERE [ConstantID]=@id;";
        verify.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = row.ConstantId });
        await VerifyCredentialValuesAsync(verify, changedColumns, encrypted, "live", cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpdateArchiveRowAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> columns, CredentialRow row, IReadOnlyDictionary<string, string?> encrypted,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandTimeout = 30;
        update.CommandText = "UPDATE [dbo].[WayPointConnectionArchive] SET [Password]=@password,[RDGatewayPassword]=@gateway,[VNCProxyPassword]=@vnc WHERE [ArchiveId]=@id;";
        AddCredentialParameter(update, columns, "Password", "@password", encrypted.GetValueOrDefault("Password", row.Values["Password"]));
        AddCredentialParameter(update, columns, "RDGatewayPassword", "@gateway", encrypted.GetValueOrDefault("RDGatewayPassword", row.Values["RDGatewayPassword"]));
        AddCredentialParameter(update, columns, "VNCProxyPassword", "@vnc", encrypted.GetValueOrDefault("VNCProxyPassword", row.Values["VNCProxyPassword"]));
        update.Parameters.Add(new SqlParameter("@id", SqlDbType.BigInt) { Value = row.ArchiveId!.Value });
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new DBConcurrencyException("An archived SQL credential changed during key rotation. The entire rotation was rolled back.");
        string[] changedColumns = CredentialColumns.Where(encrypted.ContainsKey).ToArray();
        await using var verify = connection.CreateCommand();
        verify.Transaction = transaction;
        verify.CommandTimeout = 30;
        verify.CommandText = $"SELECT {string.Join(",", changedColumns.Select(name => $"[{name}]"))} FROM [dbo].[WayPointConnectionArchive] WHERE [ArchiveId]=@id;";
        verify.Parameters.Add(new SqlParameter("@id", SqlDbType.BigInt) { Value = row.ArchiveId!.Value });
        await VerifyCredentialValuesAsync(verify, changedColumns, encrypted, "archived", cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifyCredentialValuesAsync(SqlCommand command, IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, string?> expected, string rowKind, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new DBConcurrencyException($"The {rowKind} SQL credential row disappeared during key rotation. The entire rotation was rolled back.");

        for (int index = 0; index < columns.Count; index++)
        {
            string? stored = reader.IsDBNull(index) ? null : reader.GetString(index);
            if (!string.Equals(stored, expected[columns[index]], StringComparison.Ordinal))
                throw new InvalidDataException($"SQL changed an encrypted {rowKind} credential during key rotation. The entire rotation was rolled back.");
        }

        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new DBConcurrencyException($"The {rowKind} SQL credential row is ambiguous during key rotation. The entire rotation was rolled back.");
    }

    private static async Task InsertArchiveRotationAuditAsync(SqlConnection connection, SqlTransaction transaction,
        Guid operationId, int count, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO [dbo].[WayPointConnectionAudit] ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount]) VALUES (@operation,'ROTATEKEY',NULL,NULL,SYSUTCDATETIME(),LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),NULL,NULL,@count);";
        command.Parameters.Add(new SqlParameter("@operation", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new DBConcurrencyException("The archive-rotation audit record was not written exactly once.");
    }

    private static async Task<string> ReadProtectedMarkerAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT [Protected] FROM [dbo].[tblRoot] WITH (UPDLOCK,HOLDLOCK);";
        var values = new List<string>(2);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0)) throw new InvalidDataException("dbo.tblRoot contains a null credential marker.");
            values.Add(reader.GetString(0));
            if (values.Count > 1) throw new InvalidDataException("The SQL workspace has multiple root markers; key rotation requires exactly one.");
        }
        return values.SingleOrDefault() ?? throw new InvalidDataException("dbo.tblRoot has no connection-list credential marker.");
    }

    private static async Task ReplaceProtectedMarkerAsync(SqlConnection connection, SqlTransaction transaction,
        string oldValue, string newValue, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE [dbo].[tblRoot] SET [Protected]=@new WHERE [Protected]=@old;";
        command.Parameters.Add(new SqlParameter("@new", SqlDbType.VarChar, 4048) { Value = newValue });
        command.Parameters.Add(new SqlParameter("@old", SqlDbType.VarChar, 4048) { Value = oldValue });
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new DBConcurrencyException("The root credential marker changed during key rotation. The transaction was rolled back.");
    }

    private static async Task AcquireMutationLockAsync(SqlConnection connection, SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 12;
        command.CommandText = "DECLARE @result int; EXEC @result=sys.sp_getapplock @Resource=N'WayPoint.SqlConnectionMutations',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=8000; SELECT @result;";
        int result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        if (result < 0) throw new TimeoutException("Another WayPoint operation is changing this SQL workspace. Retry key rotation after it finishes.");
    }

    private static void AddCredentialParameter(SqlCommand command, IReadOnlyList<SqlColumnSchema> columns,
        string columnName, string parameterName, string? value)
    {
        var column = columns.Single(item => item.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase));
        SqlDbType type = column.DataType.ToLowerInvariant() switch
        {
            "varchar" => SqlDbType.VarChar,
            "nvarchar" => SqlDbType.NVarChar,
            "char" => SqlDbType.Char,
            "nchar" => SqlDbType.NChar,
            _ => throw new InvalidDataException($"The SQL credential column {columnName} uses unsupported type {column.DataType}.")
        };
        command.Parameters.Add(new SqlParameter(parameterName, type,
            type is SqlDbType.VarChar or SqlDbType.NVarChar ? -1 : type == SqlDbType.NChar ? column.MaxLengthBytes / 2 : column.MaxLengthBytes)
        { Value = (object?)value ?? DBNull.Value });
    }

    private sealed record CredentialRow(string ConstantId, Guid ConnectionId, byte[]? RowVersion, long? ArchiveId, IReadOnlyDictionary<string, string?> Values);
}
