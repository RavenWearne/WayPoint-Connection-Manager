namespace WayPoint.App;

internal readonly record struct WorkspaceSwitchAttempt(long Generation, CancellationToken CancellationToken);

/// <summary>Supersedes older workspace switches and cancels the SQL work owned by those attempts.</summary>
internal sealed class WorkspaceSwitchAttemptGate
{
    private readonly object sync = new();
    private readonly Dictionary<long, CancellationTokenSource> pending = [];
    private long generation;

    internal WorkspaceSwitchAttempt BeginAttempt()
    {
        CancellationTokenSource[] superseded;
        WorkspaceSwitchAttempt attempt;
        lock (sync)
        {
            long attemptGeneration = ++generation;
            var cancellation = new CancellationTokenSource();
            pending.Add(attemptGeneration, cancellation);
            superseded = pending.Where(item => item.Key != attemptGeneration).Select(item => item.Value).ToArray();
            attempt = new WorkspaceSwitchAttempt(attemptGeneration, cancellation.Token);
        }

        CancelAll(superseded);
        return attempt;
    }

    internal bool IsCurrent(long attempt)
    {
        lock (sync) return attempt == generation;
    }

    internal void Invalidate()
    {
        CancellationTokenSource[] canceled;
        lock (sync)
        {
            generation++;
            canceled = pending.Values.ToArray();
        }

        CancelAll(canceled);
    }

    internal void Complete(long attempt)
    {
        CancellationTokenSource? cancellation;
        lock (sync)
        {
            if (!pending.Remove(attempt, out cancellation)) return;
        }

        cancellation.Dispose();
    }

    private static void CancelAll(IEnumerable<CancellationTokenSource> sources)
    {
        foreach (var source in sources)
        {
            try { source.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
        }
    }
}
