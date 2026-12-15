namespace WayPoint.App;

/// <summary>Serializes same-connection control creation until the prior native transport is confirmed disconnected.</summary>
internal sealed class RdpTeardownCoordinator
{
    private static readonly TimeSpan ReconnectWaitLimit = TimeSpan.FromSeconds(15);
    private readonly object sync = new();
    private readonly Dictionary<Guid, HashSet<TaskCompletionSource>> pending = [];

    public bool HasPending(Guid connectionId)
    {
        lock (sync) return pending.TryGetValue(connectionId, out var leases) && leases.Count != 0;
    }

    public bool HasAnyPending()
    {
        lock (sync) return pending.Count != 0;
    }

    public TeardownLease Register(Guid connectionId)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            if (!pending.TryGetValue(connectionId, out var leases)) pending[connectionId] = leases = [];
            leases.Add(completion);
        }
        return new TeardownLease(this, connectionId, completion);
    }

    public async Task WaitForPendingAsync(Guid connectionId, TimeSpan? timeout = null)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        TimeSpan limit = timeout ?? Timeout.InfiniteTimeSpan;
        while (true)
        {
            Task[] snapshot;
            lock (sync) snapshot = pending.TryGetValue(connectionId, out var leases) ? leases.Select(item => item.Task).ToArray() : [];
            if (snapshot.Length == 0) return;
            if (limit == Timeout.InfiniteTimeSpan)
            {
                await Task.WhenAll(snapshot);
                continue;
            }
            TimeSpan remaining = limit - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("The previous Remote Desktop control has not finished closing.");
            try { await Task.WhenAll(snapshot).WaitAsync(remaining); }
            catch (TimeoutException ex) { throw new TimeoutException("The previous Remote Desktop control has not finished closing.", ex); }
        }
    }

    public async Task WaitForAllPendingAsync()
    {
        while (true)
        {
            Task[] snapshot;
            lock (sync) snapshot = pending.Values.SelectMany(leases => leases).Select(lease => lease.Task).ToArray();
            if (snapshot.Length == 0) return;
            await Task.WhenAll(snapshot);
        }
    }

    public async Task<T?> CreateAfterPendingAsync<T>(Guid connectionId, Func<bool> shouldCreate, Func<T> factory, TimeSpan? timeout = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(shouldCreate);
        ArgumentNullException.ThrowIfNull(factory);
        await WaitForPendingAsync(connectionId, timeout ?? ReconnectWaitLimit);
        return shouldCreate() ? factory() : null;
    }

    private void Complete(Guid connectionId, TaskCompletionSource completion)
    {
        lock (sync)
        {
            if (!pending.TryGetValue(connectionId, out var leases) || !leases.Remove(completion)) return;
            if (leases.Count == 0) pending.Remove(connectionId);
            completion.TrySetResult();
        }
    }

    internal sealed class TeardownLease : IDisposable
    {
        private RdpTeardownCoordinator? owner;
        private readonly Guid connectionId;
        private readonly TaskCompletionSource completion;

        internal TeardownLease(RdpTeardownCoordinator owner, Guid connectionId, TaskCompletionSource completion)
        {
            this.owner = owner;
            this.connectionId = connectionId;
            this.completion = completion;
        }

        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Complete(connectionId, completion);
    }
}
