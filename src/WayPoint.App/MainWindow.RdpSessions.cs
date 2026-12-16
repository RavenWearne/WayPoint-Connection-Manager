using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace WayPoint.App;

public partial class MainWindow
{
    private void ConnectRdp_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.Selected is not { IsFolder: false, Protocol: "RDP" } node) { WayPointMessageDialog.Show(this, "Select an RDP connection in the tree first.", "RDP session"); return; }
        ShowRdpConnection(node);
    }
    private void ShowRdpConnection(ConnectionNode node, bool openInWindow = false, string? initialGatewayPassword = null, bool allMonitors = false)
    {
        string sourceWorkspaceIdentity = viewModel.WorkspaceIdentity;
        var rdpProfile = viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions;
        bool separateGatewayPassword = (rdpProfile.GatewayUsage is RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect) &&
            rdpProfile.GatewayAuthentication == RdpGatewayAuthentication.Password && !rdpProfile.UseConnectionCredentials;
        SqlStoredCredentials? storedCredentials = GetSqlStoredCredentials(node);
        bool hasCachedCredential = sqlCredentials.TryGetRdp(node, out var cachedCredential);
        if (viewModel.IsSqlWorkspace && (hasCachedCredential || !string.IsNullOrEmpty(storedCredentials?.Password)))
        {
            int port = viewModel.GetEffectiveSettings(node.Id)?.Port ?? node.Port ?? 3389;
            string storedUsername = hasCachedCredential ? cachedCredential.Username : viewModel.GetEffectiveSettings(node.Id)?.Username ?? node.Username;
            string storedPassword = hasCachedCredential ? cachedCredential.Password : storedCredentials?.Password ?? "";
            string? storedGatewayPassword = hasCachedCredential ? cachedCredential.GatewayPassword : storedCredentials?.GatewayPassword;
            if (!string.IsNullOrEmpty(storedPassword))
            {
                sqlCredentials.CacheRdp(node, storedUsername, storedPassword, storedGatewayPassword);
                try { StartRdpSession(node, storedUsername, storedPassword, port, null, storedGatewayPassword, openInWindow, sourceWorkspaceIdentity, allMonitors); }
                catch (Exception ex)
                {
                    var partialSession = viewModel.FindActiveSessionForConnection(node.Id);
                    if (partialSession is { IsPreparingRdp: true })
                    {
                        try { CloseSession(partialSession); }
                        catch (Exception cleanupError) { DiagnosticLog.Write("RDP session registration cleanup failed", cleanupError); }
                    }
                    DiagnosticLog.Write("RDP session setup failed", ex);
                    ShowRdpStartFailure(ex);
                }
                return;
            }
        }
        var dialog = new Window { Title = "Connect to remote desktop", Owner = this, Width = 440, Height = separateGatewayPassword ? 450 : 350, MinHeight = 330, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResize };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = $"Connect to {node.Host}", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,12) });
        int? sessionPort = viewModel.GetEffectiveSettings(node.Id)?.Port ?? node.Port ?? 3389;
        var saved = ReadSavedCredential(node, sessionPort);
        var username = new TextBox { Text = saved?.Username ?? viewModel.GetEffectiveSettings(node.Id)?.Username ?? node.Username };
        var password = new PasswordBox { Password = storedCredentials?.Password ?? saved?.Password ?? "", Margin = new Thickness(0,8,0,0) };
        var gatewayPassword = new PasswordBox { Password = storedCredentials?.GatewayPassword ?? viewModel.GetTransientGatewayPassword(node.Id) ?? initialGatewayPassword ?? saved?.GatewayPassword ?? "", Margin = new Thickness(0,8,0,0), Visibility = separateGatewayPassword ? Visibility.Visible : Visibility.Collapsed };
        AutomationProperties.SetName(gatewayPassword, "RD Gateway password");
        var remember = new CheckBox { Content = "Remember securely in Windows Credential Manager", IsChecked = saved?.Password is not null, Visibility = viewModel.IsSqlWorkspace || viewModel.FindById(node.Id) is null ? Visibility.Collapsed : Visibility.Visible, Margin = new Thickness(0,10,0,0) };
        panel.Children.Add(new TextBlock { Text = "Username" }); panel.Children.Add(username); panel.Children.Add(new TextBlock { Text = "Password", Margin = new Thickness(0, 8, 0, 0) }); panel.Children.Add(password); panel.Children.Add(remember);
        if (separateGatewayPassword)
        {
            panel.Children.Add(new TextBlock { Text = $"RD Gateway password · {rdpProfile.GatewayUsername}", Margin = new Thickness(0, 8, 0, 0) });
            panel.Children.Add(gatewayPassword);
            if (!viewModel.IsSqlWorkspace && viewModel.FindById(node.Id) is not null)
                panel.Children.Add(new TextBlock { Text = "Saved separately in Windows Credential Manager when Remember is enabled.", Margin = new Thickness(0, 5, 0, 0), Foreground = (Brush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap });
        }
        var connect = new Button { Content = "Connect", IsDefault = true, MinWidth = 100, MinHeight = 34, Style = (Style)FindResource("PrimaryButton") };
        connect.Click += (_,_) =>
        {
            try
            {
                if (!viewModel.IsCurrentWorkspace(sourceWorkspaceIdentity))
                {
                    WayPointMessageDialog.Show(dialog, "The active workspace changed while this sign-in window was open. Reopen the connection from the current workspace before starting RDP.", "Workspace changed", MessageBoxButton.OK, MessageBoxImage.Information);
                    dialog.Close();
                    return;
                }
                string sessionPassword = password.Password;
                string? sessionGatewayPassword = separateGatewayPassword ? gatewayPassword.Password : null;
                if (!SaveOrForgetCredential(node, sessionPort, remember.IsChecked == true, username.Text, password.Password, separateGatewayPassword ? sessionGatewayPassword : ""))
                    WayPointMessageDialog.Show(dialog, "The remote desktop connection was started, but the credential preference could not be saved.", "Credential storage", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (!viewModel.IsSqlWorkspace && viewModel.FindById(node.Id) is not null)
                    viewModel.SetTransientGatewayPassword(node.Id, sessionGatewayPassword);
                password.Clear();
                gatewayPassword.Clear();
                if (viewModel.IsSqlWorkspace && !string.IsNullOrEmpty(sessionPassword))
                    sqlCredentials.CacheRdp(node, username.Text, sessionPassword, sessionGatewayPassword);
                StartRdpSession(node, username.Text, sessionPassword, sessionPort.Value, dialog, sessionGatewayPassword, openInWindow, sourceWorkspaceIdentity, allMonitors);
            }
            catch (Exception ex) { DiagnosticLog.Write("RDP connection failed", ex); WayPointMessageDialog.Show(dialog, ex.Message, "RDP connection failed", MessageBoxButton.OK, MessageBoxImage.Error); }
        };
        var rdpActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 10, 22, 18) };
        var cancelRdp = new Button { Content = "Cancel", MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancelRdp.Click += (_, _) => dialog.Close(); rdpActions.Children.Add(cancelRdp); rdpActions.Children.Add(connect);
        dialog.Content = CreateScrollableDialogLayout(panel, rdpActions);
        dialog.Loaded += (_, _) => username.Focus();
        ApplyDialogFrame(dialog); dialog.ShowDialog();
    }
    private void StartRdpSession(ConnectionNode node, string username, string password, int port, Window? credentialDialog, string? gatewayPassword = null, bool openInWindow = false, string? sourceWorkspaceIdentity = null, bool allMonitors = false)
    {
        sourceWorkspaceIdentity ??= viewModel.WorkspaceIdentity;
        bool waitingForPreviousTransport = RdpActiveXHost.HasPendingTeardowns(node.Id);
        var options = (viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions) with { RedirectClipboard = settings.DefaultRdpClipboard };
        if (allMonitors) options = options with { UseMultipleMonitors = true, DesktopWidth = 0, DesktopHeight = 0, SmartSizing = false };
        ConnectionSession? session = null;
        Window? sessionWindow = null;
        RdpActiveXHost? control = null;
        System.Windows.Forms.Integration.WindowsFormsHost? host = null;
        bool detachedWindowClosed = false;

        async Task StartAfterTeardownAsync()
        {
            bool IsStartRequestActive() => RdpPendingStartPolicy.IsActive(
                openInWindow,
                detachedWindowClosed,
                sessionWindow?.IsVisible == true,
                session is not null && viewModel.Sessions.Contains(session));

            try
            {
                // AxHost construction can instantiate ActiveX before Connect(), so
                // wait for the prior transport and control to finish retiring.
                long handoffStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                control = await RdpActiveXHost.CreateAfterPendingTeardownsAsync(node.Id, IsStartRequestActive);
                LogSlowRdpCloseUiPhase("reconnect handoff and control creation", handoffStarted);
                if (control is null) return;

                // Transfer ownership before any further ActiveX or host setup:
                // those calls can fail, and CloseSession must still be able to
                // retire a control that never reached the visible session view.
                if (!openInWindow) session!.LiveRdpControl = control;
                control.AssociateConnection(node.Id);
                control.SetAutoResizeEnabled(settings.AutoResizeRdp && !allMonitors);
                host = new System.Windows.Forms.Integration.WindowsFormsHost { Child = control };
                var activeControl = control;
                var activeHost = host;
                if (allMonitors && sessionWindow is not null)
                {
                    var presentation = new RdpMultiMonitorWindow(sessionWindow, activeControl.EnterNativeFullScreen);
                    activeControl.NativeFullScreenRequested += enabled =>
                    {
                        if (!detachedWindowClosed) presentation.SetFullScreen(enabled);
                    };
                    activeControl.NativeMinimizeRequested += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!detachedWindowClosed) presentation.MinimizeFromRemoteToolbar();
                    }));
                }
                activeControl.NativeFullScreenFailed += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                    WayPointMessageDialog.Show(sessionWindow ?? this, "The remote session connected, but the Windows control could not enter native fullscreen. The session remains available in this window.", "RDP fullscreen", MessageBoxButton.OK, MessageBoxImage.Warning)));
                activeControl.TransportDisconnected += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (session is not null)
                    {
                        if (viewModel.Sessions.Contains(session) && ReferenceEquals(session.LiveRdpControl, activeControl))
                        {
                            // Keep the native host alive in the parking visual until
                            // COM retirement completes; the visible tab becomes
                            // reconnectable as soon as the transport is gone.
                            session.IsRdpDisconnected = true;
                            session.NativeView = null;
                            ParkRdpHost(activeHost);
                        }
                    }
                    else if (!detachedWindowClosed && sessionWindow?.IsVisible == true)
                    {
                        // Match mRemoteNG's behavior for server initiated disconnects:
                        // close the detached view and let a new connection start cleanly.
                        sessionWindow.Close();
                    }
                }), System.Windows.Threading.DispatcherPriority.Send);
                bool connectStarted = false;
                activeControl.BeforeRetirement = () =>
                {
                    void DetachRetiredHost()
                    {
                        RdpParkingLot.Children.Remove(activeHost);
                        if (session is not null && ReferenceEquals(session.LiveRdpControl, activeControl))
                        {
                            session.LiveRdpControl = null;
                            session.NativeView = null;
                        }
                    }

                    // Dispose releases the per-connection reconnect lease only
                    // after this callback and ActiveX retirement finish. Detach
                    // the parked host before disposing its child, so a new
                    // control cannot overlap the old host or trigger re-entrant
                    // disposal through a WindowsFormsHost Disposed handler.
                    if (Dispatcher.CheckAccess()) DetachRetiredHost();
                    else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                        Dispatcher.Invoke(DetachRetiredHost, System.Windows.Threading.DispatcherPriority.Send);
                };
                RoutedEventHandler? loaded = null;
                loaded = (_, _) =>
                {
                    if (connectStarted) return;
                    connectStarted = true;
                    activeHost.Loaded -= loaded;
                    try
                    {
                        if (openInWindow ? detachedWindowClosed || sessionWindow?.IsVisible != true : session is null || !viewModel.Sessions.Contains(session)) return;
                        activeControl.ConnectTo(node.Host, username, password, port, options, gatewayPassword, nativeFullScreen: allMonitors);
                    }
                    catch (Exception ex)
                    {
                        if (IsStartRequestActive()) ShowRdpStartFailure(ex);
                        if (session is not null) CloseSession(session);
                        sessionWindow?.Close();
                    }
                    finally
                    {
                        if (session is not null) session.IsPreparingRdp = false;
                    }
                };
                activeHost.Loaded += loaded;
                if (openInWindow)
                {
                    sessionWindow!.Content = activeHost;
                }
                else
                {
                    session!.LiveRdpControl = activeControl;
                    session.NativeView = activeHost;
                }
                if (activeHost.IsLoaded && loaded is not null)
                    _ = Dispatcher.BeginInvoke(new Action(() => loaded(activeHost, new RoutedEventArgs(FrameworkElement.LoadedEvent))), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                // Closing a preparing tab/window cancels the request while it
                // waits for a prior ActiveX transport. A later teardown timeout
                // must not surface a modal error for a session the user closed.
                if (IsStartRequestActive()) ShowRdpStartFailure(ex);
                if (session is not null) CloseSession(session);
                sessionWindow?.Close();
            }
            finally
            {
                if (session is not null) session.IsPreparingRdp = false;
            }
        }

        if (openInWindow)
        {
            var placeholder = new Grid();
            var status = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            status.Children.Add(new TextBlock { Text = "Preparing remote desktop", FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            status.Children.Add(new TextBlock { Text = waitingForPreviousTransport ? "Waiting for the previous session to disconnect…" : "Starting a fresh Remote Desktop control…", Margin = new Thickness(0, 8, 0, 0), Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            status.Children.Add(new TextBlock { Text = "Close this window to cancel.", Margin = new Thickness(0, 6, 0, 0), FontSize = 11, Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            placeholder.Children.Add(status);
            var detachedWindow = CreateDetachedSessionWindow($"{node.Name} · {node.Host}", placeholder, node, sourceWorkspaceIdentity);
            sessionWindow = detachedWindow;
            if (allMonitors)
            {
                nativeMultiMonitorWindows.Add(detachedWindow);
                detachedWindow.Closed += (_, _) => nativeMultiMonitorWindows.Remove(detachedWindow);
            }
            detachedWindow.Closing += (_, _) =>
            {
                detachedWindowClosed = true;
                detachedWindow.Content = null;
                if (host is not null) ParkRdpHost(host);
                control?.DeferDisposeUntilTabCloses(node.Id);
            };
            ShowDetachedSessionWindow(detachedWindow);
        }
        else
        {
            session = viewModel.AddRdpSession(node, waitingForPreviousTransport, sourceWorkspaceIdentity);
            session.RdpCredentials = new(username, password, gatewayPassword);
        }
        credentialDialog?.Close();
        _ = StartAfterTeardownAsync();
    }

    private void ShowRdpStartFailure(Exception ex)
    {
        DiagnosticLog.Write("RDP connection failed", ex);
        string message = ex is TimeoutException
            ? "The previous Remote Desktop control is still closing. WayPoint did not start a second control. Wait for Windows to finish closing the session, then try again."
            : ex.Message.StartsWith("Windows Remote Desktop ActiveX initialization failed", StringComparison.Ordinal) || ex.Message.StartsWith("Remote Desktop failed while", StringComparison.Ordinal)
            ? ex.Message
            : $"The Remote Desktop session could not start (HRESULT 0x{ex.HResult:X8}). Check the host, profile and Windows Remote Desktop components.";
        WayPointMessageDialog.Show(this, message, "RDP connection failed", MessageBoxButton.OK, MessageBoxImage.Error);
    }

}
