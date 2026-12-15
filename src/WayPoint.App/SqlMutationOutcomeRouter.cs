namespace WayPoint.App;

internal enum SqlMutationOutcomeKind
{
    UnknownCommit,
    CommittedRefreshFailure
}

/// <summary>Describes how a late SQL write outcome must affect the active workspace.</summary>
internal sealed record SqlMutationOutcomeRoute(
    SqlMutationOutcomeKind Kind,
    string AffectedTarget,
    bool TargetIsCurrentWorkspace,
    bool NotifyUser,
    bool SuspendCurrentWorkspaceWrites,
    bool InspectBeforeRetry);

/// <summary>Pure routing policy shared by UI outcome handlers and smoke coverage.</summary>
internal static class SqlMutationOutcomeRouter
{
    internal static SqlMutationOutcomeRoute Route(
        SqlMutationOutcomeKind kind,
        long operationGeneration,
        long currentGeneration,
        bool currentWorkspaceIsSql,
        SqlServerProfile? affectedProfile)
    {
        bool targetIsCurrent = operationGeneration == currentGeneration && currentWorkspaceIsSql;
        string affectedTarget = affectedProfile is null
            ? "the previous SQL workspace"
            : $"{affectedProfile.Server} / {affectedProfile.Database}";

        return new SqlMutationOutcomeRoute(
            kind,
            affectedTarget,
            targetIsCurrent,
            NotifyUser: true,
            SuspendCurrentWorkspaceWrites: targetIsCurrent,
            InspectBeforeRetry: true);
    }
}
