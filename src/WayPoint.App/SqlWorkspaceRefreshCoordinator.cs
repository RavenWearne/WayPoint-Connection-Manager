using System.IO;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

/// <summary>Coordinates manual and background SQL tree refresh without owning WPF presentation state.</summary>
internal sealed class SqlWorkspaceRefreshCoordinator
{
    private readonly ExclusiveOperationGate operations;
    private readonly WorkspaceGenerationGate workspaceGeneration;
    private readonly Func<SqlWorkspaceContext, CancellationToken, Task<string?>> readRevision;
    private readonly SemaphoreSlim refreshSerialization = new(1, 1);
    private int pendingCommittedRefreshes;

    internal SqlWorkspaceRefreshCoordinator(
        ExclusiveOperationGate operations,
        WorkspaceGenerationGate workspaceGeneration,
        Func<SqlWorkspaceContext, CancellationToken, Task<string?>>? readRevision = null)
    {
        this.operations = operations ?? throw new ArgumentNullException(nameof(operations));
        this.workspaceGeneration = workspaceGeneration ?? throw new ArgumentNullException(nameof(workspaceGeneration));
        this.readRevision = readRevision ?? ((workspace, cancellationToken) =>
            new SqlConnectionReader().ReadRevisionAsync(workspace.Profile, workspace.SessionPassword, cancellationToken));
    }

    internal async Task<bool> RefreshManuallyAsync(
        Func<Task<bool>> reloadWorkspace,
        Func<bool> isWorkspaceActive,
        Action<Exception, bool> handleFailure)
    {
        ArgumentNullException.ThrowIfNull(reloadWorkspace);
        ArgumentNullException.ThrowIfNull(isWorkspaceActive);
        ArgumentNullException.ThrowIfNull(handleFailure);

        ExclusiveOperation? refreshOperation = operations.TryBegin();
        if (refreshOperation is null) return false;
        if (!TryEnterReadRefresh())
        {
            operations.Complete(refreshOperation.Value.Generation);
            return false;
        }

        long generation = workspaceGeneration.Current;
        try
        {
            bool refreshed = await reloadWorkspace();
            return refreshed && IsCurrent(refreshOperation.Value.Generation, generation) && isWorkspaceActive();
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            if (!IsCurrent(refreshOperation.Value.Generation, generation) || !isWorkspaceActive()) return false;
            bool unexpected = ex is not (SqlException or IOException or InvalidOperationException or InvalidDataException or TimeoutException or ArgumentException);
            handleFailure(ex, unexpected);
            return false;
        }
        finally
        {
            refreshSerialization.Release();
            operations.Complete(refreshOperation.Value.Generation);
        }
    }

    internal async Task PollAsync(
        SqlWorkspaceContext workspace,
        bool priorRefreshFailed,
        string? previousRevision,
        Func<bool, Task> reloadWorkspace,
        Action<Exception, bool> handleFailure)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(reloadWorkspace);
        ArgumentNullException.ThrowIfNull(handleFailure);

        ExclusiveOperation? refreshOperation = operations.TryBegin();
        if (refreshOperation is null) return;
        if (!TryEnterReadRefresh())
        {
            operations.Complete(refreshOperation.Value.Generation);
            return;
        }

        long generation = workspaceGeneration.Current;
        try
        {
            string? revision = await readRevision(workspace, refreshOperation.Value.CancellationToken);
            if (!IsCurrent(refreshOperation.Value.Generation, generation)) return;

            if (SqlConnectionReader.ShouldReloadTree(priorRefreshFailed, previousRevision, revision))
                await reloadWorkspace(priorRefreshFailed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsCurrent(refreshOperation.Value.Generation, generation)) return;
            bool unexpected = ex is not (SqlException or IOException or InvalidOperationException or InvalidDataException or TimeoutException or ArgumentException);
            handleFailure(ex, unexpected);
        }
        finally
        {
            refreshSerialization.Release();
            operations.Complete(refreshOperation.Value.Generation);
        }
    }

    /// <summary>
    /// Serializes the reload after a committed write against polling and manual refreshes.
    /// Read refreshes skip while a write refresh is queued or active so they cannot cancel
    /// its latest-request publication and report a committed write as an apparent failure.
    /// </summary>
    internal async Task<bool> RefreshAfterCommittedWriteAsync(long expectedWorkspaceGeneration, Func<Task<bool>> reloadWorkspace)
    {
        ArgumentNullException.ThrowIfNull(reloadWorkspace);
        Interlocked.Increment(ref pendingCommittedRefreshes);
        try
        {
            await refreshSerialization.WaitAsync();
            try
            {
                if (!workspaceGeneration.IsCurrent(expectedWorkspaceGeneration)) return false;
                bool refreshed = await reloadWorkspace();
                return refreshed && workspaceGeneration.IsCurrent(expectedWorkspaceGeneration);
            }
            finally
            {
                refreshSerialization.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref pendingCommittedRefreshes);
        }
    }

    private bool TryEnterReadRefresh()
    {
        if (Volatile.Read(ref pendingCommittedRefreshes) != 0 || !refreshSerialization.Wait(0)) return false;
        if (Volatile.Read(ref pendingCommittedRefreshes) == 0) return true;
        refreshSerialization.Release();
        return false;
    }

    private bool IsCurrent(long operationGeneration, long workspaceGenerationSnapshot)
        => operations.IsCurrent(operationGeneration) && workspaceGeneration.IsCurrent(workspaceGenerationSnapshot);
}
