namespace WayPoint.App;

/// <summary>Gates the final SQL tree/UI publication against the request and workspace that produced it.</summary>
internal sealed class SqlTreePublicationGate
{
    private readonly LatestRequestGate requests;
    private readonly WorkspaceGenerationGate workspaces;
    private readonly Func<string?> currentWorkspaceIdentity;

    internal SqlTreePublicationGate(
        LatestRequestGate requests,
        WorkspaceGenerationGate workspaces,
        Func<string?> currentWorkspaceIdentity)
    {
        this.requests = requests ?? throw new ArgumentNullException(nameof(requests));
        this.workspaces = workspaces ?? throw new ArgumentNullException(nameof(workspaces));
        this.currentWorkspaceIdentity = currentWorkspaceIdentity ?? throw new ArgumentNullException(nameof(currentWorkspaceIdentity));
    }

    /// <summary>Runs one synchronous publication only if request, generation, and canonical SQL identity still match.</summary>
    internal bool TryPublish(
        long requestGeneration,
        long workspaceGeneration,
        string workspaceIdentity,
        Func<bool> publish)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceIdentity);
        ArgumentNullException.ThrowIfNull(publish);
        if (!CanPublish(requestGeneration, workspaceGeneration, workspaceIdentity)) return false;
        return publish();
    }

    internal bool CanPublish(long requestGeneration, long workspaceGeneration, string workspaceIdentity)
    {
        if (string.IsNullOrWhiteSpace(workspaceIdentity) ||
            !workspaces.IsCurrent(workspaceGeneration) ||
            !requests.IsCurrent(requestGeneration)) return false;

        string? activeIdentity = currentWorkspaceIdentity();
        return activeIdentity is not null &&
            string.Equals(NormalizeIdentity(activeIdentity), NormalizeIdentity(workspaceIdentity), StringComparison.Ordinal);
    }

    private static string NormalizeIdentity(string identity) => identity.Trim().ToUpperInvariant();
}
