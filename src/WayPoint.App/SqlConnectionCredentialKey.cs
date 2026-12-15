namespace WayPoint.App;

/// <summary>Scopes transient SQL credentials to both their originating database and record ID.</summary>
internal readonly record struct SqlConnectionCredentialKey(string WorkspaceIdentity, Guid ConnectionId)
{
    internal static SqlConnectionCredentialKey? For(ConnectionNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.SqlWorkspaceIdentity is not { Length: > 0 } identity || node.Id == Guid.Empty) return null;
        return new(identity.ToUpperInvariant(), node.Id);
    }
}
