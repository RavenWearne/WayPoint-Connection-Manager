

using System.Windows;
using System.Windows.Controls;

namespace WayPoint.App;

public partial class MainWindow
{
    private readonly HashSet<Window> nativeMultiMonitorWindows = new();
    private bool IsDetachedSessionVisible(Window window) => window.IsVisible;

    private void OpenAcrossAllMonitors(ConnectionNode node, ConnectionSession? tab = null)
    {
        var effective = viewModel.GetEffectiveSettings(node.Id);
        var saved = ReadSavedCredential(node, effective?.Port ?? node.Port ?? 3389);
        bool hasCached = sqlCredentials.TryGetRdp(node, out var cached);
        var credentials = tab?.RdpCredentials ?? (hasCached ? cached : null);
        var stored = GetSqlStoredCredentials(node);
        string username = credentials?.Username ?? saved?.Username ?? effective?.Username ?? node.Username;
        string password = credentials?.Password ?? saved?.Password ?? stored?.Password ?? "";
        string? gatewayPassword = credentials?.GatewayPassword ?? stored?.GatewayPassword ?? viewModel.GetTransientGatewayPassword(node.Id) ?? saved?.GatewayPassword;
        if (string.IsNullOrEmpty(password))
        {
            ShowRdpConnection(node, openInWindow: true, initialGatewayPassword: gatewayPassword, allMonitors: true);
            return;
        }
        string identity = tab?.SourceWorkspaceIdentity ?? viewModel.WorkspaceIdentity;
        if (tab is not null) CloseSession(tab);
        StartRdpSession(node, username, password, effective?.Port ?? node.Port ?? 3389, null,
            gatewayPassword, openInWindow: true, sourceWorkspaceIdentity: identity, allMonitors: true);
    }

}
