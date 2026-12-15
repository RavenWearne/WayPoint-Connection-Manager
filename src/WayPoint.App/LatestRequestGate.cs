namespace WayPoint.App;

internal readonly record struct LatestRequest(long Generation, CancellationToken CancellationToken);

/// <summary>Cancels superseded work and prevents obsolete requests from publishing their results.</summary>
internal sealed class LatestRequestGate
{
    private readonly object sync = new();
    private readonly Dictionary<long, CancellationTokenSource> pending = [];
    private long generation;

    internal LatestRequest BeginRequest()
    {
        CancellationTokenSource[] superseded;
        LatestRequest request;
        lock (sync)
        {
            long requestGeneration = ++generation;
            var cancellation = new CancellationTokenSource();
            pending.Add(requestGeneration, cancellation);
            superseded = pending.Where(item => item.Key != requestGeneration).Select(item => item.Value).ToArray();
            request = new LatestRequest(requestGeneration, cancellation.Token);
        }

        CancelAll(superseded);
        return request;
    }

    internal bool IsCurrent(long request)
    {
        lock (sync) return request == generation;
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

    internal void Complete(long request)
    {
        CancellationTokenSource? cancellation;
        lock (sync)
        {
            if (!pending.Remove(request, out cancellation)) return;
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
