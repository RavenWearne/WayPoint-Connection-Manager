namespace WayPoint.App;

internal sealed record ConnectionDuplicateCandidate(
    ConnectionNode Node,
    string Name,
    string Protocol,
    string Host,
    string FolderPath);

internal sealed record ConnectionDuplicateGroup(string Host, IReadOnlyList<ConnectionDuplicateCandidate> Records)
{
    internal int DuplicateCount => Records.Count - 1;
}

/// <summary>Finds repeated hostnames while preserving the original tree order for the kept record.</summary>
internal static class ConnectionDuplicateScanner
{
    internal static IReadOnlyList<ConnectionDuplicateCandidate> Capture(IEnumerable<ConnectionNode> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var records = new List<ConnectionDuplicateCandidate>();
        Capture(roots, "", records);
        return Array.AsReadOnly(records.ToArray());
    }

    internal static IReadOnlyList<ConnectionDuplicateGroup> FindDuplicates(
        IReadOnlyList<ConnectionDuplicateCandidate> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        var byHost = new Dictionary<string, List<ConnectionDuplicateCandidate>>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < records.Count; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var record = records[index];
            string host = record.Host.Trim();
            if (host.Length == 0) continue;
            if (!byHost.TryGetValue(host, out var matching)) byHost.Add(host, matching = []);
            matching.Add(record);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Array.AsReadOnly(byHost
            .Where(pair => pair.Value.Count > 1)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new ConnectionDuplicateGroup(pair.Key, Array.AsReadOnly(pair.Value.ToArray())))
            .ToArray());
    }

    private static void Capture(IEnumerable<ConnectionNode> nodes, string parentPath, List<ConnectionDuplicateCandidate> records)
    {
        foreach (ConnectionNode node in nodes)
        {
            if (node.IsFolder)
            {
                string path = parentPath.Length == 0 ? node.Name : $"{parentPath} / {node.Name}";
                Capture(node.Children, path, records);
            }
            else
                records.Add(new ConnectionDuplicateCandidate(node, node.Name, node.Protocol, node.Host, parentPath.Length == 0 ? "Root" : parentPath));
        }
    }
}
