namespace WayPoint.App;

internal sealed record SqlCachedRdpCredential(string Username, string Password, string? GatewayPassword);

/// <summary>Owns decrypted database credentials and session-only RDP credentials for one SQL workspace.</summary>
internal sealed class SqlWorkspaceCredentialStore
{
    private readonly Dictionary<SqlConnectionCredentialKey, SqlStoredCredentials> stored = [];
    private readonly Dictionary<SqlConnectionCredentialKey, SqlCachedRdpCredential> rdpSessions = [];
    private string? workspaceIdentity;

    internal IReadOnlyList<Guid> CachedRdpConnectionIds => rdpSessions.Keys.Select(key => key.ConnectionId).Distinct().ToArray();

    internal SqlStoredCredentials? GetStored(ConnectionNode node)
    {
        var key = SqlConnectionCredentialKey.For(node);
        return key.HasValue && string.Equals(key.Value.WorkspaceIdentity, workspaceIdentity, StringComparison.OrdinalIgnoreCase) &&
            stored.TryGetValue(key.Value, out var credentials) ? credentials : null;
    }

    internal bool TryGetRdp(ConnectionNode node, out SqlCachedRdpCredential credentials)
    {
        var key = SqlConnectionCredentialKey.For(node);
        if (key.HasValue && string.Equals(key.Value.WorkspaceIdentity, workspaceIdentity, StringComparison.OrdinalIgnoreCase) &&
            rdpSessions.TryGetValue(key.Value, out credentials!)) return true;
        credentials = null!;
        return false;
    }

    internal void CacheRdp(ConnectionNode node, string username, string password, string? gatewayPassword)
    {
        ArgumentNullException.ThrowIfNull(node);
        var key = SqlConnectionCredentialKey.For(node);
        if (!key.HasValue || !string.Equals(key.Value.WorkspaceIdentity, workspaceIdentity, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The connection does not belong to the active SQL credential workspace.");
        rdpSessions[key.Value] = new(username, password, gatewayPassword);
    }

    internal bool RemoveRdp(ConnectionNode node)
    {
        var key = SqlConnectionCredentialKey.For(node);
        return key.HasValue && rdpSessions.Remove(key.Value);
    }

    internal void ReplaceSnapshot(string identity, IReadOnlyDictionary<Guid, SqlStoredCredentials> credentials)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        ArgumentNullException.ThrowIfNull(credentials);
        string normalizedIdentity = identity.Trim().ToUpperInvariant();
        if (!string.Equals(workspaceIdentity, normalizedIdentity, StringComparison.OrdinalIgnoreCase))
        {
            rdpSessions.Clear();
            workspaceIdentity = normalizedIdentity;
        }
        stored.Clear();
        foreach (var pair in credentials)
            stored[new(normalizedIdentity, pair.Key)] = pair.Value;
    }

    internal void Clear()
    {
        stored.Clear();
        rdpSessions.Clear();
        workspaceIdentity = null;
    }
}
