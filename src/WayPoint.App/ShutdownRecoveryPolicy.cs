namespace WayPoint.App;

/// <summary>Determines which interactive shutdown choices are safe after an application failure.</summary>
internal static class ShutdownRecoveryPolicy
{
    internal static bool ShouldConfirmSessionDisconnect(bool fatalShutdown, int activeSessions, bool confirmationEnabled)
        => !fatalShutdown && activeSessions > 0 && confirmationEnabled;

    internal static bool CanKeepRunningAfterRdpTimeout(bool fatalShutdown)
        => !fatalShutdown;
}
