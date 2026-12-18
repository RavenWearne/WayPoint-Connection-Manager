using System.Text.Json;

namespace WayPoint.App;

/// <summary>A single record from the WayPoint hosted-connection JSON import format.</summary>
internal sealed record WayPointImportRecord(
    string Name,
    string Host,
    string Username,
    string? Password,
    string? TemplateName,
    string? FolderPath,
    int? Port,
    string? Protocol);

internal sealed record WayPointImportPreviewRecord(int RowNumber, WayPointImportRecord? Record, string? Issue);

/// <summary>Resolved import data passed directly to the SQL transaction writer.</summary>
internal sealed record SqlConnectionImportItem(ConnectionNode Node, IReadOnlyList<string> FolderPath, string? Password);

internal sealed record SqlConnectionImportResult(int ImportedCount, int SkippedDuplicateCount, int CreatedFolderCount);

/// <summary>Validates the flat JSON file format used to bulk-import hosted connections.</summary>
internal static class WayPointConnectionImportFile
{
    internal const int MaximumRecords = 10_000;
    private const long MaximumFileBytes = 16 * 1024 * 1024;
    private const int MaximumPasswordLength = 16_384;

    internal static IReadOnlyList<WayPointImportRecord> Load(string path)
    {
        var preview = LoadForPreview(path);
        var firstInvalid = preview.FirstOrDefault(row => row.Issue is not null);
        if (firstInvalid is not null)
            throw new InvalidDataException(firstInvalid.Issue);
        return Array.AsReadOnly(preview.Select(row => row.Record!).ToArray());
    }

    /// <summary>Loads independent rows so a preview can report row errors without hiding valid records.</summary>
    internal static IReadOnlyList<WayPointImportPreviewRecord> LoadForPreview(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The selected import file could not be found.", path);
        if (info.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("The import file is empty or exceeds the 16 MB safety limit.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 16 });
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The import file must contain a JSON array of connection records.");
        if (document.RootElement.GetArrayLength() is 0 or > MaximumRecords)
            throw new InvalidDataException($"The import file must contain between 1 and {MaximumRecords:N0} connection records.");

        var rows = new List<WayPointImportPreviewRecord>(document.RootElement.GetArrayLength());
        int row = 0;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            row++;
            try { rows.Add(new WayPointImportPreviewRecord(row, ParseRecord(element, row), null)); }
            catch (InvalidDataException ex) { rows.Add(new WayPointImportPreviewRecord(row, null, ex.Message)); }
        }
        return Array.AsReadOnly(rows.ToArray());
    }

    private static WayPointImportRecord ParseRecord(JsonElement element, int row)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Import record {row} must be a JSON object.");

        var properties = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            string key = NormalizePropertyName(property.Name);
            if (!properties.TryAdd(key, property.Value))
                throw new InvalidDataException($"Import record {row} contains repeated fields that map to the same value.");
        }

        string name = ReadOptionalString(properties, row, "connectionname", "name") ?? "";
        string host = ReadOptionalString(properties, row, "hostname", "host") ?? "";
        string username = ReadOptionalString(properties, row, "hostingadminuser", "username", "user") ?? "";
        string? password = ReadOptionalString(properties, row, "hostingadminpassword", "password");
        string? template = ReadOptionalString(properties, row, "waypointconnectiontemplate", "connectiontemplate", "templatename");
        string? directory = ReadOptionalString(properties, row, "waypointtreedirectory", "treedirectory", "folderpath", "directory");
        string? protocol = ReadOptionalString(properties, row, "protocol");
        int? port = ReadOptionalPort(properties, row);

        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 256)
            throw new InvalidDataException($"Import record {row} must have a connection name of 1–256 characters.");
        if (host.Length > 2048 || username.Length > 256 || (password?.Length ?? 0) > MaximumPasswordLength)
            throw new InvalidDataException($"Import record {row} exceeds a supported field length.");
        if (port is < 1 or > 65535)
            throw new InvalidDataException($"Import record {row} has a port outside the range 1–65535.");
        if (protocol is not null && !new[] { "RDP", "SSH", "HTTP", "HTTPS", "VNC", "TELNET" }.Contains(protocol.Trim(), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"Import record {row} has an unsupported protocol.");

        return new WayPointImportRecord(name.Trim(), host.Trim(), username.Trim(), password,
            string.IsNullOrWhiteSpace(template) ? null : template.Trim(), directory, port,
            string.IsNullOrWhiteSpace(protocol) ? null : protocol.Trim());
    }

    internal static IReadOnlyList<string> ParseFolderPath(string? value, int row)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<string>();
        string path = value.Trim();
        if (path.Length > 2048 || path.StartsWith('/') || path.StartsWith('\\') || Path.IsPathRooted(path))
            throw new InvalidDataException($"Import record {row} has an invalid folder path. Use a relative path such as Operations/West.");

        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length > SqlConnectionReader.MaximumHierarchyDepth || segments.Any(segment =>
                segment.Length is 0 or > 256 || segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                segment.Contains(':') || segment.Any(char.IsControl)))
            throw new InvalidDataException($"Import record {row} has an invalid folder name or exceeds the supported folder depth.");
        return Array.AsReadOnly(segments);
    }

    private static string NormalizePropertyName(string propertyName) => new(propertyName.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string? ReadOptionalString(IReadOnlyDictionary<string, JsonElement> properties, int row, params string[] names)
    {
        if (!TryGet(properties, names, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Import record {row} has a field with the wrong value type.");
        return value.GetString() ?? "";
    }

    private static int? ReadOptionalPort(IReadOnlyDictionary<string, JsonElement> properties, int row)
    {
        if (!TryGet(properties, ["port"], out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int numeric)) return numeric;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out numeric)) return numeric;
        throw new InvalidDataException($"Import record {row} has an invalid port.");
    }

    private static bool TryGet(IReadOnlyDictionary<string, JsonElement> properties, IReadOnlyList<string> aliases, out JsonElement value)
    {
        foreach (string alias in aliases)
            if (properties.TryGetValue(alias, out value)) return true;
        value = default;
        return false;
    }
}

internal readonly record struct SqlImportIdentity(string Name, string Protocol, string Host, int Port, string Username, string Domain)
{
    internal static SqlImportIdentity From(ConnectionNode node)
    {
        string protocol = node.Protocol.Trim().Equals("SSH2", StringComparison.OrdinalIgnoreCase)
            ? "SSH"
            : LocalConnectionRepository.NormalizeProtocol(node.Protocol);
        int port = node.Port ?? (protocol.ToUpperInvariant() switch
        {
            "RDP" => 3389, "SSH" => 22, "VNC" => 5900, "HTTP" => 80, "HTTPS" => 443, "TELNET" => 23, _ => 0
        });
        return new SqlImportIdentity(node.Name.Trim(), protocol, node.Host.Trim(), port, node.Username.Trim(),
            protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase) ? node.RdpOptions.Domain.Trim() : "");
    }
}

internal sealed class SqlImportIdentityComparer : IEqualityComparer<SqlImportIdentity>
{
    internal static SqlImportIdentityComparer Instance { get; } = new();

    public bool Equals(SqlImportIdentity left, SqlImportIdentity right) =>
        left.Port == right.Port &&
        left.Name.Equals(right.Name, StringComparison.OrdinalIgnoreCase) &&
        left.Protocol.Equals(right.Protocol, StringComparison.OrdinalIgnoreCase) &&
        left.Host.Equals(right.Host, StringComparison.OrdinalIgnoreCase) &&
        left.Username.Equals(right.Username, left.Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
        left.Domain.Equals(right.Domain, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode(SqlImportIdentity value) => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(value.Name), StringComparer.OrdinalIgnoreCase.GetHashCode(value.Protocol),
        StringComparer.OrdinalIgnoreCase.GetHashCode(value.Host), value.Port,
        value.Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase)
            ? StringComparer.Ordinal.GetHashCode(value.Username)
            : StringComparer.OrdinalIgnoreCase.GetHashCode(value.Username),
        StringComparer.OrdinalIgnoreCase.GetHashCode(value.Domain));
}
