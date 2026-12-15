namespace WayPoint.App;

internal static class RdpPendingStartPolicy
{
    internal static bool IsActive(bool openInWindow, bool windowClosed, bool windowVisible, bool tabPresent)
        => openInWindow ? !windowClosed && windowVisible : tabPresent;
}
