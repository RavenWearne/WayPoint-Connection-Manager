using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

/// <summary>Ephemeral SQL Server connection inputs. Passwords must never be persisted.</summary>
public sealed record SqlServerProfile(string Server, string Database, bool UseWindowsAuthentication, string? Username = null);

public sealed record SqlColumnSchema(string Name, string DataType, short MaxLengthBytes, byte Precision, byte Scale,
    bool IsNullable, bool IsIdentity, string? DefaultDefinition, string? Collation = null, bool IsComputed = false);

public sealed record SqlIndexSchema(string Name, bool IsUnique, bool IsPrimaryKey, IReadOnlyList<string> Columns,
    bool IsDisabled = false, bool HasFilter = false, bool IsHypothetical = false);

public sealed record SqlForeignKeySchema(string Name, string ReferencedSchema, string ReferencedTable,
    IReadOnlyList<string> Columns, IReadOnlyList<string> ReferencedColumns);

public sealed record SqlTableSchema(string Schema, string Name, IReadOnlyList<string> Columns,
    IReadOnlyList<SqlColumnSchema>? ColumnDetails = null, IReadOnlyList<SqlIndexSchema>? Indexes = null,
    IReadOnlyList<SqlForeignKeySchema>? ForeignKeys = null, long? ApproximateRowCount = null);

public sealed record SqlSchemaReport(
    string ServerVersion,
    string Database,
    IReadOnlyDictionary<string, SqlTableSchema> Tables,
    string Fingerprint,
    bool LooksLikeMRemoteNg,
    long UserTableCount = 0)
{
    public string Summary => LooksLikeMRemoteNg
        ? $"Found expected mRemoteNG table metadata in {Database}. This is schema discovery only; compatibility is not certified."
        : $"The expected mRemoteNG tables were not all found in {Database}. No data was changed.";
}

public sealed record SqlConnectionTestResult(string ServerVersion, string DatabaseName);

/// <summary>Provides encrypted, certificate-validated schema discovery on the writable SQL primary. Inspection never issues writes.</summary>
public sealed class SqlSchemaInspector
{
    private static readonly string[] ExpectedTables = ["tblCons", "tblRoot", "tblUpdate"];
    private static readonly IReadOnlyDictionary<string, string[]> RequiredColumns = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["tblCons"] = ["ConstantID", "ParentID", "PositionID", "LastChange", "Name", "Type", "Hostname", "Protocol", "Port", "Username"],
        ["tblRoot"] = ["Name", "Export", "Protected", "ConfVersion"],
        ["tblUpdate"] = ["LastUpdate"]
    };

    public static string BuildConnectionString(SqlServerProfile profile, string? sessionPassword = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Server)) throw new ArgumentException("A SQL Server name is required.", nameof(profile));
        if (string.IsNullOrWhiteSpace(profile.Database)) throw new ArgumentException("A database name is required.", nameof(profile));
        if (!profile.UseWindowsAuthentication && (string.IsNullOrWhiteSpace(profile.Username) || string.IsNullOrEmpty(sessionPassword)))
            throw new ArgumentException("SQL authentication requires a username and a password for this session.", nameof(profile));

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = profile.Server.Trim(),
            InitialCatalog = profile.Database.Trim(),
            IntegratedSecurity = profile.UseWindowsAuthentication,
            Encrypt = true,
            TrustServerCertificate = false,
            ConnectTimeout = 8,
            ApplicationIntent = ApplicationIntent.ReadWrite,
            ApplicationName = "WayPoint Connection Manager",
            PersistSecurityInfo = false,
            Pooling = false
        };
        if (!profile.UseWindowsAuthentication)
        {
            builder.UserID = profile.Username!.Trim();
            builder.Password = sessionPassword!;
        }
        return builder.ConnectionString;
    }

    public async Task<SqlConnectionTestResult> TestConnectionAsync(SqlServerProfile profile, string? sessionPassword = null, CancellationToken cancellationToken = default)
    {
        var connectionString = BuildConnectionString(profile, sessionPassword);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_NAME();";
        command.CommandType = CommandType.Text;
        command.CommandTimeout = 8;
        string databaseName = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (string.IsNullOrWhiteSpace(databaseName)) throw new InvalidOperationException("The SQL connection did not return a database name.");
        return new SqlConnectionTestResult(connection.ServerVersion, databaseName);
    }

    public async Task<SqlSchemaReport> InspectAsync(SqlServerProfile profile, string? sessionPassword = null, CancellationToken cancellationToken = default)
    {
        var connectionString = BuildConnectionString(profile, sessionPassword);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await InspectAsync(connection, null, profile.Database.Trim(), cancellationToken).ConfigureAwait(false);
    }

    internal async Task<SqlSchemaReport> InspectAsync(SqlConnection connection, SqlTransaction? transaction, string databaseName, CancellationToken cancellationToken = default)
    {
        var tables = new Dictionary<string, (string Schema, string Name, List<string> Columns, List<SqlColumnSchema> Details, long ApproximateRowCount)>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT s.name, t.name, c.name, ty.name, c.max_length, c.precision, c.scale,
                       c.is_nullable, c.is_identity, dc.definition, c.collation_name, c.is_computed,
                       (SELECT COALESCE(SUM(CONVERT(bigint, p.rows)), 0)
                        FROM sys.partitions AS p
                        WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)) AS approximate_row_count
                FROM sys.tables AS t
                INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
                INNER JOIN sys.columns AS c ON c.object_id = t.object_id
                INNER JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
                LEFT JOIN sys.default_constraints AS dc ON dc.object_id = c.default_object_id
                WHERE t.name IN (@connections, @root, @updates, 'WayPointConnectionArchive', 'WayPointConnectionAudit', 'WayPointSchemaVersion', 'WayPointWorkspaceRevision')
                ORDER BY s.name, t.name, c.column_id;
                """;
            command.CommandType = CommandType.Text;
            command.CommandTimeout = 8;
            command.Parameters.Add(new SqlParameter("@connections", SqlDbType.NVarChar, 128) { Value = ExpectedTables[0] });
            command.Parameters.Add(new SqlParameter("@root", SqlDbType.NVarChar, 128) { Value = ExpectedTables[1] });
            command.Parameters.Add(new SqlParameter("@updates", SqlDbType.NVarChar, 128) { Value = ExpectedTables[2] });
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var schemaName = reader.GetString(0);
                var tableName = reader.GetString(1);
                var column = reader.GetString(2);
                var dataType = reader.GetString(3);
                var maxLength = reader.GetInt16(4);
                var precision = reader.GetByte(5);
                var scale = reader.GetByte(6);
                var isNullable = reader.GetBoolean(7);
                var isIdentity = reader.GetBoolean(8);
                var defaultDefinition = reader.IsDBNull(9) ? null : reader.GetString(9);
                var collation = reader.IsDBNull(10) ? null : reader.GetString(10);
                var isComputed = reader.GetBoolean(11);
                var approximateRowCount = reader.GetInt64(12);
                var qualifiedName = $"{schemaName}.{tableName}";
                if (!tables.TryGetValue(qualifiedName, out var table)) tables[qualifiedName] = table = (schemaName, tableName, [], [], approximateRowCount);
                table.Columns.Add(column);
                table.Details.Add(new SqlColumnSchema(column, dataType, maxLength, precision, scale, isNullable, isIdentity, defaultDefinition, collation, isComputed));
            }
        }

        var version = connection.ServerVersion;
        var schema = tables.ToDictionary(pair => pair.Key,
            pair => new SqlTableSchema(pair.Value.Schema, pair.Value.Name, pair.Value.Columns.AsReadOnly(), pair.Value.Details.AsReadOnly(), ApproximateRowCount: pair.Value.ApproximateRowCount), StringComparer.OrdinalIgnoreCase);
        await ReadIndexesAsync(connection, transaction, schema, cancellationToken).ConfigureAwait(false);
        await ReadForeignKeysAsync(connection, transaction, schema, cancellationToken).ConfigureAwait(false);
        long userTableCount;
        await using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = "SELECT COUNT_BIG(*) FROM sys.tables WHERE is_ms_shipped = 0;";
            count.CommandTimeout = 8;
            userTableCount = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }
        return CreateReport(version, databaseName, schema) with { UserTableCount = userTableCount };
    }

    private static async Task ReadIndexesAsync(SqlConnection connection, SqlTransaction? transaction, Dictionary<string, SqlTableSchema> tables, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name, t.name, i.name, i.is_unique, i.is_primary_key, c.name, i.is_disabled, i.has_filter, i.is_hypothetical
            FROM sys.indexes AS i
            INNER JOIN sys.tables AS t ON t.object_id = i.object_id
            INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            INNER JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE t.name IN (@connections, @root, @updates, 'WayPointConnectionArchive', 'WayPointConnectionAudit', 'WayPointSchemaVersion', 'WayPointWorkspaceRevision') AND i.index_id > 0 AND ic.key_ordinal > 0
            ORDER BY s.name, t.name, i.name, ic.key_ordinal;
            """;
        var groups = new Dictionary<(string Table, string Name), (bool Unique, bool PrimaryKey, bool Disabled, bool HasFilter, bool Hypothetical, List<string> Columns)>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 8;
        AddExpectedTableParameters(command);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string table = $"{reader.GetString(0)}.{reader.GetString(1)}";
            string name = reader.GetString(2);
            bool isUnique = reader.GetBoolean(3);
            bool isPrimaryKey = reader.GetBoolean(4);
            string columnName = reader.GetString(5);
            bool isDisabled = reader.GetBoolean(6);
            bool hasFilter = reader.GetBoolean(7);
            bool isHypothetical = reader.GetBoolean(8);
            var key = (table, name);
            if (!groups.TryGetValue(key, out var index)) groups[key] = index = (isUnique, isPrimaryKey, isDisabled, hasFilter, isHypothetical, []);
            index.Columns.Add(columnName);
        }
        foreach (var table in tables.ToArray())
        {
            var indexes = groups.Where(group => group.Key.Table.Equals(table.Key, StringComparison.OrdinalIgnoreCase))
                .Select(group => new SqlIndexSchema(group.Key.Name, group.Value.Unique, group.Value.PrimaryKey, group.Value.Columns.AsReadOnly(),
                    group.Value.Disabled, group.Value.HasFilter, group.Value.Hypothetical)).ToArray();
            tables[table.Key] = table.Value with { Indexes = indexes };
        }
    }

    private static async Task ReadForeignKeysAsync(SqlConnection connection, SqlTransaction? transaction, Dictionary<string, SqlTableSchema> tables, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ps.name, pt.name, fk.name, rs.name, rt.name, pc.name, rc.name
            FROM sys.foreign_keys AS fk
            INNER JOIN sys.tables AS pt ON pt.object_id = fk.parent_object_id
            INNER JOIN sys.schemas AS ps ON ps.schema_id = pt.schema_id
            INNER JOIN sys.tables AS rt ON rt.object_id = fk.referenced_object_id
            INNER JOIN sys.schemas AS rs ON rs.schema_id = rt.schema_id
            INNER JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
            INNER JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            INNER JOIN sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE pt.name IN (@connections, @root, @updates)
            ORDER BY ps.name, pt.name, fk.name, fkc.constraint_column_id;
            """;
        var groups = new Dictionary<(string Table, string Name), (string RefSchema, string RefTable, List<string> Columns, List<string> ReferencedColumns)>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 8;
        AddExpectedTableParameters(command);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string table = $"{reader.GetString(0)}.{reader.GetString(1)}";
            string name = reader.GetString(2);
            var key = (table, name);
            if (!groups.TryGetValue(key, out var foreignKey)) groups[key] = foreignKey = (reader.GetString(3), reader.GetString(4), [], []);
            foreignKey.Columns.Add(reader.GetString(5));
            foreignKey.ReferencedColumns.Add(reader.GetString(6));
        }
        foreach (var table in tables.ToArray())
        {
            var foreignKeys = groups.Where(group => group.Key.Table.Equals(table.Key, StringComparison.OrdinalIgnoreCase))
                .Select(group => new SqlForeignKeySchema(group.Key.Name, group.Value.RefSchema, group.Value.RefTable,
                    group.Value.Columns.AsReadOnly(), group.Value.ReferencedColumns.AsReadOnly())).ToArray();
            tables[table.Key] = table.Value with { ForeignKeys = foreignKeys };
        }
    }

    private static void AddExpectedTableParameters(SqlCommand command)
    {
        command.Parameters.Add(new SqlParameter("@connections", SqlDbType.NVarChar, 128) { Value = ExpectedTables[0] });
        command.Parameters.Add(new SqlParameter("@root", SqlDbType.NVarChar, 128) { Value = ExpectedTables[1] });
        command.Parameters.Add(new SqlParameter("@updates", SqlDbType.NVarChar, 128) { Value = ExpectedTables[2] });
    }

    public static SqlSchemaReport CreateReport(string serverVersion, string database, IReadOnlyDictionary<string, SqlTableSchema> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var normalized = tables.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(table => table.Value.Columns.Select((column, index) =>
            {
                var detail = table.Value.ColumnDetails?.FirstOrDefault(candidate => candidate.Name.Equals(column, StringComparison.OrdinalIgnoreCase));
                string keys = string.Join(",", table.Value.Indexes?.Where(candidate => candidate.Columns.Contains(column, StringComparer.OrdinalIgnoreCase))
                    .Select(candidate => $"{candidate.Name}:{candidate.IsUnique}:{candidate.IsPrimaryKey}:{candidate.IsDisabled}:{candidate.HasFilter}:{candidate.IsHypothetical}") ?? []);
                string foreignKeys = string.Join(",", table.Value.ForeignKeys?.Where(candidate => candidate.Columns.Contains(column, StringComparer.OrdinalIgnoreCase)).Select(candidate => $"{candidate.Name}:{candidate.ReferencedSchema}.{candidate.ReferencedTable}") ?? []);
                return $"{table.Value.Schema.ToUpperInvariant()}.{table.Value.Name.ToUpperInvariant()}|{index}|{column.ToUpperInvariant()}|{detail?.DataType.ToUpperInvariant()}|{detail?.MaxLengthBytes}|{detail?.Precision}|{detail?.Scale}|{detail?.IsNullable}|{detail?.IsIdentity}|{detail?.IsComputed}|{detail?.DefaultDefinition}|{detail?.Collation?.ToUpperInvariant()}|{keys}|{foreignKeys}";
            }));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", normalized))));
        var connectionTables = tables.Values.Where(table => table.Name.Equals("tblCons", StringComparison.OrdinalIgnoreCase)).ToArray();
        var rootTables = tables.Values.Where(table => table.Name.Equals("tblRoot", StringComparison.OrdinalIgnoreCase)).ToArray();
        var updateTables = tables.Values.Where(table => table.Name.Equals("tblUpdate", StringComparison.OrdinalIgnoreCase)).ToArray();
        var connections = connectionTables.Length == 1 ? connectionTables[0] : null;
        var root = rootTables.Length == 1 ? rootTables[0] : null;
        var updates = updateTables.Length == 1 ? updateTables[0] : null;
        bool IsDboTable(SqlTableSchema? table) => table is not null && table.Schema.Equals("dbo", StringComparison.OrdinalIgnoreCase);
        var hasRoot = IsDboTable(root) && root!.Columns.Count > 0;
        var hasUpdates = IsDboTable(updates) && updates!.Columns.Count > 0;
        var hasConnections = IsDboTable(connections) && connections!.Columns.Count > 0;
        bool HasRequired(string tableName, SqlTableSchema? table) => table is not null && RequiredColumns[tableName].All(required => table.Columns.Contains(required, StringComparer.OrdinalIgnoreCase));
        // The reader, schema manager, and mutation procedures address these
        // mRemoteNG tables using dbo-qualified names. A matching table in a
        // different schema or an ambiguous duplicate must not be reported as a
        // supported layout and then queried as dbo.
        var looksLike = hasConnections && hasRoot && hasUpdates && HasRequired("tblCons", connections) &&
            HasRequired("tblRoot", root) && HasRequired("tblUpdate", updates);
        return new(serverVersion, database, tables, fingerprint, looksLike);
    }
}
