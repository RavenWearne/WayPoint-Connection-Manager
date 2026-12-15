using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace WayPoint.App;

public partial class MainWindow
{
    private readonly Dictionary<Window, Process> externalRdpClients = new();
    private bool IsDetachedSessionVisible(Window window) => window.IsVisible || externalRdpClients.ContainsKey(window);

    private void OpenAcrossAllMonitors(ConnectionNode node, ConnectionSession? tab = null)
    {
        Process? launchedClient = null;
        string? launchedProfilePath = null;
        Window? sessionWindow = null;
        bool launchRegistered = false;
        bool allowFailedLaunchWindowClose = false;
        try
        {
            var effective = viewModel.GetEffectiveSettings(node.Id);
            var options = (viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions) with { RedirectClipboard = settings.DefaultRdpClipboard };
            var saved = ReadSavedCredential(node, effective?.Port ?? node.Port ?? 3389);
            bool hasCached = sqlCredentials.TryGetRdp(node, out var cached);
            var storedCredentials = GetSqlStoredCredentials(node);
            string username = hasCached ? cached.Username : saved?.Username ?? effective?.Username ?? node.Username;
            string password = hasCached ? cached.Password : saved?.Password ?? storedCredentials?.Password ?? "";
            string? gatewayPassword = hasCached ? cached.GatewayPassword : storedCredentials?.GatewayPassword ?? viewModel.GetTransientGatewayPassword(node.Id) ?? saved?.GatewayPassword;
            var profile = MultiMonitorRdpProfile.Build(node.Host, effective?.Port ?? node.Port ?? 3389, username, password, gatewayPassword, options);
            (launchedClient, launchedProfilePath) = MultiMonitorRdpProfile.Launch(profile);
            var client = launchedClient;
            var path = launchedProfilePath;
            string sourceWorkspaceIdentity = tab?.SourceWorkspaceIdentity ?? viewModel.WorkspaceIdentity;
            var lifetime = sessionWindow = CreateDetachedSessionWindow(node.Name + " — All monitors", new Grid(), node, sourceWorkspaceIdentity);
            externalRdpClients.Add(lifetime, client);
            lifetime.Closing += (_, e) =>
            {
                if (client.HasExited || allowFailedLaunchWindowClose) return;
                // MSTSC owns its sign-out prompt. Keep counting the session if the user cancels it.
                e.Cancel = !shutdownInProgress;
                try { client.CloseMainWindow(); }
                catch (InvalidOperationException) { /* The client exited during close. */ }
            };
            lifetime.Closed += (_, _) =>
            {
                externalRdpClients.Remove(lifetime);
                MultiMonitorRdpProfile.Delete(path);
            };
            _ = ObserveExternalRdpExitAsync(client, lifetime, path);
            launchRegistered = true;
            if (tab is not null) CloseSession(tab);
        }
        catch (Exception ex)
        {
            if (!launchRegistered && launchedClient is not null && launchedProfilePath is not null)
            {
                allowFailedLaunchWindowClose = true;
                if (sessionWindow is not null)
                {
                    externalRdpClients.Remove(sessionWindow);
                    try { sessionWindow.Close(); }
                    catch (Exception closeError) { DiagnosticLog.Write("Failed multi-monitor session window could not be closed", closeError); }
                }
                _ = RetireUntrackedExternalRdpAsync(launchedClient, launchedProfilePath);
            }
            ShowRdpStartFailure(ex);
        }
    }

    private async Task RetireUntrackedExternalRdpAsync(Process client, string profilePath)
    {
        try
        {
            bool exited = await MultiMonitorRdpProfile.RetireUntrackedProcessAsync(client, profilePath,
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
            if (!exited) DiagnosticLog.Write("Unregistered multi-monitor RDP process did not exit after termination was requested", new TimeoutException());
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Unregistered multi-monitor RDP cleanup failed", ex);
        }
    }

    private async Task ObserveExternalRdpExitAsync(Process client, Window lifetime, string path)
    {
        try { await client.WaitForExitAsync(); }
        finally
        {
            if (externalRdpClients.ContainsKey(lifetime)) lifetime.Close();
            MultiMonitorRdpProfile.Delete(path);
            client.Dispose();
        }
    }

    private static void ActivateExternalRdp(Process client)
    {
        client.Refresh();
        if (client.HasExited || client.MainWindowHandle == IntPtr.Zero) return;
        var handle = client.MainWindowHandle;
        if (IsIconic(handle)) ShowWindowAsync(handle, 9);
        SetForegroundWindow(handle);
    }

    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr handle, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
}
