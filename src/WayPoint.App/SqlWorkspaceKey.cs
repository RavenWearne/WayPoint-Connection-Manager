namespace WayPoint.App;

/// <summary>Canonical identity shared by SQL tree nodes, UI workspace state, and targeted writers.</summary>
internal static class SqlWorkspaceKey
{
    internal static string For(SqlServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Server);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Database);
        string server = profile.Server.Trim().ToUpperInvariant();
        string database = profile.Database.Trim().ToUpperInvariant();
        return $"{server}|{database}";
    }
}
