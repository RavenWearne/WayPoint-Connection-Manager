namespace WayPoint.App;

internal readonly record struct ExclusiveOperation(long Generation, CancellationToken CancellationToken);

/// <summary>Allows one operation at a time and cancels stale work without letting it release a replacement operation.</summary>
internal sealed class ExclusiveOperationGate
{
    private readonly object sync = new();
    private readonly Dictionary<long, CancellationTokenSource> pending = [];
    private long generation;
    private bool active;

    internal bool IsActive
    {
        get { lock (sync) return active; }
    }

    internal ExclusiveOperation? TryBegin()
    {
        CancellationTokenSource[] superseded;
        ExclusiveOperation operation;
        lock (sync)
        {
            if (active) return null;
            active = true;
            long operationGeneration = ++generation;
            var cancellation = new CancellationTokenSource();
            pending.Add(operationGeneration, cancellation);
            superseded = pending.Where(item => item.Key != operationGeneration).Select(item => item.Value).ToArray();
            operation = new ExclusiveOperation(operationGeneration, cancellation.Token);
        }

        CancelAll(superseded);
        return operation;
    }

    internal bool Complete(long operation)
    {
        CancellationTokenSource? cancellation;
        bool released;
        lock (sync)
        {
            pending.Remove(operation, out cancellation);
            released = active && operation == generation;
            if (released) active = false;
        }

        cancellation?.Dispose();
        return released;
    }

    internal bool IsCurrent(long operation)
    {
        lock (sync) return active && operation == generation;
    }

    internal void Invalidate()
    {
        CancellationTokenSource[] canceled;
        lock (sync)
        {
            generation++;
            active = false;
            canceled = pending.Values.ToArray();
        }

        CancelAll(canceled);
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
