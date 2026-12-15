using System.Data;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using WayPoint.App;

// This CI-only harness creates its own GUID-named LocalDB instance and database.
// GITHUB_ACTIONS is an execution guard, not the isolation boundary: this process
// never accepts target overrides and every destructive command uses only a
// GUID-scoped instance that this process successfully created.
if (!string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("The SQL CI smoke harness only runs on GitHub's disposable Windows runner.");
string instance = "WayPointCI_" + Guid.NewGuid().ToString("N");
string server = @"(localdb)\" + instance;
string database = "WayPointCi_" + Guid.NewGuid().ToString("N");
RequireGuidScopedName(instance, "WayPointCI_");
RequireGuidScopedName(database, "WayPointCi_");
var profile = new SqlServerProfile(server, database, UseWindowsAuthentication: true);
var masterProfile = new SqlServerProfile(server, "master", UseWindowsAuthentication: true);
bool instanceCreated = false;
bool instanceCreationAttempted = false;
bool databaseCreationAttempted = false;
Exception? executionFailure = null;

try
{
    // Refuse a name collision before attempting creation. If CREATE later times
    // out after LocalDB has created the instance, cleanup can safely probe this
    // exact GUID name because it was confirmed absent immediately beforehand.
    string existingInstances = await RunLocalDbCommandAsync("info");
    if (LocalDbOutputContainsName(existingInstances, instance))
        throw new InvalidOperationException("A generated SQL CI LocalDB instance name already exists; refusing to touch it.");

    // Do not start or stop a shared/default instance. This exact name is generated
    // inside the guarded process and the creation attempt is tracked before launch.
    instanceCreationAttempted = true;
    await RunLocalDbCommandAsync("create", instance);
    instanceCreated = true;
    await RunLocalDbCommandAsync("start", instance);

    await using (var master = new SqlConnection(SqlSchemaInspector.BuildConnectionString(masterProfile)))
    {
        await master.OpenAsync();
        await using (var probe = master.CreateCommand())
        {
            probe.CommandText = "SELECT DB_ID(@database);";
            probe.Parameters.Add(new SqlParameter("@database", SqlDbType.NVarChar, 128) { Value = database });
            if (await probe.ExecuteScalarAsync() is not null and not DBNull)
                throw new InvalidOperationException("A generated SQL CI database name already exists; refusing to touch it.");
        }

        databaseCreationAttempted = true;
        await using var create = master.CreateCommand();
        create.CommandText = $"CREATE DATABASE [{database}]";
        await create.ExecuteNonQueryAsync();
    }

    var schema = new SqlWorkspaceSchemaManager();
    await schema.InitializeEmptyDatabaseAsync(profile);
    Require(await schema.IsReadyAsync(profile), "Fresh database initialization satisfies the complete writable schema contract");
    await VerifyRevisionTriggerReadinessAndRepairAsync(profile, schema);
    await VerifyOperatorWriteBoundaryAsync(profile);

    var reader = new SqlConnectionReader();
    var initial = await reader.LoadAsync(profile);
    Require(initial.ConnectionCount == 0 && initial.Roots.Count == 0, "A newly initialized database starts with an empty readable tree");
    await VerifyDuplicateRootMarkersRejectedAsync(profile, reader, MRemoteNgSqlCredentialCrypto.DefaultRootKey);
    string initialRevision = await reader.ReadRevisionAsync(profile, null) ?? throw new InvalidOperationException("The initialized database has no revision token.");
    var writer = new SqlConnectionWriter(profile);
    await VerifyAuditContractFailureAsync(profile, schema, reader);

    var folderASeed = new ConnectionNode { Name = "CI Folder A", Protocol = "Folder" };
    await writer.CreateAsync(folderASeed, null, "WayPoint CI");
    var folderBSeed = new ConnectionNode { Name = "CI Folder B", Protocol = "Folder" };
    await writer.CreateAsync(folderBSeed, null, "WayPoint CI");
    var folderSnapshot = await reader.LoadAsync(profile);
    var folderA = Find(folderSnapshot.Roots, folderASeed.Id);
    var folderB = Find(folderSnapshot.Roots, folderBSeed.Id);

    var connectionSeed = NewConnection("CI primary", "ci-primary.example.invalid");
    await writer.CreateAsync(connectionSeed, folderA, "WayPoint CI");
    var createdSnapshot = await reader.LoadAsync(profile);
    Find(createdSnapshot.Roots, connectionSeed.Id);
    var staleConnection = Find((await reader.LoadAsync(profile)).Roots, connectionSeed.Id);
    var currentConnection = Find((await reader.LoadAsync(profile)).Roots, connectionSeed.Id);
    currentConnection.Name = "CI primary updated";
    await writer.UpdateAsync(currentConnection, "WayPoint CI");
    staleConnection.Name = "CI stale overwrite must fail";
    bool staleEditRejected = false;
    try { await writer.UpdateAsync(staleConnection, "WayPoint CI"); }
    catch (DBConcurrencyException) { staleEditRejected = true; }
    Require(staleEditRejected, "An edit based on an old rowversion is rejected");

    var afterEdit = await reader.LoadAsync(profile);
    var connection = Find(afterEdit.Roots, connectionSeed.Id);
    folderB = Find(afterEdit.Roots, folderBSeed.Id);
    await writer.MoveAsync(connection, folderB, 0, "WayPoint CI");
    var afterMove = await reader.LoadAsync(profile);
    Require(Find(afterMove.Roots, folderBSeed.Id).Children.Any(node => node.Id == connectionSeed.Id), "A connection move persists its new folder and position");
    await VerifyInjectedMutationRollbackAsync(profile, reader, writer, connectionSeed.Id);
    await VerifyArchiveMetadataContractFailuresAsync(profile, schema, reader);

    var concurrentA = NewConnection("CI concurrent A", "ci-a.example.invalid");
    var concurrentB = NewConnection("CI concurrent B", "ci-b.example.invalid");
    var destination = Find(afterMove.Roots, folderBSeed.Id);
    await Task.WhenAll(
        new SqlConnectionWriter(profile).CreateAsync(concurrentA, destination, "WayPoint CI A"),
        new SqlConnectionWriter(profile).CreateAsync(concurrentB, destination, "WayPoint CI B"));
    var afterConcurrentWrites = await reader.LoadAsync(profile);
    var movedFolder = Find(afterConcurrentWrites.Roots, folderBSeed.Id);
    Require(afterConcurrentWrites.ConnectionCount == 5 &&
        movedFolder.Children.Any(node => node.Id == concurrentA.Id) &&
        movedFolder.Children.Any(node => node.Id == concurrentB.Id),
        "Two independent SQL writers serialize concurrent creates without losing either row");

    var deleteTarget = Find(afterConcurrentWrites.Roots, connectionSeed.Id);
    Guid archiveBatchId = await writer.DeleteSubtreeAsync(deleteTarget, "WayPoint CI");
    var archive = (await writer.GetRestorableArchivesAsync()).SingleOrDefault(batch => batch.Id == archiveBatchId)
        ?? throw new InvalidOperationException("The delete did not create a restorable archive batch.");
    Require(await writer.RestoreAsync(archive, "WayPoint CI") == 1, "An archived row restores with its original identity");

    var final = await reader.LoadAsync(profile);
    string finalRevision = await reader.ReadRevisionAsync(profile, null) ?? throw new InvalidOperationException("The final revision token is missing.");
    Require(final.ConnectionCount == 5 && Find(final.Roots, connectionSeed.Id).Name == "CI primary updated",
        "The final tree contains every created row, the edit, move, and restore result");
    Require(!string.Equals(initialRevision, finalRevision, StringComparison.Ordinal), "The committed mutation sequence changes the workspace revision");
    await RestartIsolatedLocalDbAsync(instance);
    var afterRestart = await reader.LoadAsync(profile);
    Require(afterRestart.ConnectionCount == 5 && Find(afterRestart.Roots, connectionSeed.Id).Name == "CI primary updated",
        "Committed SQL records survive a LocalDB service restart");

    // Credential rotation is exercised only against this disposable database. Use
    // mRemoteNG-compatible ciphertext so the test covers conversion as well as commit.
    const string initialRootKey = MRemoteNgSqlCredentialCrypto.DefaultRootKey;
    var liveCredentialSeed = NewConnection("CI live credential", "ci-live-credential.example.invalid");
    await writer.CreateAsync(liveCredentialSeed, null, "WayPoint CI");
    var archivedCredentialSeed = NewConnection("CI archived credential", "ci-archived-credential.example.invalid");
    await writer.CreateAsync(archivedCredentialSeed, null, "WayPoint CI");
    var liveSecrets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Password"] = "ci-live-password",
        ["RDGatewayPassword"] = "ci-live-gateway-password",
        ["VNCProxyPassword"] = "ci-live-vnc-password"
    };
    var archivedSecrets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Password"] = "ci-archived-password",
        ["RDGatewayPassword"] = "ci-archived-gateway-password",
        ["VNCProxyPassword"] = "ci-archived-vnc-password"
    };
    await SetLegacyCredentialsAsync(profile, liveCredentialSeed.Id, liveSecrets, initialRootKey);
    await SetLegacyCredentialsAsync(profile, archivedCredentialSeed.Id, archivedSecrets, initialRootKey);
    var archiveCredentialSnapshot = await reader.LoadAsync(profile);
    await writer.DeleteSubtreeAsync(Find(archiveCredentialSnapshot.Roots, archivedCredentialSeed.Id), "WayPoint CI");
    var newRootKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    var rotation = await new SqlCredentialRotationService().RotateAsync(profile, null, initialRootKey, newRootKey);
    Require(rotation.LiveConnectionsUpdated == 1 && rotation.ArchivedConnectionsUpdated == 1,
        "A committed key rotation converts one live and one archived synthetic credential record");
    await VerifyRootMarkerAsync(profile, newRootKey);
    await VerifyCredentialSetAsync(profile, archived: false, liveCredentialSeed.Id, newRootKey, liveSecrets);
    await VerifyCredentialSetAsync(profile, archived: true, archivedCredentialSeed.Id, newRootKey, archivedSecrets);
    await VerifyRotationAuditAsync(profile, rotation.OperationId);

    // Deny archive updates to a no-login database principal. The service first
    // converts the live row, then SQL rejects the archive access; every change
    // in that transaction must roll back.
    string deniedPrincipal = "WayPointRotateDenied_" + Guid.NewGuid().ToString("N");
    await CreateRotationDeniedPrincipalAsync(profile, deniedPrincipal);
    try
    {
        string beforeDeniedRevision = await reader.ReadRevisionAsync(profile, null)
            ?? throw new InvalidOperationException("The revision token is missing before permission-denied rotation.");
        int beforeDeniedAuditCount = await ReadAuditRowCountAsync(profile);
        string deniedReplacementKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var restrictedRotation = new SqlCredentialRotationService(async (connection, cancellationToken) =>
        {
            await using var impersonate = connection.CreateCommand();
            impersonate.CommandText = $"EXECUTE AS USER = N'{deniedPrincipal}';";
            await impersonate.ExecuteNonQueryAsync(cancellationToken);
        });
        bool permissionDenied = false;
        try
        {
            await restrictedRotation.RotateAsync(profile, null, newRootKey, deniedReplacementKey);
        }
        catch (SqlException exception) when (exception.Number == 229)
        {
            permissionDenied = true;
        }

        Require(permissionDenied, "A principal denied archive updates receives SQL permission error 229 during credential rotation");
        string afterDeniedRevision = await reader.ReadRevisionAsync(profile, null)
            ?? throw new InvalidOperationException("The revision token is missing after permission-denied rotation.");
        Require(string.Equals(beforeDeniedRevision, afterDeniedRevision, StringComparison.Ordinal),
            "Permission-denied key rotation rolls back the live-row revision update");
        Require(await ReadAuditRowCountAsync(profile) == beforeDeniedAuditCount,
            "Permission-denied key rotation rolls back live and archive audit rows");
        await VerifyRootMarkerAsync(profile, newRootKey, deniedReplacementKey);
        await VerifyCredentialSetAsync(profile, archived: false, liveCredentialSeed.Id, newRootKey, liveSecrets);
        await VerifyCredentialSetAsync(profile, archived: true, archivedCredentialSeed.Id, newRootKey, archivedSecrets);
    }
    finally
    {
        await DropRotationDeniedPrincipalAsync(profile, deniedPrincipal);
    }

    await VerifyRestoreDepthBoundaryAsync(profile);
    await VerifyArchiveSchemaUpgradeAsync(profile, schema, reader, writer, connectionSeed.Id);
    await VerifyComputedConnectionColumnRejectedAsync(profile, schema, reader);
    await VerifyConnectionCountBoundaryAsync(profile, reader, writer, connectionSeed.Id);

    Console.WriteLine("Fresh-schema LocalDB CI checks passed: initialization, readiness, disabled revision-trigger rejection and repair, duplicate-root-marker rejection, create, edit conflict, injected update/delete rollback, move, concurrent writers, archive/restore, revision tracking, service restart, committed live/archive credential-key rotation, permission-denied rollback, restore-depth rejection, archive identity/collation and audit-column fail-closed rollback, archive schema upgrades, computed connection-field rejection, and 50,000-row capacity boundaries.");
}
catch (Exception exception)
{
    executionFailure = exception;
    throw;
}
finally
{
    var cleanupFailures = new List<Exception>();
    if (databaseCreationAttempted)
    {
        try
        {
            RequireGuidScopedName(database, "WayPointCi_");
            await using var master = new SqlConnection(SqlSchemaInspector.BuildConnectionString(masterProfile));
            await master.OpenAsync();
            await using var drop = master.CreateCommand();
            drop.CommandText = """
                IF DB_ID(@database) IS NOT NULL
                BEGIN
                    DECLARE @drop nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@database) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@database) + N';';
                    EXEC sys.sp_executesql @drop;
                END;
                """;
            drop.Parameters.Add(new SqlParameter("@database", SqlDbType.NVarChar, 128) { Value = database });
            await drop.ExecuteNonQueryAsync();
        }
        catch (Exception exception) { cleanupFailures.Add(exception); }
    }

    bool instanceMayExist = instanceCreated;
    if (instanceCreationAttempted && !instanceMayExist)
    {
        // CREATE may have succeeded even if the process timed out or lost its
        // acknowledgement. Probe only the generated name that was absent before
        // this run attempted creation.
        try
        {
            RequireGuidScopedName(instance, "WayPointCI_");
            instanceMayExist = LocalDbOutputContainsName(await RunLocalDbCommandAsync("info"), instance);
        }
        catch (Exception exception) { cleanupFailures.Add(exception); }
    }

    if (instanceMayExist)
    {
        try
        {
            RequireGuidScopedName(instance, "WayPointCI_");
            await RunLocalDbCommandAsync("stop", instance, "-k");
        }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        try
        {
            RequireGuidScopedName(instance, "WayPointCI_");
            await RunLocalDbCommandAsync("delete", instance);
        }
        catch (Exception exception) { cleanupFailures.Add(exception); }
    }

    if (cleanupFailures.Count > 0)
    {
        if (executionFailure is not null) cleanupFailures.Insert(0, executionFailure);
        throw new AggregateException("The SQL CI harness failed and could not completely clean up its GUID-scoped LocalDB resources.", cleanupFailures);
    }
}

static ConnectionNode NewConnection(string name, string host) => new()
{
    Name = name,
    Protocol = "RDP",
    Host = host,
    Port = 3389,
    Username = "ci-user",
    InheritPort = false,
    InheritUsername = false
};

static ConnectionNode Find(IEnumerable<ConnectionNode> roots, Guid id)
{
    var pending = new Stack<ConnectionNode>(roots.Reverse());
    while (pending.TryPop(out var node))
    {
        if (node.Id == id) return node;
        foreach (var child in node.Children.Reverse()) pending.Push(child);
    }
    throw new InvalidOperationException($"CI fixture row {id} was not present in the SQL tree.");
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void RequireGuidScopedName(string value, string prefix)
{
    if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length != prefix.Length + 32 ||
        !Guid.TryParseExact(value.AsSpan(prefix.Length), "N", out _))
        throw new InvalidOperationException("A destructive LocalDB command was given a name outside this run's GUID-scoped resources.");
}

static async Task RestartIsolatedLocalDbAsync(string instance)
{
    await RunLocalDbCommandAsync("stop", instance, "-k");
    await RunLocalDbCommandAsync("start", instance);
}

static async Task SetLegacyCredentialsAsync(SqlServerProfile profile, Guid id,
    IReadOnlyDictionary<string, string> credentials, string rootKey)
{
    string idText = id.ToString("B").ToUpperInvariant();
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "UPDATE [dbo].[tblCons] SET [Password]=@password,[RDGatewayPassword]=@gateway,[VNCProxyPassword]=@vnc WHERE [ConstantID]=@id;";
    command.Parameters.Add(new SqlParameter("@password", SqlDbType.VarChar, -1) { Value = MRemoteNgSqlCredentialCrypto.Encrypt(credentials["Password"], rootKey) });
    command.Parameters.Add(new SqlParameter("@gateway", SqlDbType.VarChar, -1) { Value = MRemoteNgSqlCredentialCrypto.Encrypt(credentials["RDGatewayPassword"], rootKey) });
    command.Parameters.Add(new SqlParameter("@vnc", SqlDbType.VarChar, -1) { Value = MRemoteNgSqlCredentialCrypto.Encrypt(credentials["VNCProxyPassword"], rootKey) });
    command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = idText });
    Require(await command.ExecuteNonQueryAsync() == 1, "A unique synthetic CI connection receives legacy encrypted credentials");
}

static async Task VerifyRootMarkerAsync(SqlServerProfile profile, string rootKey, string? rejectedRootKey = null)
{
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT [Protected] FROM [dbo].[tblRoot];";
    await using var reader = await command.ExecuteReaderAsync();
    Require(await reader.ReadAsync() && MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(reader.GetString(0), rootKey),
        "The committed rotation replaces the database root marker with one authenticated by the new key");
    string marker = reader.GetString(0);
    if (rejectedRootKey is not null)
        Require(!MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(marker, rejectedRootKey),
            "A rolled-back rotation does not replace the committed root marker");
    Require(!await reader.ReadAsync(), "Credential rotation retains exactly one database root marker");
}

static async Task VerifyCredentialSetAsync(SqlServerProfile profile, bool archived, Guid id, string rootKey,
    IReadOnlyDictionary<string, string> expected)
{
    string table = archived ? "[dbo].[WayPointConnectionArchive]" : "[dbo].[tblCons]";
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"SELECT [Password],[RDGatewayPassword],[VNCProxyPassword] FROM {table} WHERE [ConstantID]=@id;";
    command.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = id.ToString("B").ToUpperInvariant() });
    await using var reader = await command.ExecuteReaderAsync();
    Require(await reader.ReadAsync(), $"The {(archived ? "archived" : "live")} synthetic credential record remains present after rotation");
    using var crypto = new SqlCredentialCryptoContext(rootKey);
    string[] columns = ["Password", "RDGatewayPassword", "VNCProxyPassword"];
    for (int index = 0; index < columns.Length; index++)
    {
        string cipher = reader.GetString(index);
        Require(SqlCredentialCryptoContext.IsAuthenticatedEnvelope(cipher),
            $"The {(archived ? "archived" : "live")} {columns[index]} now uses the authenticated WayPoint envelope");
        Require(string.Equals(crypto.Decrypt(cipher, columns[index]), expected[columns[index]], StringComparison.Ordinal),
            $"The {(archived ? "archived" : "live")} {columns[index]} decrypts to its original synthetic value");
    }
    Require(!await reader.ReadAsync(), $"The {(archived ? "archived" : "live")} synthetic ID resolves to exactly one record");
}

static async Task VerifyRotationAuditAsync(SqlServerProfile profile, Guid operationId)
{
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM [dbo].[WayPointConnectionAudit] WHERE [OperationId]=@operation AND [Operation]='ROTATEKEY';";
    command.Parameters.Add(new SqlParameter("@operation", SqlDbType.UniqueIdentifier) { Value = operationId });
    Require(Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 2,
        "Committed live and archived credential rotation creates its live-row and archive-summary audit entries");
}

static async Task<int> ReadAuditRowCountAsync(SqlServerProfile profile)
{
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM [dbo].[WayPointConnectionAudit];";
    return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
}

static async Task VerifyRevisionTriggerReadinessAndRepairAsync(SqlServerProfile profile, SqlWorkspaceSchemaManager schema)
{
    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var disable = connection.CreateCommand();
        disable.CommandText = "DISABLE TRIGGER [dbo].[TR_WayPoint_tblCons_Revision] ON [dbo].[tblCons];";
        await disable.ExecuteNonQueryAsync();
    }

    Require(!await schema.IsReadyAsync(profile),
        "Write readiness rejects a disabled workspace revision trigger in the disposable CI database");
    await schema.ApplyAsync(profile);
    Require(await schema.IsReadyAsync(profile),
        "Schema preparation repairs the disabled revision trigger in the disposable CI database");
}

static async Task VerifyDuplicateRootMarkersRejectedAsync(SqlServerProfile profile, SqlConnectionReader reader, string currentKey)
{
    string markerName = $"WayPoint CI duplicate root probe {Guid.NewGuid():N}";
    bool markerCreated = false;
    try
    {
        await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
        {
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO [dbo].[tblRoot] ([Name],[Export],[Protected],[ConfVersion]) SELECT @name,0,[Protected],[ConfVersion] FROM [dbo].[tblRoot];";
            insert.Parameters.Add(new SqlParameter("@name", SqlDbType.VarChar, 2048) { Value = markerName });
            Require(await insert.ExecuteNonQueryAsync() == 1,
                "The disposable CI fixture starts with exactly one root marker before adding its duplicate");
            await transaction.CommitAsync();
            markerCreated = true;
        }

        foreach (string key in new[] { currentKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) })
        {
            bool rejected = false;
            try
            {
                await reader.LoadAsync(profile, mRemoteRootPassword: key);
            }
            catch (InvalidDataException exception) when (
                exception.Message.Contains("multiple markers were found", StringComparison.OrdinalIgnoreCase))
            {
                rejected = true;
            }
            Require(rejected, "Reading a disposable database with duplicate root markers fails closed for current and proposed keys");
        }
    }
    finally
    {
        if (markerCreated)
        {
            await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM [dbo].[tblRoot] WHERE [Name]=@name;";
            delete.Parameters.Add(new SqlParameter("@name", SqlDbType.VarChar, 2048) { Value = markerName });
            if (await delete.ExecuteNonQueryAsync() != 1)
            {
                await transaction.RollbackAsync();
                throw new InvalidDataException("The exact generated duplicate root marker was not removed once.");
            }
            await transaction.CommitAsync();
        }
    }
}

static async Task VerifyInjectedMutationRollbackAsync(SqlServerProfile profile, SqlConnectionReader reader,
    SqlConnectionWriter writer, Guid connectionId)
{
    string triggerName = "TR_WayPointCiRollback_" + Guid.NewGuid().ToString("N");
    bool triggerCreated = false;
    try
    {
        await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = $"CREATE TRIGGER [dbo].[{triggerName}] ON [dbo].[WayPointConnectionAudit] AFTER INSERT AS BEGIN IF EXISTS (SELECT 1 FROM inserted WHERE [Operation] IN ('UPDATE','DELETE')) THROW 51000, 'Intentional disposable SQL CI rollback check', 1; END;";
            await create.ExecuteNonQueryAsync();
            triggerCreated = true;
        }

        var beforeUpdate = Find((await reader.LoadAsync(profile)).Roots, connectionId);
        string originalName = beforeUpdate.Name;
        byte[] originalVersion = beforeUpdate.SqlRowVersion?.ToArray()
            ?? throw new InvalidOperationException("The CI rollback fixture has no rowversion before update.");
        string originalRevision = await reader.ReadRevisionAsync(profile, null)
            ?? throw new InvalidOperationException("The CI workspace revision is missing before injected rollback checks.");
        int originalArchiveCount = (await writer.GetRestorableArchivesAsync()).Count;

        beforeUpdate.Name = originalName + " rollback";
        bool updateRejected = false;
        try { await writer.UpdateAsync(beforeUpdate, "WayPoint SQL CI rollback probe"); }
        catch (SqlException exception) when (exception.Number == 51000) { updateRejected = true; }
        Require(updateRejected, "An audit-trigger failure aborts the targeted update in the disposable database");
        var afterUpdate = Find((await reader.LoadAsync(profile)).Roots, connectionId);
        Require(afterUpdate.Name == originalName && afterUpdate.SqlRowVersion!.SequenceEqual(originalVersion),
            "Injected update failure rolls back the target row and rowversion");
        Require((await writer.GetRestorableArchivesAsync()).Count == originalArchiveCount &&
            await reader.ReadRevisionAsync(profile, null) == originalRevision,
            "Injected update failure leaves archive count and workspace revision unchanged");

        var beforeDelete = Find((await reader.LoadAsync(profile)).Roots, connectionId);
        bool deleteRejected = false;
        try { await writer.DeleteSubtreeAsync(beforeDelete, "WayPoint SQL CI rollback probe"); }
        catch (SqlException exception) when (exception.Number == 51000) { deleteRejected = true; }
        Require(deleteRejected, "An audit-trigger failure aborts the targeted delete in the disposable database");
        var afterDelete = Find((await reader.LoadAsync(profile)).Roots, connectionId);
        Require(afterDelete.Name == originalName && afterDelete.SqlRowVersion!.SequenceEqual(originalVersion),
            "Injected delete failure leaves the live record and rowversion unchanged");
        Require((await writer.GetRestorableArchivesAsync()).Count == originalArchiveCount &&
            await reader.ReadRevisionAsync(profile, null) == originalRevision,
            "Injected delete failure rolls back archive/audit rows and workspace revision");
        Console.WriteLine("Injected audit failures rolled back both targeted updates and archive deletes in the disposable SQL CI database.");
    }
    finally
    {
        if (triggerCreated)
        {
            await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
            await connection.OpenAsync();
            await using var drop = connection.CreateCommand();
            drop.CommandText = $"DROP TRIGGER [dbo].[{triggerName}];";
            await drop.ExecuteNonQueryAsync();
        }
    }
}

static async Task VerifyOperatorWriteBoundaryAsync(SqlServerProfile profile)
{
    string principal = "WayPointOperatorBoundary_" + Guid.NewGuid().ToString("N");
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    try
    {
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = $"CREATE USER [{principal}] WITHOUT LOGIN; ALTER ROLE [WayPoint_Operators] ADD MEMBER [{principal}];";
            await create.ExecuteNonQueryAsync();
        }

        foreach (string procedure in new[]
        {
            "dbo.WayPointCreateConnection", "dbo.WayPointUpdateConnection", "dbo.WayPointMoveConnections",
            "dbo.WayPointDeleteConnection", "dbo.WayPointDeleteConnections", "dbo.WayPointRestoreBatch",
            "dbo.WayPointListRestorableArchives"
        })
        {
            await using var probe = connection.CreateCommand();
            probe.CommandText = $"EXECUTE AS USER=N'{principal}'; SELECT HAS_PERMS_BY_NAME(@objectName,N'OBJECT',N'EXECUTE'); REVERT;";
            probe.Parameters.Add(new SqlParameter("@objectName", SqlDbType.NVarChar, 256) { Value = procedure });
            Require(Convert.ToInt32(await probe.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 1,
                $"WayPoint_Operators can execute the required mutation procedure {procedure}");
        }

        foreach (string table in new[]
        {
            "dbo.tblCons", "dbo.tblRoot", "dbo.tblUpdate", "dbo.WayPointConnectionArchive",
            "dbo.WayPointConnectionAudit", "dbo.WayPointSchemaVersion", "dbo.WayPointWorkspaceRevision"
        })
        foreach (string permission in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            await using var probe = connection.CreateCommand();
            probe.CommandText = $"EXECUTE AS USER=N'{principal}'; SELECT HAS_PERMS_BY_NAME(@objectName,N'OBJECT',@permission); REVERT;";
            probe.Parameters.Add(new SqlParameter("@objectName", SqlDbType.NVarChar, 256) { Value = table });
            probe.Parameters.Add(new SqlParameter("@permission", SqlDbType.NVarChar, 32) { Value = permission });
            Require(Convert.ToInt32(await probe.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 0,
                $"WayPoint_Operators is denied direct {permission} on {table}");
        }

        foreach (string permission in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            await using var probe = connection.CreateCommand();
            probe.CommandText = $"EXECUTE AS USER=N'{principal}'; SELECT HAS_PERMS_BY_NAME(N'dbo.WayPointConnectionArchive',N'OBJECT',@permission); REVERT;";
            probe.Parameters.Add(new SqlParameter("@permission", SqlDbType.NVarChar, 32) { Value = permission });
            Require(Convert.ToInt32(await probe.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 0,
                $"WayPoint_Operators is denied direct {permission} on the archive");
        }

        await using (var archiveRead = connection.CreateCommand())
        {
            archiveRead.CommandText = $"EXECUTE AS USER=N'{principal}'; SELECT HAS_PERMS_BY_NAME(N'dbo.WayPointConnectionArchive',N'OBJECT',N'SELECT'); REVERT;";
            Require(Convert.ToInt32(await archiveRead.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 0,
                "WayPoint_Operators cannot read archived credential payloads directly");
        }

        foreach (string type in new[] { "dbo.WayPointWriteValue", "dbo.WayPointMoveChange", "dbo.WayPointDeleteValue" })
        foreach (string permission in new[] { "EXECUTE", "REFERENCES" })
        {
            await using var probe = connection.CreateCommand();
            probe.CommandText = $"EXECUTE AS USER=N'{principal}'; SELECT HAS_PERMS_BY_NAME(@typeName,N'TYPE',@permission); REVERT;";
            probe.Parameters.Add(new SqlParameter("@typeName", SqlDbType.NVarChar, 256) { Value = type });
            probe.Parameters.Add(new SqlParameter("@permission", SqlDbType.NVarChar, 32) { Value = permission });
            Require(Convert.ToInt32(await probe.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 1,
                $"WayPoint_Operators has {permission} on required table type {type}");
        }

        await VerifyOperatorCreateProcedureAsync(connection, principal);
    }
    finally
    {
        await using var cleanup = connection.CreateCommand();
        cleanup.CommandText = $"IF DATABASE_PRINCIPAL_ID(N'{principal}') IS NOT NULL BEGIN ALTER ROLE [WayPoint_Operators] DROP MEMBER [{principal}]; DROP USER [{principal}]; END;";
        await cleanup.ExecuteNonQueryAsync();
    }
}

static async Task VerifyOperatorCreateProcedureAsync(SqlConnection connection, string principal)
{
    var node = NewConnection("CI operator procedure", "ci-operator.example.invalid");
    var writer = new SqlConnectionWriter(new SqlServerProfile("operator-procedure", "operator-procedure", true));
    var getValues = typeof(SqlConnectionWriter).GetMethod("GetValues", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The connection writer field mapping could not be located for the operator procedure fixture.");
    var values = (Dictionary<string, object?>?)getValues.Invoke(writer, [node, null, 0, true, false, null])
        ?? throw new InvalidOperationException("The connection writer did not produce the operator procedure fixture values.");
    var table = new DataTable();
    table.Columns.Add("FieldName", typeof(string));
    table.Columns.Add("FieldValue", typeof(string));
    table.Columns.Add("IsNull", typeof(bool));
    foreach (var (name, value) in values)
    {
        string? text = value switch
        {
            null or DBNull => null,
            bool boolean => boolean ? "1" : "0",
            DateTime dateTime => dateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
        table.Rows.Add(name, (object?)text ?? DBNull.Value, value is null or DBNull);
    }

    await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
    bool impersonating = false;
    try
    {
        await using (var executeAs = connection.CreateCommand())
        {
            executeAs.Transaction = transaction;
            executeAs.CommandText = $"EXECUTE AS USER=N'{principal}';";
            await executeAs.ExecuteNonQueryAsync();
            impersonating = true;
        }

        byte[]? rowVersion;
        await using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandType = CommandType.StoredProcedure;
            create.CommandText = "dbo.WayPointCreateConnection";
            create.Parameters.Add(new SqlParameter("@Values", SqlDbType.Structured)
            {
                TypeName = "dbo.WayPointWriteValue",
                Value = table
            });
            rowVersion = await create.ExecuteScalarAsync() as byte[];
        }
        Require(rowVersion is { Length: 8 }, "A restricted WayPoint_Operators principal can create a row through WayPointCreateConnection");

        await using (var revert = connection.CreateCommand())
        {
            revert.Transaction = transaction;
            revert.CommandText = "REVERT;";
            await revert.ExecuteNonQueryAsync();
            impersonating = false;
        }

        await using (var audit = connection.CreateCommand())
        {
            audit.Transaction = transaction;
            audit.CommandText = "SELECT [Actor] FROM [dbo].[WayPointConnectionAudit] WHERE [Operation]='CREATE' AND [ConnectionId]=@id;";
            audit.Parameters.Add(new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = node.Id });
            string? actor = (string?)await audit.ExecuteScalarAsync();
            await using var login = connection.CreateCommand();
            login.Transaction = transaction;
            login.CommandText = "SELECT ORIGINAL_LOGIN();";
            string originalLogin = (string?)await login.ExecuteScalarAsync() ?? "";
            Require(string.Equals(actor, originalLogin, StringComparison.Ordinal),
                "The procedure audit attributes the operator write to the original login identity");
        }
    }
    finally
    {
        if (transaction.Connection is not null) await transaction.RollbackAsync();
        if (impersonating)
        {
            try
            {
                await using var revert = connection.CreateCommand();
                revert.CommandText = "REVERT;";
                await revert.ExecuteNonQueryAsync();
            }
            catch (SqlException)
            {
                // The connection is confined to this disposable CI database and closes after principal cleanup.
            }
        }
    }
}

static async Task VerifyRestoreDepthBoundaryAsync(SqlServerProfile profile)
{
    var reader = new SqlConnectionReader();
    var writer = new SqlConnectionWriter(profile);
    var depthRoot = new ConnectionNode { Name = "CI restore-depth root", Protocol = "Folder" };
    try
    {
        await writer.CreateAsync(depthRoot, null, "WayPoint CI restore-depth boundary");
        var level254 = depthRoot;
        for (int depth = 2; depth <= 254; depth++)
        {
            var next = new ConnectionNode { Name = $"CI restore-depth {depth}", Protocol = "Folder" };
            await writer.CreateAsync(next, level254, "WayPoint CI restore-depth boundary");
            level254 = next;
        }

        var formerParent = new ConnectionNode { Name = "CI restore-depth former parent", Protocol = "Folder" };
        var destination = new ConnectionNode { Name = "CI restore-depth destination", Protocol = "Folder" };
        await writer.CreateAsync(formerParent, level254, "WayPoint CI restore-depth boundary");
        await writer.CreateAsync(destination, level254, "WayPoint CI restore-depth boundary");
        var archivedLeaf = NewConnection("CI restore-depth archived leaf", "ci-restore-depth.example.invalid");
        await writer.CreateAsync(archivedLeaf, formerParent, "WayPoint CI restore-depth boundary");

        Guid archiveBatchId = await writer.DeleteSubtreeAsync(archivedLeaf, "WayPoint CI restore-depth boundary");
        var afterArchive = await reader.LoadAsync(profile);
        var movedParent = Find(afterArchive.Roots, formerParent.Id);
        var liveDestination = Find(afterArchive.Roots, destination.Id);
        await writer.MoveAsync(movedParent, liveDestination, 0, "WayPoint CI restore-depth boundary");

        var beforeRestore = await reader.LoadAsync(profile);
        Require(GetDepth(beforeRestore.Roots, formerParent.Id) == SqlConnectionReader.MaximumHierarchyDepth,
            "The archive fixture's live external parent is at depth 256 before restore");
        string beforeRevision = await reader.ReadRevisionAsync(profile, null)
            ?? throw new InvalidOperationException("The revision token is missing before the restore-depth boundary check.");
        long beforeLiveCount = await ReadLiveConnectionCountAsync(profile);
        long beforeArchiveCount = await ReadArchiveBatchCountAsync(profile, archiveBatchId);
        int beforeAuditCount = await ReadAuditRowCountAsync(profile);
        Require(beforeArchiveCount == 1, "The boundary fixture contains exactly one archived leaf");

        var archiveBatch = (await writer.GetRestorableArchivesAsync()).Single(batch => batch.Id == archiveBatchId);
        bool restoreRejected = false;
        try
        {
            await writer.RestoreAsync(archiveBatch, "WayPoint CI restore-depth boundary");
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("depth", StringComparison.OrdinalIgnoreCase))
        {
            restoreRejected = true;
        }

        Require(restoreRejected, "Restore rejects an archived leaf whose live parent has moved to depth 256");
        Require(await ReadLiveConnectionCountAsync(profile) == beforeLiveCount,
            "A rejected over-depth restore leaves the live connection count unchanged");
        Require(await ReadArchiveBatchCountAsync(profile, archiveBatchId) == beforeArchiveCount,
            "A rejected over-depth restore leaves the archived row unchanged");
        Require(await ReadAuditRowCountAsync(profile) == beforeAuditCount,
            "A rejected over-depth restore adds no audit records");
        Require(string.Equals(await reader.ReadRevisionAsync(profile, null), beforeRevision, StringComparison.Ordinal),
            "A rejected over-depth restore leaves the workspace revision unchanged");
        Require((await writer.GetRestorableArchivesAsync()).Any(batch => batch.Id == archiveBatchId),
            "A rejected over-depth restore keeps the archive batch restorable");
    }
    finally
    {
        var current = await reader.LoadAsync(profile);
        if (current.Roots.Any(node => node.Id == depthRoot.Id))
            await writer.DeleteSubtreeAsync(Find(current.Roots, depthRoot.Id), "WayPoint CI restore-depth cleanup");
    }
}

static async Task VerifyArchiveSchemaUpgradeAsync(SqlServerProfile profile, SqlWorkspaceSchemaManager schema,
    SqlConnectionReader reader, SqlConnectionWriter writer, Guid connectionId)
{
    const string safeColumn = "Ci]ArchivePayload";
    const string rollbackColumn = "CiArchiveSafeBeforeUnsafe";
    const string unsafeColumn = "CiArchiveRequiredWithoutDefault";
    string constantId = connectionId.ToString("B").ToUpperInvariant();

    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var add = connection.CreateCommand();
        string escapedSafeColumn = safeColumn.Replace("]", "]]", StringComparison.Ordinal);
        add.CommandText = $"ALTER TABLE [dbo].[tblCons] ADD [{escapedSafeColumn}] varchar(80) NULL CONSTRAINT [DF_CI_{safeColumn.Replace("]", "]]", StringComparison.Ordinal)}] DEFAULT ('ci-default'); UPDATE [dbo].[tblCons] SET [{escapedSafeColumn}]=@value WHERE [ConstantID]=@id;";
        add.Parameters.Add(new SqlParameter("@value", SqlDbType.VarChar, 80) { Value = "archive-upgrade-value" });
        add.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = constantId });
        Require(await add.ExecuteNonQueryAsync() == 1, "The safe archive-upgrade fixture updates exactly one live connection");
    }

    await schema.ApplyAsync(profile);
    Require(await schema.IsReadyAsync(profile), "A nullable source column with a default upgrades the archive schema safely");
    await schema.ApplyAsync(profile);
    Require(await schema.IsReadyAsync(profile), "Reapplying the prepared schema after a source-column upgrade is idempotent");
    var snapshot = await reader.LoadAsync(profile);
    var target = Find(snapshot.Roots, connectionId);
    Guid archiveBatchId = await writer.DeleteSubtreeAsync(target, "WayPoint CI archive schema upgrade");
    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var archiveValue = connection.CreateCommand();
        archiveValue.CommandText = $"SELECT [{safeColumn.Replace("]", "]]", StringComparison.Ordinal)}] FROM [dbo].[WayPointConnectionArchive] WHERE [ArchiveBatchId]=@batch AND [ConstantID]=@id;";
        archiveValue.Parameters.Add(new SqlParameter("@batch", SqlDbType.UniqueIdentifier) { Value = archiveBatchId });
        archiveValue.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = constantId });
        Require(string.Equals(Convert.ToString(await archiveValue.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture), "archive-upgrade-value", StringComparison.Ordinal),
            "Deleting after a source-column upgrade archives its value");
    }
    var archive = (await writer.GetRestorableArchivesAsync()).Single(batch => batch.Id == archiveBatchId);
    Require(await writer.RestoreAsync(archive, "WayPoint CI archive schema upgrade") == 1, "The upgraded archive restores the original row");
    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var liveValue = connection.CreateCommand();
        liveValue.CommandText = $"SELECT [{safeColumn.Replace("]", "]]", StringComparison.Ordinal)}] FROM [dbo].[tblCons] WHERE [ConstantID]=@id;";
        liveValue.Parameters.Add(new SqlParameter("@id", SqlDbType.VarChar, 128) { Value = constantId });
        Require(string.Equals(Convert.ToString(await liveValue.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture), "archive-upgrade-value", StringComparison.Ordinal),
            "Restoring after a source-column upgrade preserves the added column value");
    }

    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var addUnsafe = connection.CreateCommand();
        addUnsafe.CommandText = $"ALTER TABLE [dbo].[tblCons] ADD [{rollbackColumn}] varchar(40) NULL; ALTER TABLE [dbo].[tblCons] ADD [{unsafeColumn}] varchar(40) NOT NULL CONSTRAINT [DF_CI_{unsafeColumn}] DEFAULT ('backfilled') WITH VALUES; ALTER TABLE [dbo].[tblCons] DROP CONSTRAINT [DF_CI_{unsafeColumn}];";
        await addUnsafe.ExecuteNonQueryAsync();
    }

    bool rejected = false;
    try { await schema.ApplyAsync(profile); }
    catch (InvalidDataException exception) when (exception.Message.Contains(unsafeColumn, StringComparison.Ordinal)) { rejected = true; }
    Require(rejected, "A new required source column without a default is rejected with a column-specific diagnostic");
    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var checkRollback = connection.CreateCommand();
        checkRollback.CommandText = "SELECT CASE WHEN COL_LENGTH(N'dbo.WayPointConnectionArchive',@safeName) IS NULL AND COL_LENGTH(N'dbo.WayPointConnectionArchive',@unsafeName) IS NULL THEN 1 ELSE 0 END;";
        checkRollback.Parameters.Add(new SqlParameter("@safeName", SqlDbType.NVarChar, 128) { Value = rollbackColumn });
        checkRollback.Parameters.Add(new SqlParameter("@unsafeName", SqlDbType.NVarChar, 128) { Value = unsafeColumn });
        Require(Convert.ToInt32(await checkRollback.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 1,
            "Rejecting an unsafe required column rolls back earlier safe archive-column additions");
    }

    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var cleanupProbeColumns = connection.CreateCommand();
        cleanupProbeColumns.CommandText = $"ALTER TABLE [dbo].[tblCons] DROP COLUMN [{unsafeColumn}],[{rollbackColumn}];";
        await cleanupProbeColumns.ExecuteNonQueryAsync();
    }
    Require(await schema.IsReadyAsync(profile), "Removing the intentionally unsafe source-column probes restores the prepared schema contract");
}

static async Task VerifyComputedConnectionColumnRejectedAsync(SqlServerProfile profile, SqlWorkspaceSchemaManager schema,
    SqlConnectionReader reader)
{
    const string originalNameColumn = "CiComputedConnectionNameSource";
    bool sourceColumnRenamed = false;
    bool computedNameAdded = false;
    try
    {
        await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
        {
            await connection.OpenAsync();
            await using var mutate = connection.CreateCommand();
            mutate.CommandText = "EXEC sys.sp_rename N'dbo.tblCons.Name', N'CiComputedConnectionNameSource', N'COLUMN'; ALTER TABLE [dbo].[tblCons] ADD [Name] AS CONVERT(varchar(128),[CiComputedConnectionNameSource]) PERSISTED;";
            await mutate.ExecuteNonQueryAsync();
            sourceColumnRenamed = true;
            computedNameAdded = true;
        }

        var stateBeforePreparation = await CaptureSchemaPreparationStateAsync(profile, reader);
        Require(!await schema.IsReadyAsync(profile), "A required mRemoteNG connection field backed by a computed column is not write-ready");
        bool preparationRejected = false;
        try
        {
            await schema.ApplyAsync(profile);
        }
        catch (InvalidDataException exception) when (exception.Message.Contains("write-compatible contract", StringComparison.OrdinalIgnoreCase))
        {
            preparationRejected = true;
        }
        Require(preparationRejected, "Schema preparation rejects a computed connection field before making any schema changes");
        var stateAfterPreparation = await CaptureSchemaPreparationStateAsync(profile, reader);
        Require(stateBeforePreparation == stateAfterPreparation,
            "Rejecting a computed connection field preserves schema, connection, archive, audit, version, and revision fingerprints");
    }
    finally
    {
        await using var cleanupConnection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
        await cleanupConnection.OpenAsync();
        await using var cleanup = cleanupConnection.CreateCommand();
        cleanup.CommandText = $"""
            IF COL_LENGTH(N'dbo.tblCons',N'Name') IS NOT NULL AND EXISTS
                (SELECT 1 FROM sys.columns WHERE [object_id]=OBJECT_ID(N'dbo.tblCons') AND [name]=N'Name' AND [is_computed]=1)
                ALTER TABLE [dbo].[tblCons] DROP COLUMN [Name];
            IF COL_LENGTH(N'dbo.tblCons',N'{originalNameColumn}') IS NOT NULL AND COL_LENGTH(N'dbo.tblCons',N'Name') IS NULL
                EXEC sys.sp_rename N'dbo.tblCons.{originalNameColumn}', N'Name', N'COLUMN';
            """;
        await cleanup.ExecuteNonQueryAsync();
    }

    Require(sourceColumnRenamed && computedNameAdded,
        "The generated computed-column fixture was installed before it was evaluated");
    Require(await schema.IsReadyAsync(profile), "Removing the computed-column fixture restores the prepared SQL workspace");
}

static async Task VerifyConnectionCountBoundaryAsync(SqlServerProfile profile, SqlConnectionReader reader,
    SqlConnectionWriter writer, Guid sourceConnectionId)
{
    long before = await ReadLiveConnectionCountAsync(profile);
    int toLimit = checked((int)(SqlConnectionReader.MaximumConnectionCount - before));
    Require(toLimit > 0, "The disposable LocalDB fixture has room to reach the supported connection limit");
    int seeded = await InsertSyntheticCapacityRowsAsync(profile, sourceConnectionId, toLimit);
    Require(seeded == toLimit, "The synthetic capacity fixture inserts exactly enough rows to reach the supported limit");
    Require(await ReadLiveConnectionCountAsync(profile) == SqlConnectionReader.MaximumConnectionCount,
        "The isolated SQL table contains exactly 50,000 live rows at the capacity boundary");

    var atLimit = await reader.LoadAsync(profile);
    Require(atLimit.ConnectionCount == SqlConnectionReader.MaximumConnectionCount,
        "The SQL reader accepts a table containing exactly 50,000 connections");

    var rejectedCreate = NewConnection("CI over-cap create", "ci-over-cap.example.invalid");
    bool createRejected = false;
    try { await writer.CreateAsync(rejectedCreate, null, "WayPoint CI row-cap boundary"); }
    catch (InvalidOperationException exception) when (exception.Message.Contains("supported item limit", StringComparison.OrdinalIgnoreCase))
    {
        createRejected = true;
    }
    Require(createRejected, "SQL create rejects a 50,001st connection with the supported-item-limit error");
    Require(await ReadLiveConnectionCountAsync(profile) == SqlConnectionReader.MaximumConnectionCount,
        "A create rejected at the connection limit leaves the SQL table unchanged");

    int overflowInserted = await InsertSyntheticCapacityRowsAsync(profile, sourceConnectionId, 1);
    Require(overflowInserted == 1 && await ReadLiveConnectionCountAsync(profile) == SqlConnectionReader.MaximumConnectionCount + 1,
        "The fixture can represent one pre-existing over-limit legacy row for read-boundary validation");
    bool readRejected = false;
    try { await reader.LoadAsync(profile); }
    catch (InvalidDataException exception) when (exception.Message.Contains("safe item limit", StringComparison.OrdinalIgnoreCase))
    {
        readRejected = true;
    }
    Require(readRejected, "The SQL reader rejects a table containing 50,001 rows");
    Require(await ReadLiveConnectionCountAsync(profile) == SqlConnectionReader.MaximumConnectionCount + 1,
        "A rejected over-limit SQL read does not modify the legacy table");
}

static async Task<int> InsertSyntheticCapacityRowsAsync(SqlServerProfile profile, Guid sourceConnectionId, int rowCount)
{
    if (rowCount <= 0 || rowCount > SqlConnectionReader.MaximumConnectionCount + 1)
        throw new ArgumentOutOfRangeException(nameof(rowCount));

    long startingIndex = await ReadLiveConnectionCountAsync(profile);
    if (startingIndex + rowCount > SqlConnectionReader.MaximumConnectionCount + 1L)
        throw new InvalidOperationException("The CI capacity fixture may create at most one row beyond the supported limit.");

    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    var columns = new List<(string Name, bool IsIdentity, bool IsComputed, string TypeName)>();
    await using (var readColumns = connection.CreateCommand())
    {
        readColumns.CommandText = "SELECT c.[name],c.[is_identity],c.[is_computed],t.[name] FROM sys.columns AS c INNER JOIN sys.types AS t ON t.[user_type_id]=c.[user_type_id] WHERE c.[object_id]=OBJECT_ID(N'dbo.tblCons') ORDER BY c.[column_id];";
        await using var columnReader = await readColumns.ExecuteReaderAsync();
        while (await columnReader.ReadAsync())
            columns.Add((columnReader.GetString(0), columnReader.GetBoolean(1), columnReader.GetBoolean(2), columnReader.GetString(3)));
    }

    var insertable = columns.Where(column => !column.IsIdentity && !column.IsComputed &&
        !column.TypeName.Equals("timestamp", StringComparison.OrdinalIgnoreCase) &&
        !column.TypeName.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
    Require(insertable.Any(column => column.Name.Equals("ConstantID", StringComparison.OrdinalIgnoreCase)) &&
        insertable.Any(column => column.Name.Equals("Name", StringComparison.OrdinalIgnoreCase)),
        "The isolated fixture exposes the required mRemoteNG connection identifier and name columns");

    static string QuoteIdentifier(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";
    string[] selectedValues = insertable.Select(column => column.Name.ToUpperInvariant() switch
    {
        "CONSTANTID" => "UPPER(CONCAT('{',CONVERT(varchar(36),NEWID()),'}'))",
        "NAME" => "CONCAT('CI capacity ',CONVERT(varchar(12),@startingIndex+[CapacityRows].[Sequence]))",
        "PARENTID" => "NULL",
        "POSITIONID" => "CONVERT(int,@startingIndex+[CapacityRows].[Sequence])",
        _ => "[SourceRow]." + QuoteIdentifier(column.Name)
    }).ToArray();

    string commandText = $"""
        ;WITH [CapacityRows] AS
        (
            SELECT TOP (@rowCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS [Sequence]
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b CROSS JOIN (VALUES (1),(2),(3),(4)) AS c([Value])
        )
        INSERT INTO [dbo].[tblCons] ({string.Join(",", insertable.Select(column => QuoteIdentifier(column.Name)))})
        SELECT {string.Join(",", selectedValues)}
        FROM [CapacityRows]
        CROSS JOIN (SELECT * FROM [dbo].[tblCons] WHERE [ConstantID]=@sourceConnectionId) AS [SourceRow];
        SELECT @@ROWCOUNT;
        """;

    await using var command = connection.CreateCommand();
    command.CommandText = commandText;
    command.Parameters.Add(new SqlParameter("@rowCount", SqlDbType.Int) { Value = rowCount });
    command.Parameters.Add(new SqlParameter("@startingIndex", SqlDbType.BigInt) { Value = startingIndex });
    command.Parameters.Add(new SqlParameter("@sourceConnectionId", SqlDbType.VarChar, 128)
    {
        Value = sourceConnectionId.ToString("B").ToUpperInvariant()
    });
    return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
}

static async Task VerifyAuditContractFailureAsync(SqlServerProfile profile, SqlWorkspaceSchemaManager schema,
    SqlConnectionReader reader)
{
    const string sourceProbe = "CiAuditRollbackProbe";
    const string requiredAuditColumn = "CiRequiredAuditNoDefault";
    Require(await ReadLiveConnectionCountAsync(profile) == 0, "Audit contract failure starts before any live connection is created");
    Require(await ReadAuditRowCountAsync(profile) == 0, "Audit contract failure starts with an empty audit table so a required column can be injected safely");

    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var inject = connection.CreateCommand();
        inject.CommandText = $"ALTER TABLE [dbo].[tblCons] ADD [{sourceProbe}] varchar(32) NULL; ALTER TABLE [dbo].[WayPointConnectionAudit] ADD [{requiredAuditColumn}] varchar(32) NOT NULL;";
        await inject.ExecuteNonQueryAsync();
    }
    Require(!await SchemaColumnExistsAsync(profile, "WayPointConnectionArchive", sourceProbe),
        "The audit-failure fixture has a pending safe archive column before preparation");

    await VerifyPreparationRejectsWithoutMutationAsync(profile, schema, reader, "extra required audit column without default", sourceProbe);

    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var removeFixture = connection.CreateCommand();
        removeFixture.CommandText = $"ALTER TABLE [dbo].[WayPointConnectionAudit] DROP COLUMN [{requiredAuditColumn}]; ALTER TABLE [dbo].[tblCons] DROP COLUMN [{sourceProbe}];";
        await removeFixture.ExecuteNonQueryAsync();
    }
    await schema.ApplyAsync(profile);
    Require(await schema.IsReadyAsync(profile), "Removing the synthetic audit contract violation restores readiness");
}

static async Task VerifyArchiveMetadataContractFailuresAsync(SqlServerProfile profile,
    SqlWorkspaceSchemaManager schema, SqlConnectionReader reader)
{
    const string safeIdentityProbe = "CiIdentityRollbackProbe";
    const string sourceIdentityProbe = "CiArchiveIdentityProbe";
    const string sourceIdentityDefault = "DF_CI_CiArchiveIdentityProbe";
    Require(await ReadArchiveRowCountAsync(profile) == 0,
        "The identity mismatch fixture runs before any archive rows exist, allowing the test-only archive column replacement without losing archived data");

    // Port has matching SQL type, size, precision, scale, and nullability in
    // tblCons and the archive. Replacing only the archive copy with IDENTITY
    // isolates the identity metadata mismatch.
    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var inject = connection.CreateCommand();
        inject.CommandText = $"ALTER TABLE [dbo].[tblCons] ADD [{safeIdentityProbe}] varchar(32) NULL; ALTER TABLE [dbo].[tblCons] ADD [{sourceIdentityProbe}] int NOT NULL CONSTRAINT [{sourceIdentityDefault}] DEFAULT (0) WITH VALUES; ALTER TABLE [dbo].[WayPointConnectionArchive] DROP COLUMN [Port]; ALTER TABLE [dbo].[WayPointConnectionArchive] ADD [Port] int IDENTITY(1,1) NOT NULL;";
        await inject.ExecuteNonQueryAsync();
    }
    await VerifyPreparationRejectsWithoutMutationAsync(profile, schema, reader, "archive identity mismatch", safeIdentityProbe, "Port");

    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var removeFixture = connection.CreateCommand();
        removeFixture.CommandText = $"ALTER TABLE [dbo].[WayPointConnectionArchive] DROP COLUMN [Port]; ALTER TABLE [dbo].[WayPointConnectionArchive] ADD [Port] int NOT NULL; ALTER TABLE [dbo].[tblCons] DROP CONSTRAINT [{sourceIdentityDefault}]; ALTER TABLE [dbo].[tblCons] DROP COLUMN [{sourceIdentityProbe}]; ALTER TABLE [dbo].[tblCons] DROP COLUMN [{safeIdentityProbe}];";
        await removeFixture.ExecuteNonQueryAsync();
    }
    await schema.ApplyAsync(profile);
    Require(await schema.IsReadyAsync(profile), "Restoring the archive Port column and removing source probes restores readiness");

    const string safeCollationProbe = "CiCollationRollbackProbe";
    const string sourceCollationProbe = "CiArchiveCollationProbe";
    (string sourceCollation, string alternateCollation) = await GetDistinctTestCollationsAsync(profile);
    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var inject = connection.CreateCommand();
        inject.CommandText = $"ALTER TABLE [dbo].[tblCons] ADD [{safeCollationProbe}] varchar(32) NULL; ALTER TABLE [dbo].[tblCons] ADD [{sourceCollationProbe}] varchar(32) COLLATE {sourceCollation} NULL; ALTER TABLE [dbo].[WayPointConnectionArchive] ADD [{sourceCollationProbe}] varchar(32) COLLATE {alternateCollation} NULL;";
        await inject.ExecuteNonQueryAsync();
    }
    await VerifyPreparationRejectsWithoutMutationAsync(profile, schema, reader, "archive character collation mismatch", safeCollationProbe, sourceCollationProbe);

    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var removeFixture = connection.CreateCommand();
        removeFixture.CommandText = $"ALTER TABLE [dbo].[WayPointConnectionArchive] DROP COLUMN [{sourceCollationProbe}]; ALTER TABLE [dbo].[tblCons] DROP COLUMN [{sourceCollationProbe}]; ALTER TABLE [dbo].[tblCons] DROP COLUMN [{safeCollationProbe}];";
        await removeFixture.ExecuteNonQueryAsync();
    }
    await schema.ApplyAsync(profile);
    Require(await schema.IsReadyAsync(profile), "Removing synthetic collation mismatches restores readiness");
}

static async Task VerifyPreparationRejectsWithoutMutationAsync(SqlServerProfile profile,
    SqlWorkspaceSchemaManager schema, SqlConnectionReader reader, string caseName, params string[] archiveColumnsExpectedAbsent)
{
    Require(!await schema.IsReadyAsync(profile), $"Write readiness rejects the {caseName} schema");
    foreach (string column in archiveColumnsExpectedAbsent)
        Require(!await SchemaColumnExistsAsync(profile, "WayPointConnectionArchive", column),
            $"The {caseName} fixture starts without the pending archive column '{column}'");

    var before = await CaptureSchemaPreparationStateAsync(profile, reader);
    bool rejected = false;
    try { await schema.ApplyAsync(profile); }
    catch (InvalidDataException) { rejected = true; }
    Require(rejected, $"Schema preparation rejects the {caseName} fixture");
    Require(!await schema.IsReadyAsync(profile), $"The {caseName} schema remains unready after rejected preparation");

    var after = await CaptureSchemaPreparationStateAsync(profile, reader);
    Require(string.Equals(before.Schema, after.Schema, StringComparison.Ordinal),
        $"Rejected {caseName} preparation rolls back all schema metadata changes");
    Require(string.Equals(before.SchemaVersions, after.SchemaVersions, StringComparison.Ordinal),
        $"Rejected {caseName} preparation leaves schema-version records unchanged");
    Require(string.Equals(before.Connections, after.Connections, StringComparison.Ordinal),
        $"Rejected {caseName} preparation leaves every live connection value and rowversion unchanged");
    Require(string.Equals(before.Archive, after.Archive, StringComparison.Ordinal),
        $"Rejected {caseName} preparation leaves archived payloads unchanged");
    Require(string.Equals(before.Audit, after.Audit, StringComparison.Ordinal),
        $"Rejected {caseName} preparation adds no audit records or alters prior audit rows");
    Require(string.Equals(before.Revision, after.Revision, StringComparison.Ordinal),
        $"Rejected {caseName} preparation leaves the workspace revision unchanged");
    foreach (string column in archiveColumnsExpectedAbsent)
        Require(!await SchemaColumnExistsAsync(profile, "WayPointConnectionArchive", column),
            $"Rejected {caseName} preparation rolls back the pending archive column '{column}'");
}

static async Task<(string Schema, string SchemaVersions, string Connections, string Archive, string Audit, string Revision)>
    CaptureSchemaPreparationStateAsync(SqlServerProfile profile, SqlConnectionReader reader)
{
    string revision = await reader.ReadRevisionAsync(profile, null)
        ?? throw new InvalidOperationException("The CI schema preparation fixture has no workspace revision row.");
    return (
        await ReadSchemaFingerprintAsync(profile),
        await ReadTableDataFingerprintAsync(profile, "WayPointSchemaVersion"),
        await ReadTableDataFingerprintAsync(profile, "tblCons"),
        await ReadTableDataFingerprintAsync(profile, "WayPointConnectionArchive"),
        await ReadTableDataFingerprintAsync(profile, "WayPointConnectionAudit"),
        revision);
}

static async Task<string> ReadSchemaFingerprintAsync(SqlServerProfile profile)
{
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    var rows = new List<string>();
    foreach (string query in new[]
    {
        "SELECT CONCAT('O|',s.[name],'.',o.[name],'|',o.[object_id],'|',o.[type],'|',CONVERT(varchar(33),o.[modify_date],126),'|',COALESCE(CONVERT(varchar(128),HASHBYTES('SHA2_256',CONVERT(varbinary(max),m.[definition])),2),'')) FROM sys.objects AS o INNER JOIN sys.schemas AS s ON s.[schema_id]=o.[schema_id] LEFT JOIN sys.sql_modules AS m ON m.[object_id]=o.[object_id] WHERE o.[is_ms_shipped]=0 ORDER BY s.[name],o.[name],o.[object_id];",
        "SELECT CONCAT('C|',s.[name],'.',o.[name],'|',c.[column_id],'|',c.[name],'|',ty.[name],'|',c.[max_length],'|',c.[precision],'|',c.[scale],'|',c.[is_nullable],'|',c.[is_identity],'|',c.[is_computed],'|',COALESCE(dc.[definition],''),'|',COALESCE(c.[collation_name],'')) FROM sys.columns AS c INNER JOIN sys.objects AS o ON o.[object_id]=c.[object_id] INNER JOIN sys.schemas AS s ON s.[schema_id]=o.[schema_id] INNER JOIN sys.types AS ty ON ty.[user_type_id]=c.[user_type_id] LEFT JOIN sys.default_constraints AS dc ON dc.[object_id]=c.[default_object_id] WHERE o.[is_ms_shipped]=0 AND o.[type]='U' ORDER BY s.[name],o.[name],c.[column_id];",
        "SELECT CONCAT('I|',s.[name],'.',t.[name],'|',i.[index_id],'|',COALESCE(i.[name],''),'|',i.[type_desc],'|',i.[is_unique],'|',i.[is_primary_key],'|',i.[is_disabled],'|',i.[is_hypothetical],'|',i.[has_filter],'|',COALESCE(i.[filter_definition],''),'|',COALESCE(ic.[index_column_id],0),'|',COALESCE(c.[name],''),'|',COALESCE(ic.[key_ordinal],0),'|',COALESCE(ic.[is_included_column],0)) FROM sys.indexes AS i INNER JOIN sys.tables AS t ON t.[object_id]=i.[object_id] INNER JOIN sys.schemas AS s ON s.[schema_id]=t.[schema_id] LEFT JOIN sys.index_columns AS ic ON ic.[object_id]=i.[object_id] AND ic.[index_id]=i.[index_id] LEFT JOIN sys.columns AS c ON c.[object_id]=ic.[object_id] AND c.[column_id]=ic.[column_id] WHERE i.[index_id]>0 AND t.[is_ms_shipped]=0 ORDER BY s.[name],t.[name],i.[index_id],ic.[index_column_id];",
        "SELECT CONCAT('K|',OBJECT_SCHEMA_NAME(chk.[parent_object_id]),'.',OBJECT_NAME(chk.[parent_object_id]),'|',chk.[name],'|',chk.[definition],'|',chk.[is_disabled],'|',chk.[is_not_trusted]) FROM sys.check_constraints AS chk ORDER BY OBJECT_SCHEMA_NAME(chk.[parent_object_id]),OBJECT_NAME(chk.[parent_object_id]),chk.[name];",
        "SELECT CONCAT('F|',OBJECT_SCHEMA_NAME(fk.[parent_object_id]),'.',OBJECT_NAME(fk.[parent_object_id]),'|',fk.[name],'|',OBJECT_SCHEMA_NAME(fk.[referenced_object_id]),'.',OBJECT_NAME(fk.[referenced_object_id]),'|',fk.[is_disabled],'|',fk.[is_not_trusted]) FROM sys.foreign_keys AS fk ORDER BY OBJECT_SCHEMA_NAME(fk.[parent_object_id]),OBJECT_NAME(fk.[parent_object_id]),fk.[name];"
    })
    {
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        await using var result = await command.ExecuteReaderAsync();
        while (await result.ReadAsync()) rows.Add(result.GetString(0));
    }
    return string.Join("\n", rows);
}

static async Task<string> ReadTableDataFingerprintAsync(SqlServerProfile profile, string tableName)
{
    (string QualifiedName, string OrderColumn) = tableName switch
    {
        "tblCons" => ("[dbo].[tblCons]", "[ConstantID]"),
        "WayPointConnectionArchive" => ("[dbo].[WayPointConnectionArchive]", "[ArchiveId]"),
        "WayPointConnectionAudit" => ("[dbo].[WayPointConnectionAudit]", "[AuditId]"),
        "WayPointSchemaVersion" => ("[dbo].[WayPointSchemaVersion]", "[Version]"),
        "WayPointWorkspaceRevision" => ("[dbo].[WayPointWorkspaceRevision]", "[Id]"),
        _ => throw new ArgumentOutOfRangeException(nameof(tableName))
    };

    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"SELECT * FROM {QualifiedName} ORDER BY {OrderColumn};";
    await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var row = new StringBuilder();
    while (await reader.ReadAsync())
    {
        row.Clear();
        for (int ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            object value = reader.GetValue(ordinal);
            row.Append(reader.GetName(ordinal).Length).Append(':').Append(reader.GetName(ordinal))
                .Append(':');
            if (value is DBNull)
            {
                row.Append('N').Append(';');
                continue;
            }
            string text = value switch
            {
                byte[] bytes => Convert.ToHexString(bytes),
                DateTime dateTime => dateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? "",
                _ => value.ToString() ?? ""
            };
            row.Append('V').Append(text.Length).Append(':').Append(text).Append(';');
        }
        row.Append('\n');
        hash.AppendData(Encoding.UTF8.GetBytes(row.ToString()));
    }
    return Convert.ToHexString(hash.GetHashAndReset());
}

static async Task<bool> SchemaColumnExistsAsync(SqlServerProfile profile, string tableName, string columnName)
{
    string qualifiedName = tableName switch
    {
        "tblCons" => "dbo.tblCons",
        "WayPointConnectionArchive" => "dbo.WayPointConnectionArchive",
        "WayPointConnectionAudit" => "dbo.WayPointConnectionAudit",
        _ => throw new ArgumentOutOfRangeException(nameof(tableName))
    };
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT CASE WHEN EXISTS(SELECT 1 FROM sys.columns WHERE [object_id]=OBJECT_ID(@tableName,N'U') AND [name]=@columnName) THEN 1 ELSE 0 END;";
    command.Parameters.Add(new SqlParameter("@tableName", SqlDbType.NVarChar, 256) { Value = qualifiedName });
    command.Parameters.Add(new SqlParameter("@columnName", SqlDbType.NVarChar, 128) { Value = columnName });
    return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 1;
}

static async Task<long> ReadArchiveRowCountAsync(SqlServerProfile profile)
{
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[WayPointConnectionArchive];";
    return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
}

static async Task<(string Source, string Alternate)> GetDistinctTestCollationsAsync(SqlServerProfile profile)
{
    string source;
    await using (var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile)))
    {
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT [collation_name] FROM sys.columns WHERE [object_id]=OBJECT_ID(N'dbo.tblCons') AND [name]=N'Description';";
        source = (string?)await command.ExecuteScalarAsync()
            ?? throw new InvalidDataException("The native schema does not report a Description column collation.");
    }
    if (source.Length == 0 || source.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
        throw new InvalidDataException("The native schema reports an unexpected SQL collation identifier.");

    foreach (string candidate in new[] { "Latin1_General_100_BIN2", "Latin1_General_100_CI_AS" })
    {
        if (candidate.Equals(source, StringComparison.OrdinalIgnoreCase)) continue;
        await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.fn_helpcollations() WHERE [name]=@name;";
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = candidate });
        if (Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) == 1)
            return (source, candidate);
    }
    throw new InvalidOperationException("The CI SQL engine does not provide a known alternate collation for the regression fixture.");
}

static int GetDepth(IEnumerable<ConnectionNode> roots, Guid id)
{
    var pending = new Stack<(ConnectionNode Node, int Depth)>(roots.Reverse().Select(node => (node, 1)));
    while (pending.TryPop(out var current))
    {
        if (current.Node.Id == id) return current.Depth;
        foreach (var child in current.Node.Children.Reverse()) pending.Push((child, current.Depth + 1));
    }
    throw new InvalidOperationException($"CI fixture row {id} was not present in the SQL tree.");
}

static async Task<long> ReadLiveConnectionCountAsync(SqlServerProfile profile)
{
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[tblCons];";
    return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
}

static async Task<long> ReadArchiveBatchCountAsync(SqlServerProfile profile, Guid archiveBatchId)
{
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT_BIG(*) FROM [dbo].[WayPointConnectionArchive] WHERE [ArchiveBatchId]=@batch;";
    command.Parameters.Add(new SqlParameter("@batch", SqlDbType.UniqueIdentifier) { Value = archiveBatchId });
    return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
}

static async Task CreateRotationDeniedPrincipalAsync(SqlServerProfile profile, string principal)
{
    ValidateGeneratedPrincipal(principal);
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"""
        CREATE USER [{principal}] WITHOUT LOGIN;
        GRANT SELECT, UPDATE ON OBJECT::[dbo].[tblRoot] TO [{principal}];
        GRANT SELECT, UPDATE ON OBJECT::[dbo].[tblCons] TO [{principal}];
        GRANT INSERT ON OBJECT::[dbo].[WayPointConnectionAudit] TO [{principal}];
        GRANT SELECT ON OBJECT::[dbo].[WayPointConnectionArchive] TO [{principal}];
        DENY UPDATE ON OBJECT::[dbo].[WayPointConnectionArchive] TO [{principal}];
        """;
    await command.ExecuteNonQueryAsync();
}

static async Task DropRotationDeniedPrincipalAsync(SqlServerProfile profile, string principal)
{
    ValidateGeneratedPrincipal(principal);
    await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile));
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"IF DATABASE_PRINCIPAL_ID(N'{principal}') IS NOT NULL DROP USER [{principal}];";
    await command.ExecuteNonQueryAsync();
}

static void ValidateGeneratedPrincipal(string principal)
{
    const string prefix = "WayPointRotateDenied_";
    if (!principal.StartsWith(prefix, StringComparison.Ordinal) || principal.Length != prefix.Length + 32 ||
        !principal.AsSpan(prefix.Length).ToString().All(Uri.IsHexDigit))
        throw new InvalidOperationException("The disposable SQL test principal name was not generated by the harness.");
}

static bool LocalDbOutputContainsName(string output, string instance)
    => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim())
        .Any(line => string.Equals(line, instance, StringComparison.OrdinalIgnoreCase));

static async Task<string> RunLocalDbCommandAsync(params string[] arguments)
{
    var start = new ProcessStartInfo("SqlLocalDB.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    foreach (string argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the LocalDB management command.");
    Task<string> output = process.StandardOutput.ReadToEndAsync();
    Task<string> error = process.StandardError.ReadToEndAsync();
    Task exitTask = process.WaitForExitAsync();
    try
    {
        await exitTask.WaitAsync(TimeSpan.FromSeconds(20));
    }
    catch (TimeoutException timeout)
    {
        var cleanupFailures = new List<Exception>();
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // The process exited between HasExited and Kill.
        }
        catch (Exception exception)
        {
            // A failed kill must not skip the bounded wait and stream cleanup.
            cleanupFailures.Add(exception);
        }

        try { await exitTask.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        try { await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception exception) { cleanupFailures.Add(exception); }

        if (cleanupFailures.Count > 0)
        {
            cleanupFailures.Insert(0, timeout);
            throw new AggregateException("The SqlLocalDB command timed out and process termination could not be fully confirmed.", cleanupFailures);
        }
        throw new TimeoutException("The SqlLocalDB command exceeded 20 seconds and was terminated.", timeout);
    }
    string result = (await output) + (await error);
    if (process.ExitCode != 0) throw new InvalidOperationException($"LocalDB command failed with exit code {process.ExitCode}: {result.Trim()}");
    return result;
}
