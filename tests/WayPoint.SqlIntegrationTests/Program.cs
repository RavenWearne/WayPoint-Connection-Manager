using System.Data;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using WayPoint.App;

if (args.Length > 0 && (args.Length != 1 ||
    !string.Equals(args[0], "--schema-only", StringComparison.Ordinal) &&
    !string.Equals(args[0], "--ui-move-refresh", StringComparison.Ordinal) &&
    !string.Equals(args[0], "--cleanup-ui-move-refresh", StringComparison.Ordinal)))
    throw new ArgumentException("Supported options are --schema-only, --ui-move-refresh, and --cleanup-ui-move-refresh.", nameof(args));

if (args.Length == 1 && string.Equals(args[0], "--ui-move-refresh", StringComparison.Ordinal))
{
    await SqlWorkspaceMoveRefreshUiProbe.RunAsync();
    return;
}

if (args.Length == 1 && string.Equals(args[0], "--cleanup-ui-move-refresh", StringComparison.Ordinal))
{
    await SqlWorkspaceMoveRefreshUiProbe.CleanupAbandonedAsync();
    return;
}

var validSyntheticSchema = PreparedSchemaReport();
Require(SqlWorkspaceSchemaManager.HasValidPreparedSchema(validSyntheticSchema),
    "The expected synthetic SQL schema should pass metadata readiness validation.");
var extraRequiredArchiveColumnSchema = WithExtraRequiredArchiveColumn(validSyntheticSchema);
Require(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(extraRequiredArchiveColumnSchema),
    "An extra NOT NULL archive column without a default should fail metadata readiness validation.");
if (args.Length == 1)
{
    Console.WriteLine("SQL metadata readiness synthetic checks passed without SQL access.");
    return;
}

// Intentionally fixed to the user-approved isolated restore. This harness cannot target another server or database.
var profile = new SqlServerProfile(@"(localdb)\WayPointMRemoteTest", "WayPointMRemoteTestDb", true);
var manager = new SqlWorkspaceSchemaManager();
await manager.ApplyAsync(profile);
if (!await manager.IsReadyAsync(profile)) throw new InvalidOperationException("The isolated SQL schema did not pass the write readiness checks.");
SqlWorkspaceSchemaManager.BeforeContractValidationTestHook = async (connection, transaction, cancellationToken) =>
{
    await using var invalidateContract = connection.CreateCommand();
    invalidateContract.Transaction = transaction;
    invalidateContract.CommandText = "DROP INDEX [UX_WayPoint_tblCons_ConstantID] ON [dbo].[tblCons];";
    await invalidateContract.ExecuteNonQueryAsync(cancellationToken);
};
try
{
    bool rejected = false;
    try { await manager.ApplyAsync(profile); }
    catch (InvalidDataException ex) when (ex.Message.Contains("complete WayPoint write contract", StringComparison.Ordinal)) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("Schema preparation did not reject the injected missing-index contract.");
}
finally { SqlWorkspaceSchemaManager.BeforeContractValidationTestHook = null; }
if (!await manager.IsReadyAsync(profile)) throw new InvalidOperationException("Rejected schema preparation did not restore the required index and support objects.");
Console.WriteLine("SQL preparation contract rejection rolled back its schema changes.");
string permissionUser = "WayPointPermissionProbe" + Guid.NewGuid().ToString("N");
string quotedPermissionUser = $"[{permissionUser}]";
bool permissionUserCreated = false;
var permissionConnectionBuilder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlSchemaInspector.BuildConnectionString(profile)) { ApplicationIntent = Microsoft.Data.SqlClient.ApplicationIntent.ReadWrite };
var permissionProcs = new[]
{
    "dbo.WayPointCreateConnection", "dbo.WayPointUpdateConnection", "dbo.WayPointMoveConnections",
    "dbo.WayPointDeleteConnection", "dbo.WayPointDeleteConnections", "dbo.WayPointRestoreBatch",
    "dbo.WayPointListRestorableArchives"
};
var permissionTypes = new[] { "dbo.WayPointWriteValue", "dbo.WayPointMoveChange", "dbo.WayPointDeleteValue" };
await using (var permissionConnection = new Microsoft.Data.SqlClient.SqlConnection(permissionConnectionBuilder.ConnectionString))
{
    await permissionConnection.OpenAsync();
    try
    {
        await using (var create = permissionConnection.CreateCommand())
        {
            create.CommandText = $"CREATE USER {quotedPermissionUser} WITHOUT LOGIN;";
            await create.ExecuteNonQueryAsync();
            permissionUserCreated = true;
        }
        await using (var addRole = permissionConnection.CreateCommand())
        {
            addRole.CommandText = $"ALTER ROLE [WayPoint_Operators] ADD MEMBER {quotedPermissionUser};";
            await addRole.ExecuteNonQueryAsync();
        }
        if (!await CheckReadinessPermissionsAsUserAsync(permissionConnection, permissionUser))
            throw new InvalidOperationException("A WayPoint_Operators principal failed SQL readiness permissions.");

        await using (var executeAs = permissionConnection.CreateCommand())
        {
            executeAs.CommandText = $"EXECUTE AS USER=N'{permissionUser}';";
            await executeAs.ExecuteNonQueryAsync();
        }
        try
        {
            await using var triggerVisibility = permissionConnection.CreateCommand();
            triggerVisibility.CommandText = "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.triggers AS t WHERE t.object_id=OBJECT_ID(N'dbo.TR_WayPoint_tblCons_Revision') AND t.parent_id=OBJECT_ID(N'dbo.tblCons') AND t.is_disabled=0) THEN 1 ELSE 0 END;";
            if (Convert.ToInt32(await triggerVisibility.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("A restricted operator cannot see the enabled revision trigger metadata required for readiness.");
        }
        finally
        {
            await using var revert = permissionConnection.CreateCommand();
            revert.CommandText = "REVERT;";
            await revert.ExecuteNonQueryAsync();
        }

        foreach (var procedure in permissionProcs)
        {
            await using (var deny = permissionConnection.CreateCommand())
            {
                deny.CommandText = $"DENY EXECUTE ON OBJECT::{procedure} TO {quotedPermissionUser};";
                await deny.ExecuteNonQueryAsync();
            }
            if (await CheckReadinessPermissionsAsUserAsync(permissionConnection, permissionUser))
                throw new InvalidOperationException($"SQL readiness accepted a principal missing EXECUTE on {procedure}.");
            await using (var restore = permissionConnection.CreateCommand())
            {
                restore.CommandText = $"REVOKE EXECUTE ON OBJECT::{procedure} FROM {quotedPermissionUser};";
                await restore.ExecuteNonQueryAsync();
            }
        }
        foreach (var type in permissionTypes)
        foreach (var permission in new[] { "EXECUTE", "REFERENCES" })
        {
            await using (var deny = permissionConnection.CreateCommand())
            {
                deny.CommandText = $"DENY {permission} ON TYPE::{type} TO {quotedPermissionUser};";
                await deny.ExecuteNonQueryAsync();
            }
            if (await CheckReadinessPermissionsAsUserAsync(permissionConnection, permissionUser))
                throw new InvalidOperationException($"SQL readiness accepted a principal missing {permission} on type {type}.");
            await using (var restore = permissionConnection.CreateCommand())
            {
                restore.CommandText = $"REVOKE {permission} ON TYPE::{type} FROM {quotedPermissionUser};";
                await restore.ExecuteNonQueryAsync();
            }
        }
        await using (var denyArchiveDelete = permissionConnection.CreateCommand())
        {
            denyArchiveDelete.CommandText = $"DENY DELETE ON OBJECT::dbo.WayPointConnectionArchive TO {quotedPermissionUser};";
            await denyArchiveDelete.ExecuteNonQueryAsync();
        }
        if (!await CheckReadinessPermissionsAsUserAsync(permissionConnection, permissionUser))
            throw new InvalidOperationException("SQL readiness incorrectly requires DELETE permission on the recovery archive.");
        await using (var denyRevisionRead = permissionConnection.CreateCommand())
        {
            denyRevisionRead.CommandText = $"DENY SELECT ON OBJECT::dbo.WayPointWorkspaceRevision TO {quotedPermissionUser};";
            await denyRevisionRead.ExecuteNonQueryAsync();
        }
        if (await CheckReadinessPermissionsAsUserAsync(permissionConnection, permissionUser))
            throw new InvalidOperationException("SQL readiness accepted an operator that cannot read the shared workspace revision.");
        await using (var restoreRevisionRead = permissionConnection.CreateCommand())
        {
            restoreRevisionRead.CommandText = $"REVOKE SELECT ON OBJECT::dbo.WayPointWorkspaceRevision FROM {quotedPermissionUser};";
            await restoreRevisionRead.ExecuteNonQueryAsync();
        }
        foreach (var (tableName, verb) in new[]
        {
            ("dbo.tblCons", "INSERT"), ("dbo.tblCons", "UPDATE"), ("dbo.tblCons", "DELETE"),
            ("dbo.tblRoot", "INSERT"), ("dbo.tblRoot", "UPDATE"), ("dbo.tblRoot", "DELETE"),
            ("dbo.tblUpdate", "INSERT"), ("dbo.tblUpdate", "UPDATE"), ("dbo.tblUpdate", "DELETE"),
            ("dbo.WayPointConnectionArchive", "SELECT"), ("dbo.WayPointConnectionArchive", "INSERT"), ("dbo.WayPointConnectionArchive", "UPDATE"), ("dbo.WayPointConnectionArchive", "DELETE"),
            ("dbo.WayPointConnectionAudit", "INSERT"), ("dbo.WayPointConnectionAudit", "UPDATE"), ("dbo.WayPointConnectionAudit", "DELETE"),
            ("dbo.WayPointWorkspaceRevision", "INSERT"), ("dbo.WayPointWorkspaceRevision", "UPDATE"), ("dbo.WayPointWorkspaceRevision", "DELETE")
        })
        {
            await using var probe = permissionConnection.CreateCommand();
            probe.CommandText = $"EXECUTE AS USER=N'{permissionUser}'; SELECT HAS_PERMS_BY_NAME(N'{tableName}',N'OBJECT',N'{verb}'); REVERT;";
            var directPermission = await probe.ExecuteScalarAsync();
            if (directPermission is not null and not DBNull && Convert.ToInt32(directPermission, System.Globalization.CultureInfo.InvariantCulture) == 1)
                throw new InvalidOperationException($"WayPoint_Operators unexpectedly has direct {verb} on {tableName}.");
        }
        await using (var archiveSummary = permissionConnection.CreateCommand())
        {
            archiveSummary.CommandText = $"EXECUTE AS USER=N'{permissionUser}'; EXEC [dbo].[WayPointListRestorableArchives]; REVERT;";
            await archiveSummary.ExecuteNonQueryAsync();
        }
        var report = await new SqlSchemaInspector().InspectAsync(profile);
        var columns = report.Tables.Values.Single(table => table.Name.Equals("tblCons", StringComparison.OrdinalIgnoreCase)).ColumnDetails
            ?? throw new InvalidOperationException("The isolated SQL schema probe did not return column metadata.");
        var restrictedWriter = new SqlConnectionWriter(profile);
        var restrictedProbe = new ConnectionNode { Name = "WayPoint Restricted Role Probe", Protocol = "RDP", Host = "role-probe.example.test" };
        var values = SqlMutationProcedureInstaller.BuildValuesTable(restrictedWriter.GetValues(restrictedProbe, null, 0, includeCredentialColumns: true), columns);
        await using (var storedWrite = permissionConnection.CreateCommand())
        {
            storedWrite.CommandText = $"""
                BEGIN TRANSACTION;
                EXECUTE AS USER=N'{permissionUser}';
                EXEC [dbo].[WayPointCreateConnection] @Values=@Values;
                DECLARE @DeleteBatch uniqueidentifier=NEWID();
                DECLARE @DeleteRootId varchar(128)=NCHAR(123) + CONVERT(varchar(36),@ConnectionId) + NCHAR(125);
                DECLARE @DeleteRows [dbo].[WayPointDeleteValue];
                INSERT INTO @DeleteRows ([ConstantID],[ExpectedVersion])
                    SELECT [ConstantID],[WayPointRowVersion] FROM [dbo].[tblCons] WHERE [ConstantID]=@DeleteRootId;
                EXEC [dbo].[WayPointDeleteConnections] @RootId=@DeleteRootId,@ArchiveBatchId=@DeleteBatch,@Connections=@DeleteRows;
                SELECT
                    (SELECT [Actor] FROM [dbo].[WayPointConnectionAudit] WHERE [ConnectionId]=@ConnectionId AND [Operation]='CREATE') AS [CreateActor],
                    (SELECT COUNT(*) FROM [dbo].[WayPointConnectionAudit] WHERE [OperationId]=@DeleteBatch AND [Operation]='DELETE') AS [DeleteAuditCount];
                REVERT;
                SELECT (SELECT COUNT(*) FROM [dbo].[WayPointConnectionArchive] WHERE [ArchiveBatchId]=@DeleteBatch) AS [ArchivedCount];
                ROLLBACK TRANSACTION;
                """;
            storedWrite.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@Values", System.Data.SqlDbType.Structured)
            {
                TypeName = "dbo.WayPointWriteValue",
                Value = values
            });
            storedWrite.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@ConnectionId", System.Data.SqlDbType.UniqueIdentifier) { Value = restrictedProbe.Id });
            try
            {
                await using var result = await storedWrite.ExecuteReaderAsync();
                if (!await result.ReadAsync() || result.GetFieldValue<byte[]>(0).Length != 8 || !await result.NextResultAsync() || !await result.ReadAsync())
                    throw new InvalidOperationException("The restricted operator could not execute the database-owned create and batch-delete operations.");
                string auditActor = result.GetString(0);
                int deleteAuditCount = result.GetInt32(1);
                if (deleteAuditCount != 1)
                    throw new InvalidOperationException("The restricted operator's batch delete did not audit exactly one scoped row.");
                if (!await result.NextResultAsync() || !await result.ReadAsync())
                    throw new InvalidOperationException("The restricted operator's archive operation did not return its administrative verification result.");
                int archivedCount = result.GetInt32(0);
                if (archivedCount != 1)
                    throw new InvalidOperationException("The restricted operator's batch delete did not archive exactly one scoped row.");
                await result.DisposeAsync();
                await using var login = permissionConnection.CreateCommand();
                login.CommandText = "SELECT ORIGINAL_LOGIN();";
                string originalLogin = Convert.ToString(await login.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
                if (!auditActor.Equals(originalLogin, StringComparison.Ordinal))
                    throw new InvalidOperationException("The database-owned create procedure did not stamp the authenticated SQL login in its audit row.");
            }
            catch
            {
                await using var resetContext = permissionConnection.CreateCommand();
                resetContext.CommandText = $"IF USER_NAME()=N'{permissionUser}' REVERT; IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;";
                await resetContext.ExecuteNonQueryAsync();
                throw;
            }
        }
        Console.WriteLine("SQL readiness checks all procedure/type grants; restricted create and batch delete succeed, audit stamps ORIGINAL_LOGIN, and direct table writes are denied.");
    }
    finally
    {
        if (permissionUserCreated)
        {
            await using var cleanup = permissionConnection.CreateCommand();
            cleanup.CommandText = $"""
                BEGIN TRY REVERT; END TRY BEGIN CATCH END CATCH;
                DECLARE @roleId int=DATABASE_PRINCIPAL_ID(N'WayPoint_Operators'), @userId int=USER_ID(N'{permissionUser}');
                IF @userId IS NOT NULL AND @roleId IS NOT NULL AND EXISTS
                    (SELECT 1 FROM sys.database_role_members WHERE role_principal_id=@roleId AND member_principal_id=@userId)
                    ALTER ROLE [WayPoint_Operators] DROP MEMBER {quotedPermissionUser};
                IF @userId IS NOT NULL DROP USER {quotedPermissionUser};
                """;
            await cleanup.ExecuteNonQueryAsync();
            await using var verifyCleanup = permissionConnection.CreateCommand();
            verifyCleanup.CommandText = "SELECT CASE WHEN USER_ID(@name) IS NULL THEN 0 ELSE 1 END;";
            verifyCleanup.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@name", System.Data.SqlDbType.NVarChar, 128) { Value = permissionUser });
            if (Convert.ToInt32(await verifyCleanup.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) != 0)
                throw new InvalidOperationException("The temporary permission test principal was not removed.");
        }
    }
}
try
{
    await manager.InitializeEmptyDatabaseAsync(profile);
    throw new InvalidOperationException("Empty database initialization accepted a non-empty mRemoteNG schema.");
}
catch (InvalidOperationException ex) when (ex.Message.Contains("Initialization is available only", StringComparison.Ordinal)) { }
if (!await manager.IsReadyAsync(profile)) throw new InvalidOperationException("The non-empty initialization rejection changed the isolated schema.");
var writer = new SqlConnectionWriter(profile);
var reader = new SqlConnectionReader();
var defaultKeySnapshot = await reader.LoadAsync(profile, mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
bool defaultKeyAuthenticated = defaultKeySnapshot.SuppliedRootPasswordAuthenticated;
string? defaultKeyImportPassword = defaultKeyAuthenticated
    ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
    : null;
var defaultKeyImportWriter = new SqlConnectionWriter(profile, null, MRemoteNgSqlCredentialCrypto.DefaultRootKey);
var importOrdinalProbe = new ConnectionNode
{
    Name = $"WayPoint SQL import ordinal probe {Guid.NewGuid():N}",
    Protocol = "RDP",
    Host = "127.0.0.1",
    Port = 3389,
    RdpOptions = new RdpConnectionOptions()
};
string importFolderName = $"WayPoint SQL import folder probe {Guid.NewGuid():N}";
var importOrdinalItem = new SqlConnectionImportItem(importOrdinalProbe, [importFolderName], defaultKeyImportPassword);
var importSiblingProbe = new ConnectionNode
{
    Name = $"WayPoint SQL import sibling probe {Guid.NewGuid():N}",
    Protocol = "RDP",
    Host = "127.0.0.2",
    Port = 3389,
    RdpOptions = new RdpConnectionOptions()
};
string rollbackFolderName = $"WayPoint SQL import rollback probe {Guid.NewGuid():N}";
Guid rollbackConnectionId = Guid.NewGuid();
var rollbackProbeOne = new ConnectionNode
{
    Id = rollbackConnectionId,
    Name = $"WayPoint SQL rollback one {Guid.NewGuid():N}",
    Protocol = "RDP",
    Host = "127.0.0.3",
    Port = 3389,
    RdpOptions = new RdpConnectionOptions()
};
var rollbackProbeTwo = new ConnectionNode
{
    Id = rollbackConnectionId,
    Name = $"WayPoint SQL rollback two {Guid.NewGuid():N}",
    Protocol = "RDP",
    Host = "127.0.0.4",
    Port = 3389,
    RdpOptions = new RdpConnectionOptions()
};
try
{
    var firstImport = await defaultKeyImportWriter.ImportConnectionsAsync([importOrdinalItem], null);
    Require(firstImport.ImportedCount == 1 && firstImport.SkippedDuplicateCount == 0 && firstImport.CreatedFolderCount == 1,
        "A hosted SQL import inserts a new uniquely named connection.");
    if (defaultKeyAuthenticated)
    {
        var importedSnapshot = await reader.LoadAsync(profile, mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
        Require(importedSnapshot.Credentials.TryGetValue(importOrdinalProbe.Id, out var importedCredentials) &&
            importedCredentials.Password == defaultKeyImportPassword,
            "A hosted SQL import stores and reloads its password under the existing public default key without rotating it.");
        Console.WriteLine("SQL import password round-tripped under the existing public default key without rotation.");
    }
    else
    {
        Console.WriteLine("The public-default-key SQL import password probe was skipped because the approved fixture uses a private connection-list key.");
    }
    var reusedFolderImport = await defaultKeyImportWriter.ImportConnectionsAsync(
        [new SqlConnectionImportItem(importSiblingProbe, [importFolderName], null)], null);
    Require(reusedFolderImport.ImportedCount == 1 && reusedFolderImport.CreatedFolderCount == 0,
        "A hosted SQL import reuses one existing same-name destination folder.");
    var repeatedImport = await defaultKeyImportWriter.ImportConnectionsAsync([importOrdinalItem], null);
    Require(repeatedImport.ImportedCount == 0 && repeatedImport.SkippedDuplicateCount == 1,
        "A repeated hosted SQL import skips a matching name without changing the existing connection.");

    bool rolledBack = false;
    try
    {
        await defaultKeyImportWriter.ImportConnectionsAsync(
        [
            new SqlConnectionImportItem(rollbackProbeOne, [rollbackFolderName], null),
            new SqlConnectionImportItem(rollbackProbeTwo, [rollbackFolderName], null)
        ], null);
    }
    catch (DBConcurrencyException) { rolledBack = true; }
    var afterRollback = await reader.LoadAsync(profile);
    Require(rolledBack && !Flatten(afterRollback.Roots).Any(node => node.Id == rollbackConnectionId || node.Name == rollbackFolderName),
        "A failed hosted SQL import rolls back its earlier connection and newly created folder.");
}
finally
{
    var importCleanupSnapshot = await reader.LoadAsync(profile);
    foreach (string folderName in new[] { importFolderName, rollbackFolderName })
        if (Flatten(importCleanupSnapshot.Roots).FirstOrDefault(node => node.IsFolder && node.Name == folderName) is { } importedFolder)
            await defaultKeyImportWriter.DeleteSubtreeAsync(importedFolder, "WayPoint SQL import integration cleanup");
}
Console.WriteLine("Hosted SQL import insert, duplicate, folder reuse, rollback, and out-of-order reader checks passed.");
var ambiguousCommitProbe = new ConnectionNode
{
    Name = $"WayPoint ambiguous commit probe {Guid.NewGuid():N}",
    Protocol = "Folder"
};
var lostCommitAcknowledgement = new InvalidOperationException("Injected lost COMMIT acknowledgement after server commit.");
bool ambiguousCommitClassified = false;
try
{
    SqlConnectionWriter.CommitTestHook = async (transaction, cancellationToken) =>
    {
        await transaction.CommitAsync(cancellationToken);
        throw lostCommitAcknowledgement;
    };

    try
    {
        await writer.CreateAsync(ambiguousCommitProbe, null, "WayPoint ambiguous commit integration test");
        throw new InvalidOperationException("A lost COMMIT acknowledgement was reported as a successful create.");
    }
    catch (IOException ex) when (ReferenceEquals(ex.InnerException, lostCommitAcknowledgement))
    {
        ambiguousCommitClassified = ex.Message.Contains("outcome is unknown", StringComparison.OrdinalIgnoreCase) &&
            ex.Message.Contains("inspect the target records", StringComparison.OrdinalIgnoreCase) &&
            ex.Message.Contains("do not repeat the operation", StringComparison.OrdinalIgnoreCase);
        Require(ambiguousCommitClassified,
            "An ambiguous SQL COMMIT preserves the original exception and tells the user to inspect before retrying");
    }
    var committedDespiteLostAcknowledgement = Find(await reader.LoadAsync(profile), ambiguousCommitProbe.Id);
    Require(committedDespiteLostAcknowledgement.IsFolder && committedDespiteLostAcknowledgement.Name == ambiguousCommitProbe.Name,
        "A commit that succeeded before its acknowledgement was lost remains discoverable by its generated ID");
}
finally
{
    SqlConnectionWriter.CommitTestHook = null;
    var cleanupSnapshot = await reader.LoadAsync(profile);
    if (FindOrNull(cleanupSnapshot, ambiguousCommitProbe.Id) is { } committedProbe)
        await writer.DeleteSubtreeAsync(committedProbe, "WayPoint ambiguous commit integration cleanup");
}
Require(ambiguousCommitClassified,
    "SQL create surfaces an unknown commit outcome instead of inviting an unsafe retry");
Console.WriteLine("An injected lost COMMIT acknowledgement remains classified as unknown after rollback cleanup, and the committed row is inspectable by ID.");
string? rotationSourceKey = WindowsCredentialStore.ReadSqlConnectionListPassword(profile)?.Password;
string[] rotationKeyCandidates = [.. new[] { rotationSourceKey, MRemoteNgSqlCredentialCrypto.DefaultRootKey }
    .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).Distinct(StringComparer.Ordinal)];
bool rotationProbeRan = false;
string? verifiedFixtureRootKey = null;
foreach (string candidate in rotationKeyCandidates)
{
    var unlocked = await reader.LoadAsync(profile, mRemoteRootPassword: candidate);
    if (!unlocked.SuppliedRootPasswordAuthenticated) continue;
    verifiedFixtureRootKey = candidate;
    string replacementKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    rotationProbeRan = true;
    Require(unlocked.SuppliedRootPasswordAuthenticated,
        "A single dbo.tblRoot marker authenticates the current connection-list key");
    string? priorRevision = await reader.ReadRevisionAsync(profile, null);
    async Task VerifyRotatedCiphertextsAsync(SqlConnection connection, SqlTransaction transaction, string table, string expectedKey, int expectedRows, CancellationToken cancellationToken)
    {
        using var crypto = new SqlCredentialCryptoContext(expectedKey);
        string query = table == "tblCons"
            ? "SELECT [ConstantID],[Password],[RDGatewayPassword],[VNCProxyPassword] FROM [dbo].[tblCons];"
            : "SELECT [ConstantID],[Password],[RDGatewayPassword],[VNCProxyPassword] FROM [dbo].[WayPointConnectionArchive];";
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = query;
        int credentialRows = 0;
        await using var records = await command.ExecuteReaderAsync();
        while (await records.ReadAsync())
        {
            if (!Guid.TryParse(records.GetString(0), out Guid connectionId) || connectionId == Guid.Empty)
                throw new InvalidDataException("A credential rotation fixture row has an invalid connection ID.");
            bool hasCredential = false;
            for (int column = 1; column < records.FieldCount; column++)
            {
                if (records.IsDBNull(column)) continue;
                string cipher = records.GetString(column);
                if (cipher.Length == 0) continue;
                hasCredential = true;
                string plaintext = crypto.DecryptForConnection(cipher, connectionId,
                    column switch { 1 => "Password", 2 => "RDGatewayPassword", _ => "VNCProxyPassword" });
                if (plaintext.Length == 0) throw new InvalidDataException("A rotated credential unexpectedly decrypted to an empty value.");
            }
            if (hasCredential) credentialRows++;
        }
        if (credentialRows != expectedRows) throw new InvalidDataException("The rotation result count did not match the encrypted rows visible inside the transaction.");
    }

    SqlCredentialRotationService.BeforeCommitTestHook = async (connection, transaction, result, cancellationToken) =>
    {
        await using (var root = connection.CreateCommand())
        {
            root.Transaction = transaction;
            root.CommandText = "SELECT [Protected] FROM [dbo].[tblRoot];";
            string marker = Convert.ToString(await root.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            if (!MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(marker, replacementKey) || MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(marker, candidate))
                throw new InvalidDataException("The new root marker was not visible inside the credential rotation transaction.");
        }
        await VerifyRotatedCiphertextsAsync(connection, transaction, "tblCons", replacementKey, result.LiveConnectionsUpdated, cancellationToken);
        await VerifyRotatedCiphertextsAsync(connection, transaction, "WayPointConnectionArchive", replacementKey, result.ArchivedConnectionsUpdated, cancellationToken);
        throw new InvalidOperationException("Credential rotation transaction rollback verification.");
    };
    InvalidOperationException? confirmedRollbackFailure = null;
    try
    {
        await new SqlCredentialRotationService().RotateAsync(profile, null, candidate, replacementKey);
        throw new InvalidOperationException("The credential rotation rollback hook did not run.");
    }
    catch (InvalidOperationException ex) when (ex.Message == "Credential rotation transaction rollback verification.")
    { confirmedRollbackFailure = ex; }
    finally { SqlCredentialRotationService.BeforeCommitTestHook = null; }
    Require(confirmedRollbackFailure is not null && SqlCredentialRotationService.WasRollbackConfirmed(confirmedRollbackFailure) &&
        !SqlCredentialRotationService.HasUnknownOutcome(confirmedRollbackFailure),
        "A failure before COMMIT is reported only after SQL confirms its rollback");
    var afterRotationRollback = await reader.LoadAsync(profile, mRemoteRootPassword: candidate);
    Require(afterRotationRollback.SuppliedRootPasswordAuthenticated, "An injected key-rotation interruption rolls back the root marker");
    Require(await reader.ReadRevisionAsync(profile, null) == priorRevision, "An injected key-rotation interruption rolls back live credential rowversions and the SQL revision");

    if (!MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(candidate))
    {
    var rollbackFailureCredentialProbe = new ConnectionNode
    {
        Name = $"WayPoint rollback-failure rotation probe {Guid.NewGuid():N}",
        Protocol = "RDP",
        Host = "rollback-failure-rotation.example.test",
        Username = "waypoint-rollback-failure-probe"
    };
    const string rollbackFailurePassword = "synthetic-rollback-failure-password";
    const string rollbackFailureGatewayPassword = "synthetic-rollback-failure-gateway-password";
    var rollbackFailureWriter = new SqlConnectionWriter(profile, null, candidate);
    await rollbackFailureWriter.CreateWithCredentialsAsync(rollbackFailureCredentialProbe, null,
        "WayPoint rollback-failure rotation integration fixture",
        new SqlCredentialWriteInput(rollbackFailurePassword, rollbackFailureGatewayPassword));
    string rollbackFailureRevision = await reader.ReadRevisionAsync(profile, null)
        ?? throw new InvalidOperationException("The revision token is missing before rollback-failure rotation coverage.");
    string rollbackFailureReplacementKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var injectedRotationFailure = new InvalidOperationException("Injected pre-COMMIT rotation failure with an unconfirmed rollback.");
    SqlCredentialRotationRollbackOutcomeUnknownException? unconfirmedRotationRollback = null;
    async Task CleanupRollbackFailureFixtureAsync()
    {
        SqlCredentialRotationService.BeforeCommitTestHook = null;
        SqlCredentialRotationService.CommitAsyncTestHook = null;
        SqlCredentialRotationService.RollbackAsyncTestHook = null;
        var cleanupSnapshot = await reader.LoadAsync(profile, mRemoteRootPassword: candidate);
        string? cleanupKey = cleanupSnapshot.SuppliedRootPasswordAuthenticated ? candidate : null;
        if (cleanupKey is null)
        {
            cleanupSnapshot = await reader.LoadAsync(profile, mRemoteRootPassword: rollbackFailureReplacementKey);
            if (cleanupSnapshot.SuppliedRootPasswordAuthenticated) cleanupKey = rollbackFailureReplacementKey;
        }
        if (cleanupKey is not null && FindOrNull(cleanupSnapshot, rollbackFailureCredentialProbe.Id) is { } remainingRollbackFailureProbe)
            await new SqlConnectionWriter(profile, null, cleanupKey).DeleteSubtreeAsync(remainingRollbackFailureProbe,
                "WayPoint rollback-failure rotation integration cleanup");
    }
    try
    {
        SqlCredentialRotationService.BeforeCommitTestHook = async (connection, transaction, result, cancellationToken) =>
        {
            await using var root = connection.CreateCommand();
            root.Transaction = transaction;
            root.CommandText = "SELECT [Protected] FROM [dbo].[tblRoot];";
            string marker = Convert.ToString(await root.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            if (!MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(marker, rollbackFailureReplacementKey))
                throw new InvalidDataException("The replacement marker was not visible before injected rollback failure.");
            await VerifyRotatedCiphertextsAsync(connection, transaction, "tblCons", rollbackFailureReplacementKey, result.LiveConnectionsUpdated, cancellationToken);
            await VerifyRotatedCiphertextsAsync(connection, transaction, "WayPointConnectionArchive", rollbackFailureReplacementKey, result.ArchivedConnectionsUpdated, cancellationToken);
            throw injectedRotationFailure;
        };
        SqlCredentialRotationService.RollbackAsyncTestHook = (_, _) =>
            throw new IOException("Injected rollback acknowledgement failure.");
        try
        {
            await new SqlCredentialRotationService().RotateAsync(profile, null, candidate, rollbackFailureReplacementKey);
            throw new InvalidOperationException("The rollback-failure hook did not run.");
        }
        catch (SqlCredentialRotationRollbackOutcomeUnknownException ex) when (ReferenceEquals(ex.InnerException, injectedRotationFailure))
        {
            unconfirmedRotationRollback = ex;
        }
    }
    catch
    {
        await CleanupRollbackFailureFixtureAsync();
        throw;
    }
    finally
    {
        SqlCredentialRotationService.BeforeCommitTestHook = null;
        SqlCredentialRotationService.CommitAsyncTestHook = null;
        SqlCredentialRotationService.RollbackAsyncTestHook = null;
    }
    try
    {
        var observedRollbackUnknown = unconfirmedRotationRollback
            ?? throw new InvalidOperationException("The rotation rollback failure did not return an unknown-outcome exception.");
        Require(SqlCredentialRotationService.HasUnknownOutcome(observedRollbackUnknown) &&
            !SqlCredentialRotationService.WasRollbackConfirmed(observedRollbackUnknown) &&
            observedRollbackUnknown.Message.Contains("did not confirm", StringComparison.OrdinalIgnoreCase) &&
            !observedRollbackUnknown.Message.Contains("entire rotation was rolled back", StringComparison.OrdinalIgnoreCase),
            "A failed rollback acknowledgement returns a safe unknown-outcome message and preserves the original pre-COMMIT failure as its inner exception");
        var afterUnconfirmedRollback = await reader.LoadAsync(profile, mRemoteRootPassword: candidate);
        Require(afterUnconfirmedRollback.SuppliedRootPasswordAuthenticated &&
            afterUnconfirmedRollback.Credentials.TryGetValue(rollbackFailureCredentialProbe.Id, out var unchangedRollbackFailureCredentials) &&
            unchangedRollbackFailureCredentials.Password == rollbackFailurePassword &&
            unchangedRollbackFailureCredentials.GatewayPassword == rollbackFailureGatewayPassword,
            "A later reload confirms the old root key and generated live credential payload survived the unconfirmed rollback unchanged");
        var replacementAfterUnconfirmedRollback = await reader.LoadAsync(profile, mRemoteRootPassword: rollbackFailureReplacementKey);
        Require(!replacementAfterUnconfirmedRollback.SuppliedRootPasswordAuthenticated,
            "The replacement key does not authenticate after the injected pre-COMMIT failure");
        Require(await reader.ReadRevisionAsync(profile, null) == rollbackFailureRevision,
            "The unconfirmed rollback leaves the post-fixture SQL revision unchanged");
    }
    finally
    {
        await CleanupRollbackFailureFixtureAsync();
    }

    string cancelledReplacementKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    using (var rotationCancellation = new CancellationTokenSource())
    {
        SqlCredentialRotationService.BeforeCommitTestHook = async (connection, transaction, result, cancellationToken) =>
        {
            await using (var root = connection.CreateCommand())
            {
                root.Transaction = transaction;
                root.CommandText = "SELECT [Protected] FROM [dbo].[tblRoot];";
                string marker = Convert.ToString(await root.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) ?? "";
                if (!MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(marker, cancelledReplacementKey))
                    throw new InvalidDataException("The cancelled rotation marker was not visible before cancellation.");
            }
            await VerifyRotatedCiphertextsAsync(connection, transaction, "tblCons", cancelledReplacementKey, result.LiveConnectionsUpdated, cancellationToken);
            await VerifyRotatedCiphertextsAsync(connection, transaction, "WayPointConnectionArchive", cancelledReplacementKey, result.ArchivedConnectionsUpdated, cancellationToken);
            rotationCancellation.Cancel();
        };
        OperationCanceledException? confirmedCancellation = null;
        try
        {
            await new SqlCredentialRotationService().RotateAsync(profile, null, candidate, cancelledReplacementKey,
                rotationCancellation.Token);
            throw new InvalidOperationException("Cancellation immediately before commit was ignored.");
        }
        catch (OperationCanceledException ex) when (rotationCancellation.IsCancellationRequested)
        { confirmedCancellation = ex; }
        finally { SqlCredentialRotationService.BeforeCommitTestHook = null; }
        Require(confirmedCancellation is not null && SqlCredentialRotationService.WasRollbackConfirmed(confirmedCancellation) &&
            !SqlCredentialRotationService.HasUnknownOutcome(confirmedCancellation),
            "Cancellation before COMMIT is reported only after SQL confirms its rollback");
    }
    var afterCancelledRotation = await reader.LoadAsync(profile, mRemoteRootPassword: candidate);
    Require(afterCancelledRotation.SuppliedRootPasswordAuthenticated, "Cancellation after credential conversion rolls back the root marker");
    Require(await reader.ReadRevisionAsync(profile, null) == priorRevision, "Cancellation immediately before commit rolls back live credentials and revision");
    }
    else
    {
        Console.WriteLine("Credential-writing rotation probes were skipped because the approved populated test database uses mRemoteNG's public default key; they remain covered by disposable SQL CI.");
    }

    Console.WriteLine("Committed whole-workspace credential rotation is skipped on the populated shared LocalDB fixture; full success rotation runs only in the disposable SQL CI database.");
    break;
}
if (SqlCredentialRotationService.BeforeCommitTestHook is not null) SqlCredentialRotationService.BeforeCommitTestHook = null;
if (SqlCredentialRotationService.CommitAsyncTestHook is not null) SqlCredentialRotationService.CommitAsyncTestHook = null;
if (SqlCredentialRotationService.RollbackAsyncTestHook is not null) SqlCredentialRotationService.RollbackAsyncTestHook = null;
if (!rotationProbeRan) Console.WriteLine("SQL key-rotation transaction probe skipped: the current workspace key is not available in this test account; no database data was changed.");
string staleCredentialKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
static bool IsStaleCredentialKeyFailure(InvalidOperationException ex) =>
    ex.Message.Contains("connection-list key changed or no longer matches", StringComparison.Ordinal);
var staleKeyCreateProbe = new ConnectionNode
{
    Name = "WayPoint stale-key create probe " + Guid.NewGuid().ToString("N"),
    Protocol = "RDP",
    Host = "stale-key-create.example.test"
};
bool staleKeyCreateRejected = false;
try
{
    await new SqlConnectionWriter(profile, null, staleCredentialKey).CreateWithCredentialsAsync(
        staleKeyCreateProbe, null, "WayPoint SQL stale-key test",
        new SqlCredentialWriteInput("synthetic create credential", null));
}
catch (InvalidOperationException ex) when (IsStaleCredentialKeyFailure(ex))
{
    staleKeyCreateRejected = true;
}
finally
{
    if (staleKeyCreateProbe.SqlConstantId is not null)
    {
        await writer.UpdateWithCredentialsAsync(staleKeyCreateProbe, "WayPoint SQL stale-key probe cleanup",
            new SqlCredentialWriteInput(null, null, UpdatePassword: true));
        await writer.DeleteSubtreeAsync(staleKeyCreateProbe, "WayPoint SQL stale-key probe cleanup");
    }
}
Require(staleKeyCreateRejected,
    "SQL rejects a new encrypted credential when the supplied connection-list key no longer matches the locked root marker");

var staleKeyUpdateProbe = new ConnectionNode
{
    Name = "WayPoint stale-key update probe " + Guid.NewGuid().ToString("N"),
    Protocol = "RDP",
    Host = "stale-key-update.example.test"
};
await writer.CreateAsync(staleKeyUpdateProbe, null, "WayPoint SQL stale-key update probe");
bool staleKeyUpdateRejected = false;
try
{
    await new SqlConnectionWriter(profile, null, staleCredentialKey).UpdateWithCredentialsAsync(staleKeyUpdateProbe,
        "WayPoint SQL stale-key test", new SqlCredentialWriteInput("synthetic update credential", null, UpdatePassword: true));
}
catch (InvalidOperationException ex) when (IsStaleCredentialKeyFailure(ex))
{
    staleKeyUpdateRejected = true;
}
finally
{
    // The stale-key request is rejected before changing the probe row, so cleanup
    // only needs to remove that exact generated fixture; attempting an unrelated
    // credential-column update here adds a second write to an uncredentialed row.
    await writer.DeleteSubtreeAsync(staleKeyUpdateProbe, "WayPoint SQL stale-key probe cleanup");
}
Require(staleKeyUpdateRejected,
    "SQL rejects replacing an encrypted credential when the supplied connection-list key no longer matches the locked root marker");
Console.WriteLine("SQL credential create and update reject stale connection-list keys after taking the shared mutation lock; synthetic probe rows were safely cleared and archived.");
var refreshRecoveryWriter = new SqlConnectionWriter(profile, null, verifiedFixtureRootKey ?? MRemoteNgSqlCredentialCrypto.DefaultRootKey);
var refreshRecoveryProbe = new ConnectionNode
{
    Name = "WayPoint Post-Commit Refresh Recovery " + Guid.NewGuid().ToString("N"),
    Protocol = "RDP",
    Host = "post-commit-refresh-probe.example.test"
};
await refreshRecoveryWriter.CreateAsync(refreshRecoveryProbe, null, "WayPoint SQL refresh recovery probe");
bool refreshRecoveryProbeRemoved = false;
try
{
    SqlConnectionReader.AfterRowsReadTestHook = _ => throw new IOException("Injected post-commit tree refresh failure.");
    try
    {
        await reader.LoadAsync(profile, mRemoteRootPassword: verifiedFixtureRootKey ?? MRemoteNgSqlCredentialCrypto.DefaultRootKey);
        throw new InvalidOperationException("The injected post-commit tree refresh failure was not observed.");
    }
    catch (IOException ex) when (ex.Message == "Injected post-commit tree refresh failure.") { }
    finally { SqlConnectionReader.AfterRowsReadTestHook = null; }

    var recoveredRefresh = await reader.LoadAsync(profile, mRemoteRootPassword: verifiedFixtureRootKey ?? MRemoteNgSqlCredentialCrypto.DefaultRootKey);
    Require(Find(recoveredRefresh, refreshRecoveryProbe.Id).Host == refreshRecoveryProbe.Host,
        "A tree refresh failure after a committed SQL create leaves the saved row intact and the next refresh resynchronizes it");
    var refreshRecoveryArchiveId = await refreshRecoveryWriter.DeleteSubtreeAsync(Find(recoveredRefresh, refreshRecoveryProbe.Id),
        "WayPoint SQL refresh recovery cleanup");
    var refreshRecoveryArchive = (await refreshRecoveryWriter.GetRestorableArchivesAsync()).Single(batch => batch.Id == refreshRecoveryArchiveId);
    Require(refreshRecoveryArchive.ItemCount == 1,
        "Post-commit refresh recovery probe cleanup archives exactly the single committed fixture row");
    refreshRecoveryProbeRemoved = true;
}
finally
{
    SqlConnectionReader.AfterRowsReadTestHook = null;
    if (!refreshRecoveryProbeRemoved)
    {
        var remainingRefreshProbe = await reader.LoadAsync(profile, mRemoteRootPassword: verifiedFixtureRootKey ?? MRemoteNgSqlCredentialCrypto.DefaultRootKey);
        var remainingNode = FindOrNull(remainingRefreshProbe, refreshRecoveryProbe.Id);
        if (remainingNode is not null)
            await refreshRecoveryWriter.DeleteSubtreeAsync(remainingNode, "WayPoint SQL refresh recovery fallback cleanup");
    }
}
var afterRefreshRecoveryCleanup = await reader.LoadAsync(profile, mRemoteRootPassword: verifiedFixtureRootKey ?? MRemoteNgSqlCredentialCrypto.DefaultRootKey);
Require(FindOrNull(afterRefreshRecoveryCleanup, refreshRecoveryProbe.Id) is null,
    "Post-commit refresh recovery cleanup removes the live probe row while retaining only the normal recycle-bin archive");
Console.WriteLine("Post-commit SQL tree refresh failure preserved the committed row, a subsequent read resynchronized it, and the live fixture row was archived for cleanup.");
var sqlTreeReadTimer = Stopwatch.StartNew();
var initialSnapshot = await reader.LoadAsync(profile);
sqlTreeReadTimer.Stop();
Require(initialSnapshot.ConnectionCount > 0 && Flatten(initialSnapshot.Roots).All(node =>
    string.Equals(node.SqlWorkspaceIdentity, SqlWorkspaceKey.For(profile), StringComparison.OrdinalIgnoreCase)),
    "SQL tree rows carry the normalized server/database identity required by scoped writer operations");
Console.WriteLine($"SQL-backed LocalDB tree read: {initialSnapshot.ConnectionCount:N0} records in {sqlTreeReadTimer.Elapsed.TotalMilliseconds:N0} ms (current isolated fixture; no fixture rows added for this measurement).");
foreach (var staleProbe in Flatten(initialSnapshot.Roots).Where(node => node.Name == "WayPoint Consistent Snapshot Probe" || node.Name == "WayPoint Consistent Snapshot Probe Updated").ToArray())
    await writer.DeleteSubtreeAsync(staleProbe, "WayPoint SQL snapshot test stale-fixture cleanup");
if (Flatten(initialSnapshot.Roots).Any(node => node.Name == "WayPoint Consistent Snapshot Probe" || node.Name == "WayPoint Consistent Snapshot Probe Updated"))
    initialSnapshot = await reader.LoadAsync(profile);
int initialCount = initialSnapshot.ConnectionCount;
var rowsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var resumeRevision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var snapshotRaceConnection = new ConnectionNode { Name = "WayPoint Consistent Snapshot Probe", Protocol = "RDP", Host = "snapshot-probe.example.test" };
Task<SqlConnectionTreeReadResult>? pausedSnapshotTask = null;
Task? concurrentCreateTask = null;
try
{
    SqlConnectionReader.AfterRowsReadTestHook = async cancellationToken =>
    {
        rowsRead.TrySetResult();
        await resumeRevision.Task.WaitAsync(cancellationToken);
    };
    pausedSnapshotTask = reader.LoadAsync(profile);
    await rowsRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
    concurrentCreateTask = writer.CreateAsync(snapshotRaceConnection, null, "WayPoint SQL snapshot race test");
    await Task.Delay(200);
    Require(!concurrentCreateTask.IsCompleted, "A concurrent create cannot commit between the SQL tree rows and revision reads");
    resumeRevision.TrySetResult();
    var consistentSnapshot = await pausedSnapshotTask.WaitAsync(TimeSpan.FromSeconds(10));
    await concurrentCreateTask.WaitAsync(TimeSpan.FromSeconds(10));
    SqlConnectionReader.AfterRowsReadTestHook = null;
    var updatedSnapshot = await reader.LoadAsync(profile);
    Require(consistentSnapshot.ConnectionCount == initialSnapshot.ConnectionCount && consistentSnapshot.Revision == initialSnapshot.Revision &&
        FindOrNull(consistentSnapshot, snapshotRaceConnection.Id) is null && updatedSnapshot.Revision != consistentSnapshot.Revision &&
        FindOrNull(updatedSnapshot, snapshotRaceConnection.Id) is not null,
        "SQL tree and revision come from one serializable snapshot; the next poll sees a write committed immediately afterward");
}
finally
{
    resumeRevision.TrySetResult();
    SqlConnectionReader.AfterRowsReadTestHook = null;
    if (pausedSnapshotTask is not null)
    {
        try { await pausedSnapshotTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
    }
    if (concurrentCreateTask is not null) await concurrentCreateTask.WaitAsync(TimeSpan.FromSeconds(10));
}
Console.WriteLine("SQL snapshot interleaving holds one revision across rows, then observes a concurrent create on the next poll.");
// Exercise update and delete at the same materialization/revision boundary. These mutations
// must wait for the reader transaction, so the paused snapshot is internally consistent and
// the next poll observes the newly committed state.
foreach (string mutation in new[] { "update", "delete" })
{
    var beforeMutation = await reader.LoadAsync(profile);
    var currentProbe = Find(beforeMutation, snapshotRaceConnection.Id);
    var mutationRowsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var resumeMutationRevision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<SqlConnectionTreeReadResult>? pausedMutationSnapshot = null;
    Task? concurrentMutationTask = null;
    try
    {
        SqlConnectionReader.AfterRowsReadTestHook = async cancellationToken =>
        {
            mutationRowsRead.TrySetResult();
            await resumeMutationRevision.Task.WaitAsync(cancellationToken);
        };
        pausedMutationSnapshot = reader.LoadAsync(profile);
        await mutationRowsRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (mutation == "update")
        {
            currentProbe.Name = "WayPoint Consistent Snapshot Probe Updated";
            concurrentMutationTask = writer.UpdateAsync(currentProbe, "WayPoint SQL snapshot update race test");
        }
        else
        {
            concurrentMutationTask = writer.DeleteSubtreeAsync(currentProbe, "WayPoint SQL snapshot delete race test");
        }
        await Task.Delay(200);
        Require(!concurrentMutationTask.IsCompleted, $"A concurrent SQL {mutation} cannot commit between the SQL tree rows and revision reads");
        resumeMutationRevision.TrySetResult();
        var consistentSnapshot = await pausedMutationSnapshot.WaitAsync(TimeSpan.FromSeconds(10));
        await concurrentMutationTask.WaitAsync(TimeSpan.FromSeconds(10));
        SqlConnectionReader.AfterRowsReadTestHook = null;
        var subsequentSnapshot = await reader.LoadAsync(profile);
        if (mutation == "update")
        {
            Require(Find(consistentSnapshot, snapshotRaceConnection.Id).Name == "WayPoint Consistent Snapshot Probe" &&
                Find(subsequentSnapshot, snapshotRaceConnection.Id).Name == "WayPoint Consistent Snapshot Probe Updated" &&
                subsequentSnapshot.Revision != consistentSnapshot.Revision,
                "SQL snapshot returns the pre-update row and revision together; the next poll observes the update");
        }
        else
        {
            Require(FindOrNull(consistentSnapshot, snapshotRaceConnection.Id) is not null &&
                FindOrNull(subsequentSnapshot, snapshotRaceConnection.Id) is null &&
                subsequentSnapshot.Revision != consistentSnapshot.Revision,
                "SQL snapshot returns the pre-delete row and revision together; the next poll observes the delete");
        }
    }
    finally
    {
        resumeMutationRevision.TrySetResult();
        SqlConnectionReader.AfterRowsReadTestHook = null;
        if (pausedMutationSnapshot is not null)
        {
            try { await pausedMutationSnapshot.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
        }
        if (concurrentMutationTask is not null) await concurrentMutationTask.WaitAsync(TimeSpan.FromSeconds(10));
        if (mutation == "delete")
        {
            var cleanupSnapshot = await reader.LoadAsync(profile);
            if (FindOrNull(cleanupSnapshot, snapshotRaceConnection.Id) is { } remainingProbe)
                await writer.DeleteSubtreeAsync(remainingProbe, "WayPoint SQL snapshot delete race cleanup");
        }
    }
}
Console.WriteLine("SQL create, edit and delete snapshot interleavings preserve row/revision consistency and appear on the next poll.");
var secondConcurrentWriter = new SqlConnectionWriter(profile);
var concurrentCreateA = new ConnectionNode { Name = $"WayPoint concurrent writer A {Guid.NewGuid():N}", Protocol = "Folder" };
var concurrentCreateB = new ConnectionNode { Name = $"WayPoint concurrent writer B {Guid.NewGuid():N}", Protocol = "Folder" };
try
{
    await Task.WhenAll(
        writer.CreateAsync(concurrentCreateA, null, "WayPoint independent connection A"),
        secondConcurrentWriter.CreateAsync(concurrentCreateB, null, "WayPoint independent connection B"));
    var concurrentSnapshot = await reader.LoadAsync(profile);
    var concurrentLoadedA = Find(concurrentSnapshot, concurrentCreateA.Id);
    var concurrentLoadedB = Find(concurrentSnapshot, concurrentCreateB.Id);
    Require(concurrentLoadedA.IsFolder && concurrentLoadedB.IsFolder &&
        concurrentLoadedA.SqlRowVersion is { Length: 8 } && concurrentLoadedB.SqlRowVersion is { Length: 8 },
        "Two independent SQL writer instances can concurrently create distinct root folders without losing either record");
}
finally
{
    var concurrentCleanupSnapshot = await reader.LoadAsync(profile);
    foreach (var id in new[] { concurrentCreateA.Id, concurrentCreateB.Id })
        if (FindOrNull(concurrentCleanupSnapshot, id) is { } concurrentProbe)
            await writer.DeleteSubtreeAsync(concurrentProbe, "WayPoint concurrent create cleanup");
}
Console.WriteLine("Two independent SQL writers concurrently created and verified distinct records.");
var folderA = new ConnectionNode { Name = "WayPoint CRUD Verification A", Protocol = "Folder",
    DefaultRdpOptions = new RdpConnectionOptions(Domain: "FOLDER", GatewayHost: "folder-gateway.example.test",
        GatewayUsage: RdpGatewayUsageMethod.Detect, RedirectClipboard: false, ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn), InheritRdpOptions = false };
folderA.RdpOptions = folderA.DefaultRdpOptions;
var folderB = new ConnectionNode
{
    Name = "WayPoint CRUD Verification B", Protocol = "Folder", DefaultPort = 2222, DefaultUsername = "ssh-folder-user",
    DefaultRdpOptions = new RdpConnectionOptions(Domain: "ARCHIVE-FOLDER", DesktopWidth: 1440, DesktopHeight: 900,
        ColorDepth: 24, GatewayHost: "archive-folder-gateway.example.test", GatewayUsage: RdpGatewayUsageMethod.Detect,
        RedirectClipboard: false, ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn),
    DefaultSshOptions = new SshConnectionOptions(ConnectionTimeoutSeconds: 55, KeepAliveIntervalSeconds: 75,
        TerminalType: "screen-256color", TerminalColumns: 132, TerminalRows: 48),
    InheritRdpOptions = false, InheritSshOptions = false
};
folderB.RdpOptions = folderB.DefaultRdpOptions;
var connection = new ConnectionNode { Name = "WayPoint CRUD Verification Host", Protocol = "RDP", Host = "crud-check.example.test", Port = 3389, Username = "waypoint-test",
    RdpOptions = new RdpConnectionOptions(Domain: "TEST", DesktopWidth: 1600, DesktopHeight: 900, ColorDepth: 24,
        RedirectClipboard: false, RedirectDrives: true, RedirectPrinters: true, GatewayHost: "gateway.example.test",
        GatewayUsage: RdpGatewayUsageMethod.Always, GatewayAuthentication: RdpGatewayAuthentication.Any,
        AudioRedirection: RdpAudioRedirection.Disabled, RedirectMicrophone: true, EnableNetworkLevelAuthentication: false,
        UseMultipleMonitors: true, GatewayUsername: "gw-user", GatewayDomain: "GW", UseConnectionCredentials: false, SmartSizing: true,
        ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn) };
string noDonorProtocol = "WP" + Guid.NewGuid().ToString("N")[..28];
var noDonorConnection = new ConnectionNode { Name = "WayPoint No Donor Verification Host", Protocol = noDonorProtocol, Host = "no-donor-check.example.test", Port = 3390, Username = "waypoint-test" };
var sqlMutationTimings = new List<(string Operation, double Milliseconds)>();
var sshTransportOptions = new SshConnectionOptions(ConnectionTimeoutSeconds: 42, KeepAliveIntervalSeconds: 67,
    TerminalType: "screen-256color", TerminalColumns: 156, TerminalRows: 52);
string sshFingerprint = string.Join(":", Enumerable.Repeat("AB", 32));
var sshConnection = new ConnectionNode
{
    Name = "WayPoint CRUD Verification SSH Host", Protocol = "SSH", Host = "ssh-crud-check.example.test", Port = 2222,
    Username = "ssh-waypoint-test", HostKeyFingerprint = sshFingerprint, SshOptions = sshTransportOptions,
    InheritSshOptions = false, RdpOptions = new RdpConnectionOptions()
};
bool canWriteFixtureCredentials = verifiedFixtureRootKey is not null &&
    !MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(verifiedFixtureRootKey);
string? archiveTestPassword = !canWriteFixtureCredentials ? null : Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
string? archiveTestGatewayPassword = !canWriteFixtureCredentials ? null : Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
var credentialWriter = !canWriteFixtureCredentials ? null : new SqlConnectionWriter(profile, null, verifiedFixtureRootKey);

try
{
    await writer.CreateAsync(folderA, null, "WayPoint SQL integration test");
    await writer.CreateAsync(folderB, null, "WayPoint SQL integration test");
    var beforeNoDonorCreate = await reader.LoadAsync(profile);
    Require(!Flatten(beforeNoDonorCreate.Roots).Any(node => !node.IsFolder && node.Protocol == noDonorConnection.Protocol),
        "The generated test protocol has no compatible donor connection");
    var createTimer = Stopwatch.StartNew();
    await writer.CreateAsync(noDonorConnection, Find(beforeNoDonorCreate, folderA.Id), "WayPoint SQL integration test");
    createTimer.Stop();
    sqlMutationTimings.Add(("create", createTimer.Elapsed.TotalMilliseconds));
    var afterNoDonorCreate = Find(await reader.LoadAsync(profile), noDonorConnection.Id);
    Require(afterNoDonorCreate.Protocol == noDonorConnection.Protocol && afterNoDonorCreate.Host == noDonorConnection.Host,
        "SQL creates a connection directly when the schema needs no donor values and no row has a matching protocol");
    connection.InheritRdpOptions = false;
    if (credentialWriter is not null && archiveTestPassword is not null && archiveTestGatewayPassword is not null)
        await credentialWriter.CreateWithCredentialsAsync(connection, folderA, "WayPoint SQL integration test",
            new SqlCredentialWriteInput(archiveTestPassword, archiveTestGatewayPassword));
    else
        await writer.CreateAsync(connection, folderA, "WayPoint SQL integration test");
    await writer.CreateAsync(sshConnection, folderB, "WayPoint SQL integration test");
    string? revisionBeforeExternalWrite = await reader.ReadRevisionAsync(profile, null);
    await using (var sql = new Microsoft.Data.SqlClient.SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await sql.OpenAsync();
        await using var command = sql.CreateCommand();
        command.CommandText = "UPDATE [dbo].[tblCons] SET [Name]=[Name] WHERE [ConstantID]=@id;";
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@id", System.Data.SqlDbType.VarChar, 128) { Value = connection.SqlConstantId! });
        Require(await command.ExecuteNonQueryAsync() == 1, "The isolated external-writer revision probe targets exactly one generated row");
    }
    string? revisionAfterExternalWrite = await reader.ReadRevisionAsync(profile, null);
    Require(revisionBeforeExternalWrite is not null && revisionAfterExternalWrite is not null && revisionBeforeExternalWrite != revisionAfterExternalWrite,
        "The database trigger advances the singleton revision for a direct SQL writer");
    var optionsCheck = Find(await reader.LoadAsync(profile), connection.Id);
    Require(optionsCheck.RdpOptions == connection.RdpOptions, "Complete SQL RDP options survive reload");
    var sshOptionsCheck = Find(await reader.LoadAsync(profile), sshConnection.Id);
    Require(sshOptionsCheck.HostKeyFingerprint == sshFingerprint && sshOptionsCheck.SshOptions == sshTransportOptions &&
        !sshOptionsCheck.InheritSshOptions, "SQL reload preserves the SSH pin, full transport settings, and inheritance override");
    var folderOptionsCheck = Find(await reader.LoadAsync(profile), folderA.Id);
    Require(folderOptionsCheck.DefaultRdpOptions == folderA.DefaultRdpOptions && !folderOptionsCheck.InheritRdpOptions,
        $"SQL folder RDP defaults/inheritance mismatch: expected={folderA.DefaultRdpOptions}; actual={folderOptionsCheck.DefaultRdpOptions}; inherit={folderOptionsCheck.InheritRdpOptions}");
    var archiveFolderOptionsCheck = Find(await reader.LoadAsync(profile), folderB.Id);
    Require(archiveFolderOptionsCheck.DefaultPort == folderB.DefaultPort && archiveFolderOptionsCheck.DefaultUsername == folderB.DefaultUsername &&
        archiveFolderOptionsCheck.DefaultRdpOptions == folderB.DefaultRdpOptions && archiveFolderOptionsCheck.DefaultSshOptions == folderB.DefaultSshOptions &&
        !archiveFolderOptionsCheck.InheritRdpOptions && !archiveFolderOptionsCheck.InheritSshOptions,
        "SQL folder reload preserves port/user defaults, complete SSH/RDP defaults, and inheritance settings");

    var audioDefaults = new RdpConnectionOptions(AudioRedirection: RdpAudioRedirection.Disabled, RedirectMicrophone: false);
    var audioDefaultsFolder = new ConnectionNode
    {
        Name = $"WayPoint audio inheritance folder {Guid.NewGuid():N}", Protocol = "Folder",
        DefaultRdpOptions = audioDefaults, RdpOptions = audioDefaults, InheritRdpOptions = false
    };
    var soundOnlyInherits = new ConnectionNode
    {
        Name = "WayPoint sound-only inheritance probe", Protocol = "RDP", Host = "sound-inheritance.example.test",
        RdpOptions = new RdpConnectionOptions(AudioRedirection: RdpAudioRedirection.PlayOnRemote, RedirectMicrophone: true),
        InheritRdpOptions = false, InheritRdpAudio = false, InheritRdpAudioOutput = true, InheritRdpMicrophone = false
    };
    var microphoneOnlyInherits = new ConnectionNode
    {
        Name = "WayPoint microphone-only inheritance probe", Protocol = "RDP", Host = "microphone-inheritance.example.test",
        RdpOptions = new RdpConnectionOptions(AudioRedirection: RdpAudioRedirection.PlayOnRemote, RedirectMicrophone: false),
        InheritRdpOptions = false, InheritRdpAudio = false, InheritRdpAudioOutput = false, InheritRdpMicrophone = true
    };
    await writer.CreateAsync(audioDefaultsFolder, folderA, "WayPoint SQL audio-inheritance verification");
    await writer.CreateAsync(soundOnlyInherits, audioDefaultsFolder, "WayPoint SQL audio-inheritance verification");
    await writer.CreateAsync(microphoneOnlyInherits, audioDefaultsFolder, "WayPoint SQL audio-inheritance verification");
    RdpConnectionOptions ResolvePersistedAudio(ConnectionNode child, RdpConnectionOptions parentDefaults)
    {
        var flags = child.SqlInheritanceFlags;
        return child.RdpOptions with
        {
            AudioRedirection = flags?.GetValueOrDefault("InheritRedirectSound") == true
                ? parentDefaults.AudioRedirection : child.RdpOptions.AudioRedirection,
            RedirectMicrophone = flags?.GetValueOrDefault("InheritRedirectAudioCapture") == true
                ? parentDefaults.RedirectMicrophone : child.RdpOptions.RedirectMicrophone
        };
    }
    var initialAudioTree = await reader.LoadAsync(profile);
    var initialAudioFolder = Find(initialAudioTree, audioDefaultsFolder.Id);
    var initialSoundChild = Find(initialAudioTree, soundOnlyInherits.Id);
    var initialMicrophoneChild = Find(initialAudioTree, microphoneOnlyInherits.Id);
    var initialSoundEffective = ResolvePersistedAudio(initialSoundChild, initialAudioFolder.DefaultRdpOptions!);
    var initialMicrophoneEffective = ResolvePersistedAudio(initialMicrophoneChild, initialAudioFolder.DefaultRdpOptions!);
    Require(initialSoundChild.SqlInheritanceFlags?.GetValueOrDefault("InheritRedirectSound") == true &&
        initialSoundChild.SqlInheritanceFlags?.GetValueOrDefault("InheritRedirectAudioCapture") == false &&
        initialSoundEffective.AudioRedirection == RdpAudioRedirection.Disabled && initialSoundEffective.RedirectMicrophone,
        "A SQL round trip preserves sound-output-only inheritance while retaining the explicit microphone value");
    Require(initialMicrophoneChild.SqlInheritanceFlags?.GetValueOrDefault("InheritRedirectSound") == false &&
        initialMicrophoneChild.SqlInheritanceFlags?.GetValueOrDefault("InheritRedirectAudioCapture") == true &&
        initialMicrophoneEffective.AudioRedirection == RdpAudioRedirection.PlayOnRemote && !initialMicrophoneEffective.RedirectMicrophone,
        "A SQL round trip preserves microphone-only inheritance while retaining the explicit sound-output value");

    var changedAudioDefaults = initialAudioFolder.DefaultRdpOptions! with
    {
        AudioRedirection = RdpAudioRedirection.PlayOnClient,
        RedirectMicrophone = true
    };
    initialAudioFolder.DefaultRdpOptions = changedAudioDefaults;
    initialAudioFolder.RdpOptions = changedAudioDefaults;
    await writer.UpdateAsync(initialAudioFolder, "WayPoint SQL audio-inheritance folder-default update");
    var changedAudioTree = await reader.LoadAsync(profile);
    var changedAudioFolder = Find(changedAudioTree, audioDefaultsFolder.Id);
    var changedSoundChild = Find(changedAudioTree, soundOnlyInherits.Id);
    var changedMicrophoneChild = Find(changedAudioTree, microphoneOnlyInherits.Id);
    var changedSoundEffective = ResolvePersistedAudio(changedSoundChild, changedAudioFolder.DefaultRdpOptions!);
    var changedMicrophoneEffective = ResolvePersistedAudio(changedMicrophoneChild, changedAudioFolder.DefaultRdpOptions!);
    Require(changedSoundEffective.AudioRedirection == RdpAudioRedirection.PlayOnClient && changedSoundEffective.RedirectMicrophone &&
        changedSoundChild.RdpOptions.RedirectMicrophone == initialSoundChild.RdpOptions.RedirectMicrophone,
        "Changing folder defaults changes inherited sound output only; the child's explicit microphone stays unchanged");
    Require(changedMicrophoneEffective.AudioRedirection == RdpAudioRedirection.PlayOnRemote && changedMicrophoneEffective.RedirectMicrophone &&
        changedMicrophoneChild.RdpOptions.AudioRedirection == initialMicrophoneChild.RdpOptions.AudioRedirection,
        "Changing folder defaults changes inherited microphone only; the child's explicit sound output stays unchanged");
    Require(folderA.SqlRowVersion is { Length: 8 } && folderB.SqlRowVersion is { Length: 8 } &&
        connection.SqlRowVersion is { Length: 8 } && sshConnection.SqlRowVersion is { Length: 8 }, "SQL creates return rowversions");

    var inheritedGatewayNode = new ConnectionNode { Name = "WayPoint inherited gateway override fixture", Protocol = "RDP", Host = "inheritance-check.example.test", InheritRdpOptions = true };
    await writer.CreateAsync(inheritedGatewayNode, folderA, "WayPoint SQL inheritance verification");
    var inheritedGatewaySnapshot = Find(await reader.LoadAsync(profile), inheritedGatewayNode.Id);
    Require(inheritedGatewaySnapshot.SqlInheritanceFlags?.GetValueOrDefault("InheritRDPAuthenticationLevel") == true &&
        folderOptionsCheck.DefaultRdpOptions?.ServerAuthenticationLevel == RdpServerAuthenticationLevel.Warn,
        "SQL RDP server-authentication inheritance flag and folder default round-trip");
    var explicitGatewayOptions = (folderOptionsCheck.DefaultRdpOptions! with { GatewayHost = "connection-gateway.example.test", GatewayUsage = RdpGatewayUsageMethod.Always });
    var gatewayOverrideCandidate = new ConnectionNode
    {
        Id = inheritedGatewaySnapshot.Id, SqlConstantId = inheritedGatewaySnapshot.SqlConstantId,
        SqlRowVersion = inheritedGatewaySnapshot.SqlRowVersion?.ToArray(), SqlWorkspaceIdentity = inheritedGatewaySnapshot.SqlWorkspaceIdentity,
        SqlOriginalNode = inheritedGatewaySnapshot,
        Name = inheritedGatewaySnapshot.Name, Protocol = inheritedGatewaySnapshot.Protocol, Host = inheritedGatewaySnapshot.Host,
        Port = inheritedGatewaySnapshot.Port, Username = inheritedGatewaySnapshot.Username, Notes = inheritedGatewaySnapshot.Notes,
        RdpOptions = explicitGatewayOptions, SshOptions = inheritedGatewaySnapshot.SshOptions,
        InheritRdpOptions = false, InheritRdpDomain = true, InheritRdpDisplay = true, InheritRdpColorDepth = true,
        InheritRdpRedirection = true, InheritRdpGateway = false, InheritRdpAudio = true, InheritRdpSecurity = true,
        SqlInheritanceFlags = inheritedGatewaySnapshot.SqlInheritanceFlags,
        SqlOriginalInheritanceGroups = inheritedGatewaySnapshot.SqlOriginalInheritanceGroups
    };
    await writer.UpdateAsync(gatewayOverrideCandidate, "WayPoint SQL inheritance verification");
    var gatewayOverrideReloaded = Find(await reader.LoadAsync(profile), inheritedGatewayNode.Id);
    Require(!gatewayOverrideReloaded.InheritRdpGateway && gatewayOverrideReloaded.InheritRdpDomain && gatewayOverrideReloaded.InheritRdpDisplay &&
        gatewayOverrideReloaded.RdpOptions.GatewayHost == "connection-gateway.example.test",
        "Clearing only gateway inheritance persists its explicit gateway while preserving unrelated inherited groups");

    async Task<long> ReadConnectionAuditCountAsync(Guid id)
    {
        await using var sql = new Microsoft.Data.SqlClient.SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
        await sql.OpenAsync();
        await using var command = sql.CreateCommand();
        command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[WayPointConnectionAudit] WHERE [ConnectionId]=@id;";
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@id", System.Data.SqlDbType.UniqueIdentifier) { Value = id });
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    var created = Find(await reader.LoadAsync(profile), connection.Id);
    byte[] versionBeforeOversizedName = created.SqlRowVersion!.ToArray();
    string nameBeforeOversizedName = created.Name;
    long auditBeforeOversizedName = await ReadConnectionAuditCountAsync(connection.Id);
    created.Name = new string('N', 129);
    try
    {
        await writer.UpdateAsync(created, "WayPoint SQL length verification");
        throw new InvalidOperationException("The SQL writer accepted a name beyond the legacy varchar(128) limit.");
    }
    catch (InvalidDataException) { }
    var afterOversizedName = Find(await reader.LoadAsync(profile), connection.Id);
    Require(afterOversizedName.Name == nameBeforeOversizedName && afterOversizedName.SqlRowVersion!.SequenceEqual(versionBeforeOversizedName) &&
        await ReadConnectionAuditCountAsync(connection.Id) == auditBeforeOversizedName,
        "An overlength SQL name is rejected without changing the stored value, rowversion or audit");

    created = afterOversizedName;
    created.Name = new string('N', 128);
    await writer.UpdateAsync(created, "WayPoint SQL exact-size verification");
    created = Find(await reader.LoadAsync(profile), connection.Id);
    Require(created.Name == new string('N', 128), "A SQL name exactly at the legacy varchar(128) limit round-trips without truncation");
    created.Name = nameBeforeOversizedName;
    await writer.UpdateAsync(created, "WayPoint SQL exact-size verification");
    created = Find(await reader.LoadAsync(profile), connection.Id);

    string unsupportedUnicodeName = new string('漢', 128);
    byte[] versionBeforeUnicodeName = created.SqlRowVersion!.ToArray();
    long auditBeforeUnicodeName = await ReadConnectionAuditCountAsync(connection.Id);
    created.Name = unsupportedUnicodeName;
    try
    {
        await writer.UpdateAsync(created, "WayPoint SQL encoding verification");
    }
    catch (InvalidDataException) { }
    var afterUnicodeName = Find(await reader.LoadAsync(profile), connection.Id);
    bool unicodeRoundTripped = afterUnicodeName.Name == unsupportedUnicodeName;
    bool unicodeRejectedCleanly = afterUnicodeName.Name == nameBeforeOversizedName &&
        afterUnicodeName.SqlRowVersion!.SequenceEqual(versionBeforeUnicodeName) &&
        await ReadConnectionAuditCountAsync(connection.Id) == auditBeforeUnicodeName;
    Require(unicodeRoundTripped || unicodeRejectedCleanly,
        "A non-ASCII SQL name either round-trips exactly or is rejected without changing data, rowversion or audit");
    created = afterUnicodeName;
    if (unicodeRoundTripped)
    {
        created.Name = nameBeforeOversizedName;
        await writer.UpdateAsync(created, "WayPoint SQL encoding verification cleanup");
        created = Find(await reader.LoadAsync(profile), connection.Id);
    }

    byte[] versionBeforeOversizedHost = created.SqlRowVersion!.ToArray();
    string hostBeforeOversizedHost = created.Host;
    long auditBeforeOversizedHost = await ReadConnectionAuditCountAsync(connection.Id);
    created.Host = new string('h', 513);
    try
    {
        await writer.UpdateAsync(created, "WayPoint SQL host-size verification");
        throw new InvalidOperationException("The SQL writer accepted a hostname beyond the legacy varchar(512) limit.");
    }
    catch (InvalidDataException) { }
    var afterOversizedHost = Find(await reader.LoadAsync(profile), connection.Id);
    Require(afterOversizedHost.Host == hostBeforeOversizedHost && afterOversizedHost.SqlRowVersion!.SequenceEqual(versionBeforeOversizedHost) &&
        await ReadConnectionAuditCountAsync(connection.Id) == auditBeforeOversizedHost,
        "An overlength SQL hostname is rejected without changing the endpoint, rowversion or audit");

    created = afterOversizedHost;
    created.Host = new string('h', 512);
    await writer.UpdateAsync(created, "WayPoint SQL exact-size verification");
    created = Find(await reader.LoadAsync(profile), connection.Id);
    Require(created.Host == new string('h', 512), "A SQL hostname exactly at the legacy varchar(512) limit round-trips without truncation");
    created.Host = "crud-check.example.test";
    await writer.UpdateAsync(created, "WayPoint SQL exact-size verification");
    created = Find(await reader.LoadAsync(profile), connection.Id);

    var sqlConnectionTable = (await new SqlSchemaInspector().InspectAsync(profile)).Tables.Values
        .Single(table => table.Name.Equals("tblCons", StringComparison.OrdinalIgnoreCase));
    var descriptionColumn = sqlConnectionTable.ColumnDetails!.Single(column => column.Name.Equals("Description", StringComparison.OrdinalIgnoreCase));
    int descriptionLimit = descriptionColumn.MaxLengthBytes == -1
        ? SqlConnectionReader.MaximumTextFieldCharacters
        : descriptionColumn.DataType.Equals("nvarchar", StringComparison.OrdinalIgnoreCase) || descriptionColumn.DataType.Equals("nchar", StringComparison.OrdinalIgnoreCase)
            ? descriptionColumn.MaxLengthBytes / 2
            : descriptionColumn.MaxLengthBytes;
    descriptionLimit = Math.Min(descriptionLimit, SqlConnectionReader.MaximumTextFieldCharacters);
    created.Notes = new string('n', descriptionLimit);
    await writer.UpdateAsync(created, "WayPoint SQL exact-size verification");
    created = Find(await reader.LoadAsync(profile), connection.Id);
    Require(created.Notes.Length == descriptionLimit,
        "SQL notes exactly at the active schema and bounded-reader limit round-trip exactly");
    byte[] versionBeforeOversizedNotes = created.SqlRowVersion!.ToArray();
    long auditBeforeOversizedNotes = await ReadConnectionAuditCountAsync(connection.Id);
    created.Notes = new string('n', descriptionLimit + 1);
    try
    {
        await writer.UpdateAsync(created, "WayPoint SQL note-size verification");
        throw new InvalidOperationException("The SQL writer accepted notes beyond the bounded reader size.");
    }
    catch (InvalidDataException) { }
    var afterOversizedNotes = Find(await reader.LoadAsync(profile), connection.Id);
    Require(afterOversizedNotes.Notes.Length == descriptionLimit &&
        afterOversizedNotes.SqlRowVersion!.SequenceEqual(versionBeforeOversizedNotes) &&
        await ReadConnectionAuditCountAsync(connection.Id) == auditBeforeOversizedNotes,
        "Overlength SQL notes are rejected before mutation, leaving the rowversion and audit unchanged");
    created = afterOversizedNotes;
    created.Notes = "";
    await writer.UpdateAsync(created, "WayPoint SQL size verification cleanup");
    created = Find(await reader.LoadAsync(profile), connection.Id);

    byte[] staleVersion = created.SqlRowVersion!.ToArray();
    created.Name = "WayPoint CRUD Verification Host Updated";
    created.Notes = "Targeted SQL update";
    var updateTimer = Stopwatch.StartNew();
    await writer.UpdateAsync(created, "WayPoint SQL integration test");
    updateTimer.Stop();
    sqlMutationTimings.Add(("edit", updateTimer.Elapsed.TotalMilliseconds));
    created.SqlRowVersion = staleVersion;
    created.Name = "Stale write must roll back";
    try
    {
        await writer.UpdateAsync(created, "WayPoint SQL integration test");
        throw new InvalidOperationException("The SQL writer accepted an optimistic concurrency conflict.");
    }
    catch (DBConcurrencyException) { }
    var afterConflict = Find(await reader.LoadAsync(profile), connection.Id);
    Require(afterConflict.Name == "WayPoint CRUD Verification Host Updated", "A stale update leaves the committed row unchanged");

    var legacyRootSibling = new ConnectionNode { Name = "WayPoint Legacy Root Marker " + Guid.NewGuid().ToString("N"), Protocol = "Folder" };
    await writer.CreateAsync(legacyRootSibling, null, "WayPoint SQL root reorder verification");
    await using (var sql = new Microsoft.Data.SqlClient.SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await sql.OpenAsync();
        await using var command = sql.CreateCommand();
        command.CommandText = "UPDATE [dbo].[tblCons] SET [ParentID]=CASE WHEN [ConstantID]=@legacyRoot THEN '' ELSE '0' END WHERE [ConstantID] IN (@folderA,@folderB,@legacyRoot);";
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@folderA", System.Data.SqlDbType.VarChar, 128) { Value = folderA.SqlConstantId! });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@folderB", System.Data.SqlDbType.VarChar, 128) { Value = folderB.SqlConstantId! });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@legacyRoot", System.Data.SqlDbType.VarChar, 128) { Value = legacyRootSibling.SqlConstantId! });
        if (await command.ExecuteNonQueryAsync() != 3) throw new InvalidOperationException("The mixed-root reorder fixture could not be prepared.");
    }
    var mixedRoots = await reader.LoadAsync(profile);
    var mixedRootFolder = Find(mixedRoots, folderA.Id);
    await writer.MoveAsync(mixedRootFolder, null, int.MaxValue, "WayPoint SQL root reorder verification");
    await using (var sql = new Microsoft.Data.SqlClient.SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await sql.OpenAsync();
        await using var command = sql.CreateCommand();
        command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[tblCons] WHERE [ConstantID]=@id AND [ParentID] IS NULL;";
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@id", System.Data.SqlDbType.VarChar, 128) { Value = folderA.SqlConstantId! });
        Require(Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 1,
            "Moving a legacy '0' root among mixed root representations updates each sibling once and moves the row to the requested root position");
    }

    var refreshed = await reader.LoadAsync(profile);
    var moveTimer = Stopwatch.StartNew();
    await writer.MoveAsync(Find(refreshed, connection.Id), Find(refreshed, folderB.Id), 0, "WayPoint SQL integration test");
    moveTimer.Stop();
    sqlMutationTimings.Add(("move", moveTimer.Elapsed.TotalMilliseconds));
    var moved = await reader.LoadAsync(profile);
    var movedFolder = Find(moved, folderB.Id);
    Require(movedFolder.Children.Count == 2 && movedFolder.Children.Any(child => child.Id == connection.Id) && movedFolder.Children.Any(child => child.Id == sshConnection.Id),
        "SQL move preserves both generated RDP and SSH children in the requested folder");

    var deleteTimer = Stopwatch.StartNew();
    Guid archiveBatch = await writer.DeleteSubtreeAsync(movedFolder, "WayPoint SQL integration test");
    deleteTimer.Stop();
    sqlMutationTimings.Add(("archive+subtree delete", deleteTimer.Elapsed.TotalMilliseconds));
    var afterDelete = await reader.LoadAsync(profile);
    Require(FindOrNull(afterDelete, folderB.Id) is null && FindOrNull(afterDelete, connection.Id) is null &&
        FindOrNull(afterDelete, sshConnection.Id) is null, "SQL folder deletion removes only the selected subtree");
    var listedArchiveBatches = await writer.GetRestorableArchivesAsync();
    Require(listedArchiveBatches.Any(batch => batch.Id == archiveBatch && batch.ItemCount == 3) && listedArchiveBatches.All(batch =>
        string.Equals(batch.SqlWorkspaceIdentity, SqlWorkspaceKey.For(profile), StringComparison.OrdinalIgnoreCase)),
        "SQL recycle bin lists complete archive batches qualified by their originating server/database");
    string missingParent = Guid.NewGuid().ToString("B").ToUpperInvariant();
    await using (var sql = new Microsoft.Data.SqlClient.SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await sql.OpenAsync();
        await using var command = sql.CreateCommand();
        command.CommandText = "UPDATE [dbo].[WayPointConnectionArchive] SET [ParentID]=@missing WHERE [ArchiveBatchId]=@batch AND [ConstantID]=@id;";
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@missing", System.Data.SqlDbType.VarChar, 128) { Value = missingParent });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@batch", System.Data.SqlDbType.UniqueIdentifier) { Value = archiveBatch });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@id", System.Data.SqlDbType.VarChar, 128) { Value = movedFolder.SqlConstantId! });
        if (await command.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("The missing-parent restore fixture could not be prepared.");
    }
    try
    {
        await writer.RestoreAsync(archiveBatch, "WayPoint missing-parent verification");
        throw new InvalidOperationException("The SQL writer restored an archive whose original parent no longer exists.");
    }
    catch (InvalidDataException ex) when (ex.Message.Contains("missing parent", StringComparison.OrdinalIgnoreCase)) { }
    Require(FindOrNull(await reader.LoadAsync(profile), movedFolder.Id) is null, "A missing original parent causes restore rejection before any connection rows are inserted");
    await using (var sql = new Microsoft.Data.SqlClient.SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await sql.OpenAsync();
        await using var command = sql.CreateCommand();
        command.CommandText = "UPDATE [dbo].[WayPointConnectionArchive] SET [ParentID]=@parent WHERE [ArchiveBatchId]=@batch AND [ConstantID]=@id;";
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@parent", System.Data.SqlDbType.VarChar, 128) { Value = DBNull.Value });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@batch", System.Data.SqlDbType.UniqueIdentifier) { Value = archiveBatch });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@id", System.Data.SqlDbType.VarChar, 128) { Value = movedFolder.SqlConstantId! });
        if (await command.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("The original-parent restore fixture could not be restored.");
    }
    var restoreTimer = Stopwatch.StartNew();
    Require(await writer.RestoreAsync(archiveBatch, "WayPoint SQL integration test") == 3, "SQL restore returns the archived subtree");
    restoreTimer.Stop();
    sqlMutationTimings.Add(("restore", restoreTimer.Elapsed.TotalMilliseconds));
    Require((await writer.GetRestorableArchivesAsync()).All(batch => batch.Id != archiveBatch), "A restored SQL archive batch is removed from the restore list");
    try
    {
        await writer.RestoreAsync(archiveBatch, "WayPoint SQL integration test");
        throw new InvalidOperationException("The SQL writer restored the same archive twice.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("already been restored", StringComparison.Ordinal)) { }
    var restored = await reader.LoadAsync(profile, mRemoteRootPassword: verifiedFixtureRootKey ?? MRemoteNgSqlCredentialCrypto.DefaultRootKey);
    var restoredFolder = Find(restored, folderB.Id);
    var restoredConnection = Find(restored, connection.Id);
    var restoredSshConnection = Find(restored, sshConnection.Id);
    Require(restoredFolder.Children.Count == 2 && restoredConnection.Name == "WayPoint CRUD Verification Host Updated" &&
        restoredSshConnection.Name == sshConnection.Name, "SQL archive restores the complete generated hierarchy and row identities");
    Require(restoredConnection.RdpOptions == connection.RdpOptions && restoredSshConnection.HostKeyFingerprint == sshFingerprint &&
        restoredSshConnection.SshOptions == sshTransportOptions && !restoredSshConnection.InheritSshOptions,
        "SQL archive/restore preserves full RDP settings and the SSH pin, transport settings, and inheritance override");
    Require(restoredFolder.DefaultPort == folderB.DefaultPort && restoredFolder.DefaultUsername == folderB.DefaultUsername &&
        restoredFolder.DefaultRdpOptions == folderB.DefaultRdpOptions && restoredFolder.DefaultSshOptions == folderB.DefaultSshOptions &&
        !restoredFolder.InheritRdpOptions && !restoredFolder.InheritSshOptions,
        "SQL archive/restore preserves folder port/user, SSH/RDP defaults, and inheritance settings");
    if (archiveTestPassword is not null && archiveTestGatewayPassword is not null)
        Require(restored.Credentials.TryGetValue(connection.Id, out var restoredCredentials) &&
            restoredCredentials is { Password: var restoredPassword, GatewayPassword: var restoredGatewayPassword } &&
            restoredPassword == archiveTestPassword && restoredGatewayPassword == archiveTestGatewayPassword,
            "SQL archive/restore retains encrypted credentials that decrypt for the restored connection ID");
    else
        Console.WriteLine("SQL archive credential restore assertion skipped because no authenticated connection-list key was available.");

    foreach (var testFolder in Flatten(restored.Roots).Where(node => node.IsFolder && (node.Id == folderA.Id || node.Id == folderB.Id || node.Id == legacyRootSibling.Id)).ToArray())
        await writer.DeleteSubtreeAsync(testFolder, "WayPoint SQL integration cleanup");
    var finalCount = (await reader.LoadAsync(profile)).ConnectionCount;
    Require(finalCount == initialCount, $"SQL test rows are removed (initial={initialCount}, final={finalCount})");
    Console.WriteLine($"SQL-backed mutation timings on the current LocalDB fixture: {string.Join(", ", sqlMutationTimings.Select(t => $"{t.Operation} {t.Milliseconds:N0} ms"))}; fixture rows were then cleaned up.");
    var oversizedFolder = new ConnectionNode { Name = "Oversized deletion guard", Protocol = "Folder" };
    for (int index = 0; index < 50_000; index++)
        oversizedFolder.Children.Add(new ConnectionNode { Name = $"Synthetic child {index}", Protocol = "RDP", Host = "unused.example.test" });
    try
    {
        await writer.DeleteSubtreeAsync(oversizedFolder, "WayPoint mass-delete guard check");
        throw new InvalidOperationException("The SQL writer accepted a deletion above its configured subtree limit.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("safe item limit", StringComparison.Ordinal)) { }
    Console.WriteLine("Isolated SQL CRUD, no-donor create, update/delete conflict, move, archive, restore, cleanup and mass-delete guard checks passed. Atomic update/delete rollback fault injection runs only in the disposable SQL CI database.");
}
finally
{
    var current = await reader.LoadAsync(profile);
    foreach (var testFolder in Flatten(current.Roots).Where(node => node.IsFolder && (node.Id == folderA.Id || node.Id == folderB.Id)).ToArray())
        await writer.DeleteSubtreeAsync(testFolder, "WayPoint SQL integration cleanup");
}

var depthRoot = new ConnectionNode { Name = $"WayPoint depth boundary {Guid.NewGuid():N}", Protocol = "Folder" };
var depthMoveSource = new ConnectionNode { Name = $"WayPoint depth move source {Guid.NewGuid():N}", Protocol = "Folder" };
try
{
    int beforeDepthFixture = (await reader.LoadAsync(profile)).ConnectionCount;
    await writer.CreateAsync(depthRoot, null, "WayPoint SQL depth boundary test");
    var parent = depthRoot;
    for (int depth = 2; depth <= SqlConnectionReader.MaximumHierarchyDepth; depth++)
    {
        var child = new ConnectionNode { Name = $"Depth {depth}", Protocol = "Folder" };
        await writer.CreateAsync(child, parent, "WayPoint SQL depth boundary test");
        parent.Children.Add(child);
        parent = child;
    }
    var atLimit = await reader.LoadAsync(profile);
    Require(atLimit.ConnectionCount == beforeDepthFixture + SqlConnectionReader.MaximumHierarchyDepth,
        "The SQL writer and reader both accept a folder chain exactly at the supported depth of 256");

    bool rejectedAboveLimit = false;
    try
    {
        await writer.CreateAsync(new ConnectionNode { Name = "Depth 257", Protocol = "Folder" }, parent, "WayPoint SQL depth boundary test");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase))
    { rejectedAboveLimit = true; }
    Require(rejectedAboveLimit, "The SQL writer rejects a child that would create depth 257");
    Require((await reader.LoadAsync(profile)).ConnectionCount == atLimit.ConnectionCount,
        "A depth-257 rejection leaves the stored SQL tree unchanged and readable");

    var movingLeaf = new ConnectionNode { Name = "Depth move leaf", Protocol = "Folder" };
    await writer.CreateAsync(depthMoveSource, null, "WayPoint SQL depth boundary test");
    await writer.CreateAsync(movingLeaf, depthMoveSource, "WayPoint SQL depth boundary test");
    depthMoveSource.Children.Add(movingLeaf);
    bool rejectedDeepMove = false;
    try { await writer.MoveAsync(movingLeaf, parent, 0, "WayPoint SQL depth boundary test"); }
    catch (InvalidOperationException ex) when (ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase))
    { rejectedDeepMove = true; }
    if (!rejectedDeepMove)
    {
        await writer.MoveAsync(movingLeaf, depthMoveSource, 0, "WayPoint SQL depth boundary test recovery");
        throw new InvalidOperationException("The SQL writer accepted a move that would place a connection at depth 257.");
    }
    var afterDeepMove = await reader.LoadAsync(profile);
    Require(Find(afterDeepMove, depthMoveSource.Id).Children.Single().Id == movingLeaf.Id &&
        Find(afterDeepMove, parent.Id).Children.Count == 0,
        "A move that would exceed depth 256 is rejected without reparenting rows");
    Console.WriteLine("SQL create and move honor the 256-level hierarchy limit and reject depth 257 without mutation.");
}
finally
{
    var current = await reader.LoadAsync(profile);
    foreach (var fixture in new[] { depthRoot.Id, depthMoveSource.Id })
    {
        if (FindOrNull(current, fixture) is { } persistedFixture)
            await writer.DeleteSubtreeAsync(persistedFixture, "WayPoint SQL depth boundary cleanup");
        current = await reader.LoadAsync(profile);
    }
}
Require((await reader.LoadAsync(profile)).ConnectionCount == initialCount,
    "SQL depth boundary fixtures are fully removed after create and move validation");

static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
static SqlSchemaReport PreparedSchemaReport()
{
    static SqlColumnSchema C(string name, string type, short length, bool nullable = false, bool identity = false, byte precision = 0, byte scale = 0) =>
        new(name, type, length, precision, scale, nullable, identity, null,
            type is "varchar" or "nvarchar" or "char" or "nchar" ? "SQL_Latin1_General_CP1_CI_AS" : null);
    static SqlIndexSchema Pk(string name) => new(name, true, true, [name]);
    var cons = new[]
    {
        C("ConstantID", "varchar", 128, true), C("ParentID", "varchar", 128, true), C("PositionID", "int", 4),
        C("LastChange", "datetime", 8), C("Name", "varchar", 128), C("Type", "varchar", 32),
        C("Hostname", "varchar", 512, true), C("Protocol", "varchar", 32), C("Port", "int", 4),
        C("Username", "varchar", 512, true), C("WayPointOptions", "nvarchar", -1, true), C("WayPointRowVersion", "timestamp", 8)
    };
    var root = new[] { C("Name", "varchar", 2048), C("Export", "bit", 1), C("Protected", "varchar", 4048), C("ConfVersion", "float", 8) };
    var update = new[] { C("LastUpdate", "datetime", 8, true) };
    var archive = cons.Where(column => column.Name != "WayPointRowVersion").Concat(new[]
    {
        C("ArchiveId", "bigint", 8, identity: true), C("ArchiveBatchId", "uniqueidentifier", 16),
        C("ArchivedAt", "datetime2", 8, precision: 23, scale: 3), C("Operation", "varchar", 16), C("Actor", "nvarchar", 256)
    }).ToArray();
    var audit = new[]
    {
        C("AuditId", "bigint", 8, identity: true), C("OperationId", "uniqueidentifier", 16), C("Operation", "varchar", 16),
        C("ConnectionId", "uniqueidentifier", 16, true), C("ParentId", "uniqueidentifier", 16, true),
        C("OccurredAt", "datetime2", 8, precision: 23, scale: 3), C("Actor", "nvarchar", 256),
        C("BeforeVersion", "varbinary", 8, true), C("AfterVersion", "varbinary", 8, true), C("ItemCount", "int", 4)
    };
    var version = new[] { C("Version", "int", 4), C("InstalledAt", "datetime2", 8, precision: 23, scale: 3), C("InstalledBy", "nvarchar", 256) };
    var workspaceRevision = new[] { C("Id", "tinyint", 1), C("Revision", "bigint", 8) };
    static SqlTableSchema Table(string name, SqlColumnSchema[] columns, SqlIndexSchema[] indexes) =>
        new("dbo", name, columns.Select(column => column.Name).ToArray(), columns, indexes);
    var tables = new Dictionary<string, SqlTableSchema>(StringComparer.OrdinalIgnoreCase)
    {
        ["dbo.tblCons"] = Table("tblCons", cons, [new SqlIndexSchema("UX_ConstantID", true, false, ["ConstantID"])]),
        ["dbo.tblRoot"] = Table("tblRoot", root, []),
        ["dbo.tblUpdate"] = Table("tblUpdate", update, []),
        ["dbo.WayPointConnectionArchive"] = Table("WayPointConnectionArchive", archive, [Pk("ArchiveId"), new SqlIndexSchema("IX_ArchiveBatch", false, false, ["ArchiveBatchId", "ArchiveId"])]),
        ["dbo.WayPointConnectionAudit"] = Table("WayPointConnectionAudit", audit, [Pk("AuditId"), new SqlIndexSchema("IX_Operation", false, false, ["OperationId", "AuditId"])]),
        ["dbo.WayPointSchemaVersion"] = Table("WayPointSchemaVersion", version, [Pk("Version")]),
        ["dbo.WayPointWorkspaceRevision"] = Table("WayPointWorkspaceRevision", workspaceRevision, [Pk("Id")])
    };
    return new SqlSchemaReport("Local test", "Synthetic", tables, "synthetic", LooksLikeMRemoteNg: true);
}

static SqlSchemaReport WithExtraRequiredArchiveColumn(SqlSchemaReport report)
{
    var tables = new Dictionary<string, SqlTableSchema>(report.Tables, StringComparer.OrdinalIgnoreCase);
    const string archiveName = "dbo.WayPointConnectionArchive";
    var archive = tables[archiveName];
    var extraColumn = new SqlColumnSchema("UnexpectedRequired", "int", 4, 10, 0, IsNullable: false, IsIdentity: false, DefaultDefinition: null);
    var columns = archive.ColumnDetails!.Append(extraColumn).ToArray();
    tables[archiveName] = archive with { Columns = columns.Select(column => column.Name).ToArray(), ColumnDetails = columns };
    return report with { Tables = tables };
}

static async Task<bool> CheckReadinessPermissionsAsUserAsync(Microsoft.Data.SqlClient.SqlConnection connection, string userName)
{
    await using (var executeAs = connection.CreateCommand())
    {
        executeAs.CommandText = $"EXECUTE AS USER = N'{userName}';";
        await executeAs.ExecuteNonQueryAsync();
    }
    try { return await SqlWorkspaceSchemaManager.HasRequiredWritePermissionsAsync(connection); }
    finally
    {
        await using var revert = connection.CreateCommand();
        revert.CommandText = "REVERT;";
        await revert.ExecuteNonQueryAsync();
    }
}
static ConnectionNode Find(SqlConnectionTreeReadResult tree, Guid id) => FindOrNull(tree, id) ?? throw new InvalidOperationException("An expected SQL test row was not found.");
static ConnectionNode? FindOrNull(SqlConnectionTreeReadResult tree, Guid id) => Flatten(tree.Roots).FirstOrDefault(node => node.Id == id);
static IEnumerable<ConnectionNode> Flatten(IEnumerable<ConnectionNode> roots)
{
    foreach (var root in roots)
    {
        yield return root;
        foreach (var descendant in Flatten(root.Children)) yield return descendant;
    }
}
