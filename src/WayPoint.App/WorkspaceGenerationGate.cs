namespace WayPoint.App;

/// <summary>Identifies the active SQL workspace and rejects continuations from an older workspace.</summary>
internal sealed class WorkspaceGenerationGate
{
    private long generation;

    internal long Current => Volatile.Read(ref generation);

    internal long Advance() => Interlocked.Increment(ref generation);

    internal bool IsCurrent(long expectedGeneration) => expectedGeneration == Current;

    /// <summary>Runs a continuation only while its captured workspace is still active.</summary>
    internal async Task<bool> TryRunAsync(long expectedGeneration, Func<Task> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        if (!IsCurrent(expectedGeneration)) return false;
        await continuation();
        return IsCurrent(expectedGeneration);
    }
}
