using System.Data;
using System.Data.Common;
using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

public sealed record SqlConnectionTreeReadResult(IReadOnlyList<ConnectionNode> Roots, int ConnectionCount, int UnresolvedParentCount,
    bool CredentialsUnlocked = false, bool RequiresMasterPassword = false, string? Revision = null,
    bool SuppliedRootPasswordAuthenticated = false)
{
    internal IReadOnlyDictionary<Guid, SqlStoredCredentials> Credentials { get; init; } = new Dictionary<Guid, SqlStoredCredentials>();
}

internal sealed record SqlStoredCredentials(string? Password, string? GatewayPassword);

/// <summary>Read-only mRemoteNG row reader. Encrypted credential columns are selected only after the root password marker authenticates.</summary>
public sealed class SqlConnectionReader
{
    internal const int MaximumConnectionCount = 50_000;
    internal const int MaximumHierarchyDepth = 256;
    internal static Func<CancellationToken, Task>? AfterRowsReadTestHook { get; set; }
    internal const int MaximumTextFieldCharacters = 65_536;
    internal const long MaximumMaterializedTextBytes = 128L * 1024 * 1024;
    private static readonly string[] SafeColumns =
    [
        "ConstantID", "ParentID", "PositionID", "Name", "Type", "Description", "Hostname", "Protocol", "Port", "Username", "Expanded",
        "DomainName", "Colors", "Resolution", "RDPAuthenticationLevel", "RedirectDiskDrives", "RedirectPrinters", "RedirectClipboard", "RedirectSound",
        "RedirectAudioCapture", "UseCredSsp", "RDGatewayUsageMethod", "RDGatewayHostname", "RDGatewayUsername", "RDGatewayDomain", "RDGatewayUseConnectionCredentials",
        "InheritPort", "InheritUsername", "InheritDomain", "InheritResolution", "InheritColors", "InheritRedirectDiskDrives",
        "InheritRedirectPrinters", "InheritRedirectClipboard", "InheritRedirectSound", "InheritRedirectAudioCapture", "InheritUseCredSsp", "InheritRDPAuthenticationLevel",
        "InheritRDGatewayUsageMethod", "InheritRDGatewayHostname", "InheritRDGatewayUsername", "InheritRDGatewayDomain", "InheritRDGatewayUseConnectionCredentials",
        "InheritPassword", "InheritRDGatewayPassword", "WayPointOptions", "WayPointRowVersion"
    ];

    public static string BuildSelectCommand(IEnumerable<string> observedColumns, bool includeEncryptedPasswords = false)
    {
        ArgumentNullException.ThrowIfNull(observedColumns);
        var available = observedColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] required = ["ConstantID", "ParentID", "PositionID", "Name", "Type", "Hostname", "Protocol", "Port", "Username"];
        var missing = required.Where(column => !available.Contains(column)).ToArray();
        if (missing.Length > 0) throw new InvalidDataException($"The mRemoteNG table is missing required columns: {string.Join(", ", missing)}.");
        var encryptedCredentialColumns = includeEncryptedPasswords
            ? new[] { "Password", "RDGatewayPassword" }.Where(available.Contains)
            : [];
        var selected = SafeColumns.Where(available.Contains).Concat(encryptedCredentialColumns).ToArray();
        var projection = string.Join(", ", selected.Select(column => $"[{column}]"));
        // MapRows sorts the hierarchy locally. Sorting wide nvarchar(max) rows in SQL can
        // request a large memory grant and stall otherwise small LocalDB/Azure databases.
        return $"SELECT {projection} FROM [dbo].[tblCons];";
    }

    internal static bool HasRevisionChanged(string? previous, string? current) =>
        current is null || !StringComparer.Ordinal.Equals(previous, current);

    internal static bool ShouldReloadTree(bool priorRefreshFailed, string? previousRevision, string? currentRevision) =>
        priorRefreshFailed || HasRevisionChanged(previousRevision, currentRevision);

    public async Task<string?> ReadRevisionAsync(SqlServerProfile profile, string? sessionPassword, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(SqlSchemaInspector.BuildConnectionString(profile, sessionPassword));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 10;
        try
        {
            command.CommandText = "SELECT [Revision] FROM [dbo].[WayPointWorkspaceRevision] WHERE [Id]=1;";
            object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (value is long revision) return revision.ToString(CultureInfo.InvariantCulture);
            if (value is not null) return Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            throw new InvalidDataException("The prepared SQL workspace revision row is missing.");
        }
        catch (SqlException ex) when (ex.Number is 207 or 208)
        {
            // Older prepared schemas do not have the indexed revision row yet.
        }
        command.Parameters.Clear();
        command.CommandText = "SELECT COUNT_BIG(1), MAX([WayPointRowVersion]) FROM [dbo].[tblCons];";
        try
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            long count = reader.GetInt64(0);
            string maximum = reader.IsDBNull(1) ? "" : Convert.ToHexString((byte[])reader.GetValue(1));
            return $"{count}:{maximum}";
        }
        catch (SqlException ex) when (ex.Number is 207 or 208)
        {
            // Databases that have not been prepared do not have the rowversion column.
            return null;
        }
    }

    public async Task<SqlConnectionTreeReadResult> LoadAsync(SqlServerProfile profile, string? sessionPassword = null, CancellationToken cancellationToken = default, string? mRemoteRootPassword = null)
    {
        var inspector = new SqlSchemaInspector();
        var report = await inspector.InspectAsync(profile, sessionPassword, cancellationToken).ConfigureAwait(false);
        if (!report.LooksLikeMRemoteNg)
            throw new InvalidDataException("The database must contain exactly one supported dbo.tblCons, dbo.tblRoot, and dbo.tblUpdate table with the required mRemoteNG columns. No rows were read.");
        var table = report.Tables.Values.Single(item => item.Name.Equals("tblCons", StringComparison.OrdinalIgnoreCase));
        var rootTable = report.Tables.Values.Single(item => item.Name.Equals("tblRoot", StringComparison.OrdinalIgnoreCase));
        // The data and root-marker queries below use dbo-qualified names. Reject
        // alternate schemas and same-name duplicates during metadata discovery,
        // before issuing any table data query.
        if (!table.Schema.Equals("dbo", StringComparison.OrdinalIgnoreCase) ||
            !rootTable.Schema.Equals("dbo", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The mRemoteNG connection, root, and update tables must be uniquely located in dbo. No rows were read.");

        var connectionString = SqlSchemaInspector.BuildConnectionString(profile, sessionPassword);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        bool suppliedRootPasswordAuthenticated = mRemoteRootPassword is not null &&
            await TryReadRootKeyAsync(connection, transaction, rootTable, mRemoteRootPassword, cancellationToken).ConfigureAwait(false);
        string? decryptionKey = suppliedRootPasswordAuthenticated
            ? mRemoteRootPassword
            : await TryReadRootKeyAsync(connection, transaction, rootTable, MRemoteNgSqlCredentialCrypto.DefaultRootKey, cancellationToken).ConfigureAwait(false)
                ? MRemoteNgSqlCredentialCrypto.DefaultRootKey
                : null;
        bool hasEncryptedPasswords = decryptionKey is null && await HasStoredPasswordsAsync(connection, transaction, table.Columns, cancellationToken).ConfigureAwait(false);
        command.CommandText = BuildSelectCommand(table.Columns, includeEncryptedPasswords: decryptionKey is not null);
        command.CommandType = CommandType.Text;
        command.CommandTimeout = 20;
        DataTable rows;
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false))
            rows = await ReadBoundedRowsAsync(reader, cancellationToken).ConfigureAwait(false);
        var afterRowsReadTestHook = AfterRowsReadTestHook;
        if (afterRowsReadTestHook is not null) await afterRowsReadTestHook(cancellationToken).ConfigureAwait(false);
        string? revision = null;
        if (table.Columns.Contains("WayPointRowVersion", StringComparer.OrdinalIgnoreCase))
        {
            await using var revisionCommand = connection.CreateCommand();
            revisionCommand.Transaction = transaction;
            revisionCommand.CommandTimeout = 10;
            try
            {
                revisionCommand.CommandText = "SELECT [Revision] FROM [dbo].[WayPointWorkspaceRevision] WHERE [Id]=1;";
                object? value = await revisionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (value is long revisionValue) revision = revisionValue.ToString(CultureInfo.InvariantCulture);
                else if (value is not null) revision = Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                else throw new InvalidDataException("The prepared SQL workspace revision row is missing.");
            }
            catch (SqlException ex) when (ex.Number is 207 or 208)
            {
                revisionCommand.CommandText = "SELECT COUNT_BIG(1), MAX([WayPointRowVersion]) FROM [dbo].[tblCons];";
                await using var revisionReader = await revisionCommand.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
                if (await revisionReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    revision = $"{revisionReader.GetInt64(0)}:{(revisionReader.IsDBNull(1) ? "" : Convert.ToHexString((byte[])revisionReader.GetValue(1)))}";
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var loaded = MapDatabaseRows(rows, decryptionKey, SqlWorkspaceKey.For(profile));
        return loaded with { CredentialsUnlocked = decryptionKey is not null, RequiresMasterPassword = hasEncryptedPasswords,
            Revision = revision, SuppliedRootPasswordAuthenticated = suppliedRootPasswordAuthenticated };
    }

    internal static async Task<DataTable> ReadBoundedRowsAsync(DbDataReader reader, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var rows = new DataTable("tblCons");
        for (int ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            Type fieldType = reader.GetFieldType(ordinal);
            if (fieldType != typeof(string) && fieldType != typeof(bool) && fieldType != typeof(byte) &&
                fieldType != typeof(short) && fieldType != typeof(int) && fieldType != typeof(long) &&
                fieldType != typeof(float) && fieldType != typeof(double) && fieldType != typeof(decimal) &&
                fieldType != typeof(DateTime) && fieldType != typeof(Guid) && fieldType != typeof(byte[]))
                throw new InvalidDataException($"SQL column '{reader.GetName(ordinal)}' has an unsupported value type.");
            rows.Columns.Add(reader.GetName(ordinal), fieldType).AllowDBNull = true;
        }

        rows.BeginLoadData();
        long materializedTextBytes = 0;
        try
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (rows.Rows.Count >= MaximumConnectionCount)
                    throw new InvalidDataException("The mRemoteNG connection table exceeds the safe item limit.");
                var values = new object[reader.FieldCount];
                for (int ordinal = 0; ordinal < reader.FieldCount; ordinal++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // ReadAsync already advances the row asynchronously. A synchronous
                    // null test avoids one completed ValueTask per column per row.
                    if (reader.IsDBNull(ordinal))
                    {
                        values[ordinal] = DBNull.Value;
                        continue;
                    }
                    if (reader.GetFieldType(ordinal) == typeof(string))
                    {
                        long chars;
                        try { chars = reader.GetChars(ordinal, 0, null, 0, 0); }
                        catch (InvalidCastException ex)
                        {
                            // Never fall back to GetString here: an unsupported
                            // provider could allocate an arbitrarily large value
                            // before the configured field limit is checked.
                            throw new InvalidDataException($"SQL column '{reader.GetName(ordinal)}' cannot be inspected without materializing the whole value.", ex);
                        }
                        int fieldLimit = reader.GetName(ordinal).Equals("WayPointOptions", StringComparison.OrdinalIgnoreCase) ? 32_768 : MaximumTextFieldCharacters;
                        if (chars > fieldLimit) throw new InvalidDataException($"SQL column '{reader.GetName(ordinal)}' exceeds its supported text size.");
                        materializedTextBytes = checked(materializedTextBytes + chars * sizeof(char));
                        if (materializedTextBytes > MaximumMaterializedTextBytes)
                            throw new InvalidDataException("The SQL connection data exceeds the safe memory limit.");
                        int characterCount = checked((int)chars);
                        if (characterCount == 0)
                        {
                            values[ordinal] = string.Empty;
                            continue;
                        }
                        char[] buffer = ArrayPool<char>.Shared.Rent(characterCount);
                        try
                        {
                            int offset = 0;
                            while (offset < characterCount)
                            {
                                long read = reader.GetChars(ordinal, offset, buffer, offset, characterCount - offset);
                                if (read == 0) throw new EndOfStreamException("A SQL text value ended before its reported length.");
                                offset += checked((int)read);
                            }
                            values[ordinal] = new string(buffer, 0, characterCount);
                        }
                        finally
                        {
                            // Rows can contain user notes and sensitive metadata.
                            // Clear pooled staging memory before it is reused.
                            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
                        }
                    }
                    else values[ordinal] = reader.GetValue(ordinal);
                }
                rows.Rows.Add(values);
            }
        }
        finally { rows.EndLoadData(); }
        return rows;
    }

    public static SqlConnectionTreeReadResult MapRows(DataTable rows, string? mRemoteRootPassword = null)
    {
        using var credentialCrypto = CreateCredentialCryptoContext(rows, mRemoteRootPassword);
        return MapRowsCore(rows, mRemoteRootPassword, credentialCrypto, null);
    }

    internal static SqlConnectionTreeReadResult MapDatabaseRows(DataTable rows, string? mRemoteRootPassword, string? workspaceIdentity = null)
    {
        using var credentialCrypto = CreateCredentialCryptoContext(rows, mRemoteRootPassword);
        try { return MapRowsCore(rows, mRemoteRootPassword, credentialCrypto, workspaceIdentity); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            throw new InvalidDataException("The SQL connection table contains malformed or unverifiable connection data.", ex);
        }
    }

    private static SqlCredentialCryptoContext? CreateCredentialCryptoContext(DataTable rows, string? rootPassword)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (string.IsNullOrWhiteSpace(rootPassword)) return null;
        if (!MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(rootPassword))
            return new SqlCredentialCryptoContext(rootPassword);

        // Most mRemoteNG databases using the public default contain only legacy CBC values.
        // Avoid deriving a WayPoint key on every refresh unless an authenticated WayPoint
        // envelope is actually present in one of the credential columns.
        foreach (string columnName in new[] { "Password", "RDGatewayPassword" })
        {
            if (!rows.Columns.Contains(columnName)) continue;
            foreach (DataRow row in rows.Rows)
                if (row[columnName] is string value && SqlCredentialCryptoContext.IsAuthenticatedEnvelope(value))
                    return new SqlCredentialCryptoContext(rootPassword);
        }
        return null;
    }

    private static SqlConnectionTreeReadResult MapRowsCore(DataTable rows, string? mRemoteRootPassword, SqlCredentialCryptoContext? credentialCrypto, string? workspaceIdentity)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Rows.Count > MaximumConnectionCount) throw new InvalidDataException("The mRemoteNG connection table exceeds the safe item limit.");
        string[] required = ["ConstantID", "ParentID", "PositionID", "Name", "Type", "Hostname", "Protocol", "Port", "Username"];
        var columns = rows.Columns.Cast<DataColumn>().Select(column => column.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = required.Where(column => !columns.Contains(column)).ToArray();
        if (missing.Length > 0) throw new InvalidDataException($"The mRemoteNG row data is missing required columns: {string.Join(", ", missing)}.");

        var byId = new Dictionary<Guid, (ConnectionNode Node, int Position)>();
        var parents = new Dictionary<Guid, string>();
        var storedCredentials = new Dictionary<Guid, SqlStoredCredentials>();
        foreach (DataRow row in rows.Rows)
        {
            string constantId = Text(row, "ConstantID");
            if (!Guid.TryParse(constantId, out var id) || id == Guid.Empty || byId.ContainsKey(id))
                throw new InvalidDataException("The mRemoteNG connection table contains an invalid or duplicate connection identifier.");
            string type = Text(row, "Type");
            bool isFolder = type.Equals("Container", StringComparison.OrdinalIgnoreCase);
            string protocol = isFolder ? "Folder" : Text(row, "Protocol").Trim();
            if (string.IsNullOrWhiteSpace(protocol) || protocol.Length > 32 || protocol.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
                throw new InvalidDataException("The mRemoteNG connection table contains an invalid protocol value.");
            bool inheritPort = Bool(row, "InheritPort");
            bool inheritUsername = Bool(row, "InheritUsername");
            // Validate even when an explicit value is currently inherited. Keeping
            // malformed stored data in the tree would make a later inheritance
            // toggle silently expose a different destination port.
            int? storedPort = NullablePort(row, "Port");
            var node = new ConnectionNode
            {
                Id = id,
                SqlConstantId = constantId,
                SqlParentId = row["ParentID"] is DBNull ? null : Convert.ToString(row["ParentID"], CultureInfo.InvariantCulture),
                SqlRowVersion = Has(row, "WayPointRowVersion") && row["WayPointRowVersion"] is byte[] version ? version.ToArray() : null,
                SqlWorkspaceIdentity = workspaceIdentity,
                SqlInheritPassword = Bool(row, "InheritPassword"), SqlInheritGatewayPassword = Bool(row, "InheritRDGatewayPassword"),
                SqlInheritanceFlags = rows.Columns.Cast<DataColumn>().Where(column => column.ColumnName.StartsWith("Inherit", StringComparison.OrdinalIgnoreCase)).ToDictionary(column => column.ColumnName, column => Bool(row, column.ColumnName), StringComparer.OrdinalIgnoreCase),
                Name = Text(row, "Name"),
                Protocol = protocol,
                Host = Text(row, "Hostname"),
                Port = inheritPort ? null : storedPort,
                DefaultPort = isFolder ? storedPort : null,
                Username = inheritUsername ? "" : Text(row, "Username"),
                DefaultUsername = isFolder ? Text(row, "Username") : "",
                DefaultRdpOptions = isFolder ? ReadRdpOptions(row) : null,
                Notes = Text(row, "Description"),
                IsExpanded = isFolder && Bool(row, "Expanded"),
                InheritPort = inheritPort,
                InheritUsername = inheritUsername,
                InheritRdpOptions = false,
                InheritRdpDomain = !isFolder && Bool(row, "InheritDomain"),
                InheritRdpDisplay = !isFolder && Bool(row, "InheritResolution"),
                InheritRdpColorDepth = !isFolder && Bool(row, "InheritColors"),
                InheritRdpRedirection = !isFolder && Bool(row, "InheritRedirectDiskDrives") && Bool(row, "InheritRedirectPrinters") && Bool(row, "InheritRedirectClipboard"),
                InheritRdpGateway = !isFolder && Bool(row, "InheritRDGatewayUsageMethod") && Bool(row, "InheritRDGatewayHostname") && Bool(row, "InheritRDGatewayUsername") && Bool(row, "InheritRDGatewayDomain") && Bool(row, "InheritRDGatewayUseConnectionCredentials"),
                InheritRdpAudioOutput = !isFolder && Bool(row, "InheritRedirectSound"),
                InheritRdpMicrophone = !isFolder && Bool(row, "InheritRedirectAudioCapture"),
                InheritRdpAudio = !isFolder && Bool(row, "InheritRedirectSound") && Bool(row, "InheritRedirectAudioCapture"),
                InheritRdpSecurity = !isFolder && Bool(row, "InheritUseCredSsp") && Bool(row, "InheritRDPAuthenticationLevel"),
                RdpOptions = ReadRdpOptions(row)
            };
            SqlExtraOptions.Apply(node, Text(row, "WayPointOptions"));
            node.SqlOriginalInheritanceGroups = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["Domain"] = node.InheritRdpDomain, ["Display"] = node.InheritRdpDisplay, ["Colors"] = node.InheritRdpColorDepth,
                ["Redirection"] = node.InheritRdpRedirection, ["Gateway"] = node.InheritRdpGateway,
                ["AudioOutput"] = node.InheritRdpAudioOutput, ["Microphone"] = node.InheritRdpMicrophone,
                ["Security"] = node.InheritRdpSecurity
            };
            if (!string.IsNullOrEmpty(mRemoteRootPassword) && (isFolder || protocol is "RDP" or "SSH" or "SSH2" or "VNC"))
            {
                string encryptedPassword = Text(row, "Password");
                string encryptedGatewayPassword = (isFolder || protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase)) ? Text(row, "RDGatewayPassword") : "";
                if (encryptedPassword.Length > 0 || encryptedGatewayPassword.Length > 0)
                {
                    try
                    {
                        string? password = encryptedPassword.Length > 0 ? DecryptCredential(encryptedPassword, mRemoteRootPassword, credentialCrypto, id, "Password") : null;
                        string? gatewayPassword = encryptedGatewayPassword.Length > 0 ? DecryptCredential(encryptedGatewayPassword, mRemoteRootPassword, credentialCrypto, id, "RDGatewayPassword") : null;
                        storedCredentials[id] = new(password, gatewayPassword);
                    }
                    catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException or DecoderFallbackException)
                    { throw new InvalidDataException("An encrypted mRemoteNG connection credential could not be decoded with its verified connection-list password.", ex); }
                }
            }
            byId.Add(id, (node, Int(row, "PositionID")));
            parents.Add(id, Text(row, "ParentID"));
        }

        var roots = new List<(ConnectionNode Node, int Position)>();
        int unresolvedParents = 0;
        foreach (var pair in byId)
        {
            string parentId = parents[pair.Key];
            if (string.IsNullOrWhiteSpace(parentId) || parentId == "0") { roots.Add(pair.Value); continue; }
            if (!Guid.TryParse(parentId, out var parsedParent) || !byId.TryGetValue(parsedParent, out var parent))
            {
                unresolvedParents++;
                roots.Add(pair.Value);
                continue;
            }
            if (!parent.Node.IsFolder) throw new InvalidDataException("A mRemoteNG connection is parented to a non-folder record.");
            parent.Node.Children.Add(pair.Value.Node);
        }
        var positions = byId.ToDictionary(pair => pair.Key, pair => pair.Value.Position);
        var sortedRoots = roots.OrderBy(item => item.Position).Select(item => item.Node).ToArray();
        var stack = new Stack<(ConnectionNode Node, int Depth)>(sortedRoots.Reverse().Select(node => (node, 1)));
        int reachable = 0;
        while (stack.TryPop(out var current))
        {
            if (current.Depth > MaximumHierarchyDepth) throw new InvalidDataException("The mRemoteNG connection hierarchy exceeds the safe depth limit.");
            reachable++;
            var ordered = current.Node.Children.OrderBy(child => positions[child.Id]).ThenBy(child => child.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            current.Node.Children.Clear();
            foreach (var child in ordered) current.Node.Children.Add(child);
            foreach (var child in ordered.Reverse()) stack.Push((child, current.Depth + 1));
        }
        if (reachable != byId.Count) throw new InvalidDataException("The mRemoteNG connection table contains a cyclic or disconnected folder hierarchy.");
        var effectiveCredentials = new Dictionary<Guid, SqlStoredCredentials>();
        if (mRemoteRootPassword is not null)
        {
            var inherited = new Stack<(ConnectionNode Node, string? Password, string? GatewayPassword)>(sortedRoots.Reverse().Select(node => (node, (string?)null, (string?)null)));
            while (inherited.TryPop(out var current))
            {
                storedCredentials.TryGetValue(current.Node.Id, out var stored);
                string? password = current.Node.SqlInheritPassword ? current.Password : stored?.Password;
                string? gatewayPassword = current.Node.SqlInheritGatewayPassword ? current.GatewayPassword : stored?.GatewayPassword;
                current.Node.SqlHasEffectivePassword = !string.IsNullOrEmpty(password);
                current.Node.SqlHasEffectiveGatewayPassword = !string.IsNullOrEmpty(gatewayPassword);
                if (password is not null || gatewayPassword is not null) effectiveCredentials[current.Node.Id] = new(password, gatewayPassword);
                foreach (var child in current.Node.Children.Reverse()) inherited.Push((child, password, gatewayPassword));
            }
        }
        return new SqlConnectionTreeReadResult(sortedRoots, byId.Count, unresolvedParents) { Credentials = effectiveCredentials };
    }

    private static string DecryptCredential(string cipherText, string rootPassword, SqlCredentialCryptoContext? cryptoContext, Guid connectionId, string purpose)
        => SqlCredentialCryptoContext.IsAuthenticatedEnvelope(cipherText)
            ? (cryptoContext ?? throw new CryptographicException("The authenticated WayPoint credential key is unavailable.")).DecryptForConnection(cipherText, connectionId, purpose)
            : MRemoteNgSqlCredentialCrypto.DecryptLegacy(cipherText, rootPassword);

    private static RdpConnectionOptions ReadRdpOptions(DataRow row)
    {
        int colorDepth = RdpOptionChoices.ParseMRemoteColorDepth(Text(row, "Colors"));
        var resolution = RdpOptionChoices.ParseMRemoteResolution(Text(row, "Resolution"));
        string sound = Text(row, "RedirectSound");
        var audio = sound.Contains("DoNotPlay", StringComparison.OrdinalIgnoreCase) ? RdpAudioRedirection.Disabled :
            sound.Contains("LeaveAtRemote", StringComparison.OrdinalIgnoreCase) ? RdpAudioRedirection.PlayOnRemote : RdpAudioRedirection.PlayOnClient;
        string gatewayUsage = Text(row, "RDGatewayUsageMethod");
        var usage = gatewayUsage.Equals("Always", StringComparison.OrdinalIgnoreCase) ? RdpGatewayUsageMethod.Always :
            gatewayUsage.Equals("Detect", StringComparison.OrdinalIgnoreCase) ? RdpGatewayUsageMethod.Detect : RdpGatewayUsageMethod.Direct;
        return new RdpConnectionOptions(
            Domain: Text(row, "DomainName"),
            DesktopWidth: resolution.Width,
            DesktopHeight: resolution.Height,
            ColorDepth: colorDepth,
            RedirectClipboard: Bool(row, "RedirectClipboard"),
            RedirectDrives: Bool(row, "RedirectDiskDrives"),
            RedirectPrinters: Bool(row, "RedirectPrinters"),
            GatewayHost: Text(row, "RDGatewayHostname"),
            GatewayUsage: usage,
            GatewayAuthentication: RdpGatewayAuthentication.Password,
            AudioRedirection: audio,
            RedirectMicrophone: Bool(row, "RedirectAudioCapture"),
            EnableNetworkLevelAuthentication: Bool(row, "UseCredSsp"),
            GatewayUsername: Text(row, "RDGatewayUsername"),
            GatewayDomain: Text(row, "RDGatewayDomain"),
            UseConnectionCredentials: !Text(row, "RDGatewayUseConnectionCredentials").Equals("No", StringComparison.OrdinalIgnoreCase),
            SmartSizing: RdpOptionChoices.IsMRemoteSmartSizing(Text(row, "Resolution")),
            ServerAuthenticationLevel: RdpOptionChoices.ParseMRemoteServerAuthentication(Text(row, "RDPAuthenticationLevel")));
    }

    private static async Task<bool> TryReadRootKeyAsync(SqlConnection connection, SqlTransaction transaction, SqlTableSchema rootTable, string candidate, CancellationToken cancellationToken)
    {
        if (!rootTable.Name.Equals("tblRoot", StringComparison.OrdinalIgnoreCase) || !rootTable.Columns.Contains("Protected", StringComparer.OrdinalIgnoreCase)) return false;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Key authentication is also used to resolve an uncertain rotation commit. Never
        // accept an arbitrary marker when the root table is malformed or ambiguous.
        command.CommandText = "SELECT TOP (2) [Protected] FROM [dbo].[tblRoot];";
        command.CommandTimeout = 8;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("dbo.tblRoot must contain exactly one non-null connection-list credential marker; no marker was found.");
        if (reader.IsDBNull(0))
            throw new InvalidDataException("dbo.tblRoot contains a null connection-list credential marker.");
        string protectedValue = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "";
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("dbo.tblRoot must contain exactly one connection-list credential marker; multiple markers were found.");
        return MRemoteNgSqlCredentialCrypto.AuthenticatesRoot(protectedValue, candidate);
    }

    private static async Task<bool> HasStoredPasswordsAsync(SqlConnection connection, SqlTransaction transaction, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        var available = columns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] credentialColumns = ["Password", "RDGatewayPassword"];
        string[] selected = credentialColumns.Where(available.Contains).ToArray();
        if (selected.Length == 0) return false;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        string condition = string.Join(" OR ", selected.Select(column => $"([{column}] IS NOT NULL AND [{column}] <> '')"));
        command.CommandText = $"SELECT CASE WHEN EXISTS (SELECT 1 FROM [dbo].[tblCons] WHERE {condition}) THEN 1 ELSE 0 END;";
        command.CommandTimeout = 8;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    private static bool Has(DataRow row, string name) => row.Table.Columns.Contains(name);
    private static string Text(DataRow row, string name) => !Has(row, name) || row[name] is DBNull ? "" : Convert.ToString(row[name], CultureInfo.InvariantCulture) ?? "";
    private static bool Bool(DataRow row, string name) => Has(row, name) && row[name] is not DBNull && Convert.ToBoolean(row[name], CultureInfo.InvariantCulture);
    private static int Int(DataRow row, string name) => !Has(row, name) || row[name] is DBNull ? 0 : Convert.ToInt32(row[name], CultureInfo.InvariantCulture);
    private static int? NullablePort(DataRow row, string name)
    {
        if (!Has(row, name) || row[name] is DBNull) return null;
        object raw = row[name];
        if (raw is string text && string.IsNullOrWhiteSpace(text)) return null;

        if (!TryConvertExactInt32(raw, out int value))
            throw new InvalidDataException($"The mRemoteNG {name} column contains an invalid or non-integral port value.");

        // mRemoteNG stores zero to mean "use the protocol/folder default". Keep
        // that sentinel distinct from malformed explicit values so a corrupt
        // port cannot silently redirect a connection to another port.
        if (value == 0) return null;
        if (value is < 1 or > 65535)
            throw new InvalidDataException($"The mRemoteNG {name} column contains a port outside the supported range 1 to 65535.");
        return value;
    }

    private static bool TryConvertExactInt32(object value, out int result)
    {
        switch (value)
        {
            case string text:
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
            case sbyte number:
                result = number;
                return true;
            case byte number:
                result = number;
                return true;
            case short number:
                result = number;
                return true;
            case ushort number:
                result = number;
                return true;
            case int number:
                result = number;
                return true;
            case uint number when number <= int.MaxValue:
                result = (int)number;
                return true;
            case long number when number is >= int.MinValue and <= int.MaxValue:
                result = (int)number;
                return true;
            case ulong number when number <= int.MaxValue:
                result = (int)number;
                return true;
            case decimal number when number is >= int.MinValue and <= int.MaxValue && decimal.Truncate(number) == number:
                result = decimal.ToInt32(number);
                return true;
            case double number when double.IsFinite(number) && number is >= int.MinValue and <= int.MaxValue && Math.Truncate(number) == number:
                result = (int)number;
                return true;
            case float number when float.IsFinite(number):
                double exactFloat = number;
                if (exactFloat < int.MinValue || exactFloat > int.MaxValue || Math.Truncate(exactFloat) != exactFloat)
                {
                    result = default;
                    return false;
                }
                result = (int)exactFloat;
                return true;
            default:
                result = default;
                return false;
        }
    }
}
