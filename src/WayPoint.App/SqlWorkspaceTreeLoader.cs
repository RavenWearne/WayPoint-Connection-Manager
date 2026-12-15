namespace WayPoint.App;

internal sealed record SqlWorkspaceTreeLoadResult(
    SqlConnectionTreeReadResult Tree,
    string? RootPassword,
    bool RememberedRootPasswordRejected);

/// <summary>Resolves a remembered mRemoteNG root key and loads one SQL tree without WPF or vault dependencies.</summary>
internal sealed class SqlWorkspaceTreeLoader
{
    private readonly Func<SqlServerProfile, string?, CancellationToken, string?, Task<SqlConnectionTreeReadResult>> loadTree;

    internal SqlWorkspaceTreeLoader(
        Func<SqlServerProfile, string?, CancellationToken, string?, Task<SqlConnectionTreeReadResult>>? loadTree = null)
    {
        this.loadTree = loadTree ?? ((profile, sessionPassword, cancellationToken, rootPassword) =>
            new SqlConnectionReader().LoadAsync(profile, sessionPassword, cancellationToken, rootPassword));
    }

    internal async Task<SqlWorkspaceTreeLoadResult> LoadAsync(
        SqlServerProfile profile,
        string? sessionPassword,
        string? rememberedRootPassword,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tree = await loadTree(profile, sessionPassword, cancellationToken, rememberedRootPassword).ConfigureAwait(false);
        bool rejectedRememberedPassword = rememberedRootPassword is not null && !tree.SuppliedRootPasswordAuthenticated;
        string? acceptedRootPassword = rejectedRememberedPassword ? null : rememberedRootPassword;
        if (acceptedRootPassword is null && tree.CredentialsUnlocked)
            acceptedRootPassword = MRemoteNgSqlCredentialCrypto.DefaultRootKey;
        return new(tree, acceptedRootPassword, rejectedRememberedPassword);
    }

    internal Task<SqlConnectionTreeReadResult> LoadWithRootPasswordAsync(
        SqlServerProfile profile,
        string? sessionPassword,
        string rootPassword,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPassword);
        cancellationToken.ThrowIfCancellationRequested();
        return loadTree(profile, sessionPassword, cancellationToken, rootPassword);
    }
}
