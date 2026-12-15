namespace WayPoint.App;

/// <summary>One immutable set of credentials for the currently connected SQL workspace.</summary>
internal sealed record SqlWorkspaceContext(SqlServerProfile Profile, string? SessionPassword, string? RootPassword);

/// <summary>Atomically publishes SQL workspace context and rejects stale credential updates.</summary>
internal sealed class SqlWorkspaceContextStore
{
    private SqlWorkspaceContext? current;

    internal SqlWorkspaceContext? Current => Volatile.Read(ref current);

    internal void Publish(SqlWorkspaceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Volatile.Write(ref current, context);
    }

    internal void Clear() => Interlocked.Exchange(ref current, null);

    internal bool TryUpdateRootPassword(SqlWorkspaceContext expected, string rootPassword)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPassword);
        var updated = expected with { RootPassword = rootPassword };
        return ReferenceEquals(Interlocked.CompareExchange(ref current, updated, expected), expected);
    }

    /// <summary>Updates the key after a committed rotation, tolerating same-workspace credential verification races.</summary>
    internal bool TryUpdateRootPassword(SqlServerProfile profile, string? sessionPassword, string rootPassword)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPassword);
        while (true)
        {
            var snapshot = Current;
            if (snapshot is null || snapshot.Profile != profile ||
                !string.Equals(snapshot.SessionPassword, sessionPassword, StringComparison.Ordinal)) return false;
            var updated = snapshot with { RootPassword = rootPassword };
            if (ReferenceEquals(Interlocked.CompareExchange(ref current, updated, snapshot), snapshot)) return true;
        }
    }
}
