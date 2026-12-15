namespace WayPoint.App;

/// <summary>Runs detached-session cleanup steps once and continues after an individual failure.</summary>
internal sealed class DetachedSessionResourceCleanup : IDisposable
{
    private readonly Action[] cleanupSteps;
    private readonly Action<Exception> reportFailure;
    private int disposed;

    internal DetachedSessionResourceCleanup(Action<Exception> reportFailure, params Action[] cleanupSteps)
    {
        this.reportFailure = reportFailure ?? throw new ArgumentNullException(nameof(reportFailure));
        ArgumentNullException.ThrowIfNull(cleanupSteps);
        if (cleanupSteps.Any(step => step is null))
            throw new ArgumentException("Cleanup steps cannot contain null actions.", nameof(cleanupSteps));
        this.cleanupSteps = [.. cleanupSteps];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        foreach (Action step in cleanupSteps)
        {
            try { step(); }
            catch (Exception exception)
            {
                try { reportFailure(exception); }
                catch { }
            }
        }
    }
}
