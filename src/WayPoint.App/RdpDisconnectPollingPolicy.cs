namespace WayPoint.App;

/// <summary>Chooses the fallback cadence for confirming native RDP disconnects.</summary>
internal static class RdpDisconnectPollingPolicy
{
    public const int PollIntervalMilliseconds = 200;
    public const int EventFallbackDelayMilliseconds = 1200;

    public static int InitialDelayMilliseconds(bool disconnectEventsAvailable) =>
        disconnectEventsAvailable ? EventFallbackDelayMilliseconds : 0;
}
