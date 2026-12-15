namespace WayPoint.App;

/// <summary>Tracks the order-independent completion of an RDP close request and its disconnect event.</summary>
internal sealed class RdpDisconnectLifecycle
{
    private bool closeRequested;
    private bool closeRequestCompleted;
    private bool disconnected;

    public bool IsDisconnected => disconnected;

    /// <summary>Connected is 0 when disconnected, 1 when connected, and 2 while connecting.</summary>
    public static bool IsAlreadyDisconnected(int connectedState) => connectedState == 0;

    public bool TryBeginClose()
    {
        // A server initiated disconnect is already a completed close. The tab
        // may still be dismissed while its ActiveX control is retiring, but it
        // must not start a second native shutdown request.
        if (closeRequested || disconnected) return false;
        closeRequested = true;
        return true;
    }

    /// <summary>Call after RequestClose returns or throws. A failed request can still finish via OnDisconnected.</summary>
    public bool CompleteCloseRequest(bool controlCanCloseImmediately)
    {
        if (!closeRequested) return false;
        closeRequestCompleted = true;
        return controlCanCloseImmediately || disconnected;
    }

    /// <summary>Returns true when the close request has completed and the control reports disconnection.</summary>
    public bool NotifyDisconnected()
    {
        disconnected = true;
        // Remote/server disconnects also require control retirement even when
        // WayPoint did not initiate the close.
        return !closeRequested || closeRequestCompleted;
    }
}
