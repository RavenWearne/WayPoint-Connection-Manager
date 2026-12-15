namespace WayPoint.App;

/// <summary>Keeps reconnect teardown registration ahead of notifying views that an RDP session ended.</summary>
internal static class RdpDisconnectEventOrdering
{
    public static (Exception? CompletionError, Exception? NotificationError) Invoke(Action completeTeardown, Action notifyDisconnected)
    {
        ArgumentNullException.ThrowIfNull(completeTeardown);
        ArgumentNullException.ThrowIfNull(notifyDisconnected);

        Exception? completionError = null;
        try { completeTeardown(); }
        catch (Exception ex)
        {
            completionError = ex;
            // Do not expose the session as reconnectable until its handoff is
            // known to be registered. The owner logs the failure; the user can
            // still close the stale tab and retry after recovery.
            return (completionError, null);
        }

        Exception? notificationError = null;
        try { notifyDisconnected(); }
        catch (Exception ex) { notificationError = ex; }

        return (completionError, notificationError);
    }
}
