namespace WayPoint.App;

/// <summary>The write operations used by the UI-independent SQL workspace coordinator.</summary>
internal interface ISqlWorkspaceMutationWriter
{
    Task CreateWithCredentialsAsync(ConnectionNode node, ConnectionNode? parent, string actor,
        SqlCredentialWriteInput credentialInput, CancellationToken cancellationToken);
    Task UpdateAsync(ConnectionNode node, string actor, CancellationToken cancellationToken);
    Task MoveAsync(ConnectionNode node, ConnectionNode? destination, int position, string actor, CancellationToken cancellationToken);
    Task<bool> SortAlphanumericallyAsync(IReadOnlyList<ConnectionNode> roots, string actor, CancellationToken cancellationToken);
    Task<SqlConnectionImportResult> ImportConnectionsAsync(IReadOnlyList<SqlConnectionImportItem> items, ConnectionNode? destination, CancellationToken cancellationToken);
    Task<Guid> DeleteSubtreeAsync(ConnectionNode selected, string actor, CancellationToken cancellationToken);
    Task<Guid> DeleteConnectionsAsync(IReadOnlyList<ConnectionNode> connections, string actor, CancellationToken cancellationToken);
    Task<int> RestoreAsync(SqlArchiveBatch archiveBatch, string actor, CancellationToken cancellationToken);
}

internal sealed record SqlWorkspaceMutationResult<TResult>(TResult Value, bool WorkspaceCurrent, bool RefreshSucceeded);

/// <summary>A SQL write completed, but its post-write workspace refresh failed.</summary>
internal sealed class SqlWorkspaceMutationRefreshException(Exception innerException, object? committedValue = null)
    : Exception("The SQL mutation completed, but the workspace refresh failed.", innerException)
{
    internal object? CommittedValue { get; } = committedValue;
}

/// <summary>Runs a targeted SQL mutation against one captured workspace and conditionally publishes its refreshed tree.</summary>
internal sealed class SqlWorkspaceMutationCoordinator
{
    private readonly SqlWorkspaceContextStore workspaceContexts;
    private readonly WorkspaceGenerationGate workspaceGeneration;
    private readonly Func<SqlWorkspaceContext, ISqlWorkspaceMutationWriter> createWriter;
    private readonly Func<Guid?, Guid?, long, Task<bool>> refreshAfterWrite;

    internal SqlWorkspaceMutationCoordinator(
        SqlWorkspaceContextStore workspaceContexts,
        WorkspaceGenerationGate workspaceGeneration,
        Func<SqlWorkspaceContext, ISqlWorkspaceMutationWriter> createWriter,
        Func<Guid?, Guid?, long, Task<bool>> refreshAfterWrite)
    {
        this.workspaceContexts = workspaceContexts ?? throw new ArgumentNullException(nameof(workspaceContexts));
        this.workspaceGeneration = workspaceGeneration ?? throw new ArgumentNullException(nameof(workspaceGeneration));
        this.createWriter = createWriter ?? throw new ArgumentNullException(nameof(createWriter));
        this.refreshAfterWrite = refreshAfterWrite ?? throw new ArgumentNullException(nameof(refreshAfterWrite));
    }

    internal Task<SqlWorkspaceMutationResult<bool>> ExecuteAsync(
        long expectedGeneration,
        Func<ISqlWorkspaceMutationWriter, CancellationToken, Task> write,
        Guid? selectId = null,
        Guid? expandFolderId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        return ExecuteAsync<bool>(expectedGeneration, async (writer, token) =>
        {
            await write(writer, token);
            return true;
        }, selectId, expandFolderId, cancellationToken);
    }

    internal async Task<SqlWorkspaceMutationResult<TResult>> ExecuteAsync<TResult>(
        long expectedGeneration,
        Func<ISqlWorkspaceMutationWriter, CancellationToken, Task<TResult>> write,
        Guid? selectId = null,
        Guid? expandFolderId = null,
        CancellationToken cancellationToken = default,
        Func<TResult, long, Task<bool>>? refreshOverride = null)
    {
        ArgumentNullException.ThrowIfNull(write);
        cancellationToken.ThrowIfCancellationRequested();
        if (!workspaceGeneration.IsCurrent(expectedGeneration))
            throw new OperationCanceledException("The SQL workspace changed before this write could start.", cancellationToken);

        var context = workspaceContexts.Current
            ?? throw new InvalidOperationException("The SQL workspace is no longer connected.");
        var writer = createWriter(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (!workspaceGeneration.IsCurrent(expectedGeneration))
            throw new OperationCanceledException("The SQL workspace changed before this write could start.", cancellationToken);

        TResult value = await write(writer, cancellationToken);
        if (!workspaceGeneration.IsCurrent(expectedGeneration))
            return new(value, WorkspaceCurrent: false, RefreshSucceeded: false);

        bool refreshed = false;
        bool continuationCurrent;
        try
        {
            continuationCurrent = await workspaceGeneration.TryRunAsync(expectedGeneration, async () =>
            {
                refreshed = refreshOverride is null
                    ? await refreshAfterWrite(selectId, expandFolderId, expectedGeneration)
                    : await refreshOverride(value, expectedGeneration);
            });
        }
        catch (Exception error)
        {
            // The writer completed successfully above. Keep post-commit refresh
            // failures distinct so operation UIs do not invite a duplicate retry.
            throw new SqlWorkspaceMutationRefreshException(error, value);
        }

        bool workspaceCurrent = continuationCurrent && workspaceGeneration.IsCurrent(expectedGeneration);
        return new(value, workspaceCurrent, refreshed && workspaceCurrent);
    }
}

internal sealed class SqlWorkspaceMutationWriterAdapter(SqlConnectionWriter writer) : ISqlWorkspaceMutationWriter
{
    public Task CreateWithCredentialsAsync(ConnectionNode node, ConnectionNode? parent, string actor,
        SqlCredentialWriteInput credentialInput, CancellationToken cancellationToken) =>
        writer.CreateWithCredentialsAsync(node, parent, actor, credentialInput, cancellationToken);

    public Task UpdateAsync(ConnectionNode node, string actor, CancellationToken cancellationToken) =>
        writer.UpdateAsync(node, actor, cancellationToken);

    public Task MoveAsync(ConnectionNode node, ConnectionNode? destination, int position, string actor, CancellationToken cancellationToken) =>
        writer.MoveAsync(node, destination, position, actor, cancellationToken);

    public Task<bool> SortAlphanumericallyAsync(IReadOnlyList<ConnectionNode> roots, string actor, CancellationToken cancellationToken) =>
        writer.SortAlphanumericallyAsync(roots, actor, cancellationToken);

    public Task<SqlConnectionImportResult> ImportConnectionsAsync(IReadOnlyList<SqlConnectionImportItem> items, ConnectionNode? destination, CancellationToken cancellationToken) =>
        writer.ImportConnectionsAsync(items, destination, cancellationToken);

    public Task<Guid> DeleteSubtreeAsync(ConnectionNode selected, string actor, CancellationToken cancellationToken) =>
        writer.DeleteSubtreeAsync(selected, actor, cancellationToken);

    public Task<Guid> DeleteConnectionsAsync(IReadOnlyList<ConnectionNode> connections, string actor, CancellationToken cancellationToken) =>
        writer.DeleteConnectionsAsync(connections, actor, cancellationToken);

    public Task<int> RestoreAsync(SqlArchiveBatch archiveBatch, string actor, CancellationToken cancellationToken) =>
        writer.RestoreAsync(archiveBatch, actor, cancellationToken);
}
