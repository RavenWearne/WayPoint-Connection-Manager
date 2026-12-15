namespace WayPoint.App;

/// <summary>Defines when a disconnected RDP control can be retired safely.</summary>
internal static class RdpRetirementReadiness
{
    public static bool CanRetire(bool transportDisconnected, bool disconnectRequestInProgress, bool disconnectPollInProgress)
        => transportDisconnected && !disconnectRequestInProgress && !disconnectPollInProgress;
}
