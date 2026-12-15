using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace WayPoint.App;

/// <summary>Owns detached-window membership and workspace-qualified lookup independently of MainWindow.</summary>
internal sealed class DetachedSessionWindowRegistry(Action registered, Action unregistered)
{
    private readonly HashSet<Window> windows = [];
    private readonly Dictionary<(string WorkspaceIdentity, Guid ConnectionId), HashSet<Window>> byConnection = [];
    private readonly Dictionary<Window, Action> cleanup = [];

    public Window[] Snapshot() => windows.ToArray();

    public Window[] Find(string workspaceIdentity, Guid connectionId)
        => byConnection.TryGetValue((workspaceIdentity, connectionId), out var matches)
            ? matches.ToArray()
            : [];

    public void Track(Window window, Guid connectionId, string workspaceIdentity)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceIdentity);
        if (!windows.Add(window)) throw new InvalidOperationException("The detached session window is already tracked.");

        var key = (workspaceIdentity, connectionId);
        if (!byConnection.TryGetValue(key, out var connectionWindows))
            byConnection[key] = connectionWindows = [];
        connectionWindows.Add(window);
        window.Tag = workspaceIdentity;

        bool isTracked = true;
        void Untrack()
        {
            if (!isTracked) return;
            isTracked = false;
            windows.Remove(window);
            if (byConnection.TryGetValue(key, out var openWindows))
            {
                openWindows.Remove(window);
                if (openWindows.Count == 0) byConnection.Remove(key);
            }
            cleanup.Remove(window);
            unregistered();
        }

        cleanup[window] = Untrack;
        window.Closed += (_, _) => Untrack();
        try { registered(); }
        catch
        {
            Untrack();
            throw;
        }
    }

    public void Untrack(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (cleanup.TryGetValue(window, out var remove)) remove();
    }
}
