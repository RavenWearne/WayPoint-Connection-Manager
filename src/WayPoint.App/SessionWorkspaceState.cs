using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WayPoint.App;

/// <summary>Owns the visible session collection and the workspace session count.</summary>
internal sealed class SessionWorkspaceState : INotifyPropertyChanged
{
    private object? selectedTab;
    private int detachedSessionCount;

    public ObservableCollection<ConnectionSession> Sessions { get; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;

    public SessionWorkspaceState() => Sessions.CollectionChanged += (_, _) =>
    {
        if (selectedTab is ConnectionSession selected && !Sessions.Contains(selected))
        {
            selectedTab = Sessions.LastOrDefault();
            Changed(nameof(SelectedTab));
        }
        Changed(nameof(SessionCount));
    };

    public object? SelectedTab
    {
        get => selectedTab;
        set
        {
            if (ReferenceEquals(selectedTab, value)) return;
            selectedTab = value;
            Changed();
        }
    }

    public string SessionCount
    {
        get
        {
            int count = Sessions.Count + detachedSessionCount;
            return $"{count} session{(count == 1 ? "" : "s")}";
        }
    }

    public ConnectionSession? FindForConnection(Guid connectionId, string workspaceIdentity) =>
        Sessions.LastOrDefault(session => session.SourceConnectionId == connectionId &&
            string.Equals(session.SourceWorkspaceIdentity, workspaceIdentity, StringComparison.OrdinalIgnoreCase));

    public ConnectionSession? FindActiveForConnection(Guid connectionId, string workspaceIdentity) =>
        Sessions.LastOrDefault(session => session.SourceConnectionId == connectionId &&
            string.Equals(session.SourceWorkspaceIdentity, workspaceIdentity, StringComparison.OrdinalIgnoreCase) &&
            (session.IsPreparingRdp || session.IsLiveRdp || session.IsLiveSsh || session.IsLiveTelnet || session.IsLiveVnc));

    public void Add(ConnectionSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Sessions.Add(session);
        SelectedTab = session;
    }

    public bool Remove(ConnectionSession session) => Sessions.Remove(session);

    public void RegisterDetached()
    {
        detachedSessionCount++;
        Changed(nameof(SessionCount));
    }

    public void UnregisterDetached()
    {
        if (detachedSessionCount > 0) detachedSessionCount--;
        Changed(nameof(SessionCount));
    }

    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
