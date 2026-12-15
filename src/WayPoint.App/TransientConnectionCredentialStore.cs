namespace WayPoint.App;

/// <summary>Holds non-persistent credentials entered during the current workspace session.</summary>
internal sealed class TransientConnectionCredentialStore
{
    private readonly Dictionary<Key, Entry> entries = [];

    internal string? GetGatewayPassword(string workspaceIdentity, Guid connectionId) =>
        entries.TryGetValue(Key.For(workspaceIdentity, connectionId), out var entry) ? entry.GatewayPassword : null;

    internal void SetGatewayPassword(string workspaceIdentity, Guid connectionId, string? password)
    {
        Key key = Key.For(workspaceIdentity, connectionId);
        entries.TryGetValue(key, out var entry);
        if (string.IsNullOrEmpty(password))
        {
            if (entry is null) return;
            entry = entry with { GatewayPassword = null };
        }
        else
            entry = new Entry(password);

        if (entry.GatewayPassword is null) entries.Remove(key);
        else entries[key] = entry;
    }

    internal void Remove(string workspaceIdentity, Guid connectionId) => entries.Remove(Key.For(workspaceIdentity, connectionId));
    internal void Clear() => entries.Clear();

    private readonly record struct Key(string WorkspaceIdentity, Guid ConnectionId)
    {
        internal static Key For(string workspaceIdentity, Guid connectionId)
        {
            if (string.IsNullOrWhiteSpace(workspaceIdentity)) throw new ArgumentException("A workspace identity is required.", nameof(workspaceIdentity));
            if (connectionId == Guid.Empty) throw new ArgumentException("A connection identifier is required.", nameof(connectionId));
            return new(workspaceIdentity.Trim().ToUpperInvariant(), connectionId);
        }
    }

    private sealed record Entry(string? GatewayPassword);
}
