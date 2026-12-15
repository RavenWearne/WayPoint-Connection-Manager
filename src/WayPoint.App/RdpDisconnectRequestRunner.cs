namespace WayPoint.App;

internal sealed record RdpDisconnectRequestResult(bool AlreadyDisconnected, Exception? Failure);

/// <summary>Runs the synchronous ActiveX disconnect request without blocking the WPF dispatcher.</summary>
internal static class RdpDisconnectRequestRunner
{
    public static Task<int> ReadConnectedStateAsync(Func<int> getConnectedState)
    {
        ArgumentNullException.ThrowIfNull(getConnectedState);
        return Task.Run(getConnectedState);
    }

    public static Task<RdpDisconnectRequestResult> RequestAsync(Action disconnect)
    {
        ArgumentNullException.ThrowIfNull(disconnect);
        return Task.Run(() =>
        {
            try
            {
                disconnect();

                // Disconnect() is only a shutdown request. The caller retains its
                // per-connection handoff until the disconnected event/state is observed.
                return new RdpDisconnectRequestResult(false, null);
            }
            catch (Exception ex)
            {
                return new RdpDisconnectRequestResult(false, ex);
            }
        });
    }
}
