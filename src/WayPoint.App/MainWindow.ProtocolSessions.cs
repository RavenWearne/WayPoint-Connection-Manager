using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RemoteViewing.WPF;

namespace WayPoint.App;

public partial class MainWindow
{
    private void ConnectSsh_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.Selected is not { IsFolder: false, Protocol: "SSH" } node) { WayPointMessageDialog.Show(this, "Select an SSH connection in the tree first.", "SSH session"); return; }
        ShowSshConnection(node);
    }
    private void ShowSshConnection(ConnectionNode node, bool openInWindow = false)
    {
        string sourceWorkspaceIdentity = viewModel.WorkspaceIdentity;
        var dialog = new Window { Title = "Secure SSH connection", Owner = this, Width = 450, Height = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResize };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = $"Connect to {node.Host}", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,12) });
        int? effectivePort = viewModel.GetEffectiveSettings(node.Id)?.Port ?? node.Port ?? 22;
        var saved = ReadSavedCredential(node, effectivePort);
        var user = new TextBox { Text = saved?.Username ?? viewModel.GetEffectiveSettings(node.Id)?.Username ?? node.Username, ToolTip = "SSH username" };
        var password = new PasswordBox { Password = GetSqlStoredCredentials(node)?.Password ?? saved?.Password ?? "", Margin = new Thickness(0,8,0,0) };
        var port = new TextBox { Text = effectivePort.ToString(), Margin = new Thickness(0,8,0,0) };
        var remember = new CheckBox { Content = "Remember securely in Windows Credential Manager", IsChecked = saved?.Password is not null, Visibility = viewModel.IsSqlWorkspace || viewModel.FindById(node.Id) is null ? Visibility.Collapsed : Visibility.Visible, Margin = new Thickness(0,8,0,0) };
        panel.Children.Add(new TextBlock { Text = "Username" }); panel.Children.Add(user); panel.Children.Add(new TextBlock { Text = "Password", Margin = new Thickness(0, 8, 0, 0) }); panel.Children.Add(password); panel.Children.Add(new TextBlock { Text = "Port", Margin = new Thickness(0, 8, 0, 0) }); panel.Children.Add(port); panel.Children.Add(remember);
        var hostKeyInfo = new TextBlock
        {
            Text = "On first use, WayPoint asks you to trust the server's SHA-256 host key and saves it in this Windows user's OpenSSH known_hosts file. Changed keys are rejected.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0)
        };
        hostKeyInfo.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(hostKeyInfo);
        CancellationTokenSource? connectCancellation = null;
        SshSession? pendingSession = null;
        bool isConnecting = false;
        bool cancelRequested = false;
        var sshActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 10, 22, 18) };
        var cancelSsh = new Button { Content = "Cancel", MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancelSsh.Click += (_, _) =>
        {
            if (isConnecting && connectCancellation is not null)
            {
                cancelRequested = true;
                cancelSsh.Content = "Cancelling…";
                cancelSsh.IsEnabled = false;
                connectCancellation.Cancel();
            }
            dialog.Close();
        };
        var connect = new Button { Content = "Connect", IsDefault = true, MinWidth = 100, MinHeight = 34, Style = (Style)FindResource("PrimaryButton") };
        connect.Click += async (_,_) =>
        {
            if (!int.TryParse(port.Text, out int portNumber) || portNumber is < 1 or > 65535) { WayPointMessageDialog.Show(dialog,"Enter a valid port.","SSH connection"); return; }
            connect.IsEnabled = false;
            cancelSsh.Content = "Cancel connection";
            isConnecting = true;
            var attemptCancellation = connectCancellation = new CancellationTokenSource();
            try
            {
                string sessionPassword = password.Password;
                SshSession session = pendingSession = await SshSession.ConnectPasswordAsync(
                    node.Host, portNumber, user.Text, sessionPassword, node.HostKeyFingerprint,
                    viewModel.GetEffectiveSshOptions(node.Id) ?? node.SshOptions,
                    attemptCancellation.Token,
                    keyFingerprint => ConfirmSshHostKey(dialog, node.Host, portNumber, keyFingerprint, attemptCancellation.Token));
                password.Clear();
                bool workspaceChanged = !viewModel.IsCurrentWorkspace(sourceWorkspaceIdentity);
                if (!workspaceChanged && !SaveOrForgetCredential(node, portNumber, remember.IsChecked == true, user.Text, sessionPassword))
                    WayPointMessageDialog.Show(dialog, "The SSH session connected, but the credential preference could not be saved.", "Credential storage", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (openInWindow)
                {
                    var terminalSession = new SshVirtualTerminalSession(session, Dispatcher);
                    var terminal = new VirtualTerminal.TerminalControl
                    {
                        Session = terminalSession,
                        AllowDirectInput = true,
                        ScrollbackLines = 5000,
                        FontFamily = new FontFamily("Cascadia Mono, Cascadia Code, Consolas"),
                        FontSize = 14
                    };
                    terminal.SetResourceReference(VirtualTerminal.TerminalControl.ScreenBackgroundProperty, "TerminalBackgroundColor");
                    terminal.SetResourceReference(VirtualTerminal.TerminalControl.ScreenForegroundProperty, "TerminalForegroundColor");
                    terminal.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "BackgroundBrush");
                    AutomationProperties.SetName(terminal, "SSH terminal");
                    terminal.InputBindings.Add(new KeyBinding(VirtualTerminal.TerminalControl.CopyCommand,
                        new KeyGesture(Key.C, ModifierKeys.Control | ModifierKeys.Shift)));
                    terminal.InputBindings.Add(new KeyBinding(VirtualTerminal.TerminalControl.PasteCommand,
                        new KeyGesture(Key.V, ModifierKeys.Control | ModifierKeys.Shift)));
                    var detachedLayout = new Grid();
                    detachedLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    detachedLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    var detachedBanner = new Border
                    {
                        Padding = new Thickness(14, 7, 14, 7),
                        BorderThickness = new Thickness(0, 0, 0, 1),
                        Visibility = Visibility.Collapsed
                    };
                    detachedBanner.SetResourceReference(BackgroundProperty, "PanelBrush");
                    detachedBanner.SetResourceReference(BorderBrushProperty, "BorderBrush");
                    var detachedStatus = new TextBlock { Text = "SSH connection closed · reconnect to start a new session", FontSize = 12 };
                    detachedStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    detachedBanner.Child = detachedStatus;
                    Grid.SetRow(detachedBanner, 0);
                    Grid.SetRow(terminal, 1);
                    detachedLayout.Children.Add(detachedBanner);
                    detachedLayout.Children.Add(terminal);
                    var terminalPump = new TerminalOutputPump(terminalSession.FeedOutput, Dispatcher);
                    Action<string> outputHandler = terminalPump.Append;
                    Action disconnectedHandler = () => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        terminalSession.MarkDisconnected();
                        terminal.AllowDirectInput = false;
                        detachedBanner.Visibility = Visibility.Visible;
                    }));
                    var detachedCleanup = new DetachedSessionResourceCleanup(
                        exception => DiagnosticLog.Write("Detached SSH session cleanup failed", exception),
                        () => session.OutputReceived -= outputHandler,
                        () => session.Disconnected -= disconnectedHandler,
                        terminalPump.Dispose,
                        terminalSession.Dispose,
                        session.Dispose);
                    try
                    {
                        session.Disconnected += disconnectedHandler;
                        session.OutputReceived += outputHandler;
                        if (!session.IsConnected)
                        {
                            terminalSession.MarkDisconnected();
                            terminal.AllowDirectInput = false;
                            detachedBanner.Visibility = Visibility.Visible;
                        }
                        var window = CreateDetachedSessionWindow($"{node.Name} · {node.Host}", detachedLayout, node, sourceWorkspaceIdentity);
                        window.Closed += (_, _) => detachedCleanup.Dispose();
                        ShowDetachedSessionWindow(window);
                    }
                    catch
                    {
                        detachedCleanup.Dispose();
                        pendingSession = null;
                        throw;
                    }
                    pendingSession = null;
                }
                else { viewModel.AddSshSession(node, session, sourceWorkspaceIdentity); pendingSession = null; }
                if (workspaceChanged)
                    WayPointMessageDialog.Show(dialog, "The connection completed after the workspace changed. The session remains tied to its original workspace, and credential changes were skipped.", "Workspace changed", MessageBoxButton.OK, MessageBoxImage.Information);
                isConnecting = false;
                connect.IsEnabled = true;
                cancelSsh.IsEnabled = true;
                dialog.Close();
            }
            catch (Exception) when (attemptCancellation.IsCancellationRequested)
            {
                isConnecting = false;
                connect.IsEnabled = true;
                cancelSsh.IsEnabled = true;
                password.Clear();
                if (dialog.IsVisible) dialog.Close();
            }
            catch (Exception ex)
            {
                isConnecting = false;
                if (ex is SshHostKeyVerificationException { UserDeclined: true })
                {
                    connect.IsEnabled = true;
                    cancelSsh.Content = "Cancel";
                    cancelSsh.IsEnabled = true;
                    password.Clear();
                    return;
                }

                string diagnosticReference = DiagnosticLog.Write("SSH connection failed", ex);
                connect.IsEnabled = true;
                cancelSsh.Content = "Cancel";
                cancelSsh.IsEnabled = true;
                if (ex is SshHostKeyVerificationException hostKeyError)
                    WayPointMessageDialog.Show(dialog, hostKeyError.Message, "SSH host key verification", MessageBoxButton.OK, MessageBoxImage.Error);
                else
                {
                    string failureMessage = diagnosticReference.Length == 0
                        ? "The SSH connection could not be established. Check network access and the credentials."
                        : $"The SSH connection could not be established. Check network access and the credentials. A redacted diagnostic entry was saved locally (reference {diagnosticReference}).";
                    WayPointMessageDialog.Show(dialog, failureMessage, "SSH connection failed", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                pendingSession?.Dispose();
                pendingSession = null;
                attemptCancellation.Dispose();
                if (ReferenceEquals(connectCancellation, attemptCancellation)) connectCancellation = null;
            }
        };
        sshActions.Children.Add(cancelSsh); sshActions.Children.Add(connect);
        dialog.Closing += (_, e) => { if (isConnecting && !cancelRequested) e.Cancel = true; };
        dialog.Content = CreateScrollableDialogLayout(panel, sshActions);
        dialog.Loaded += (_, _) => user.Focus();
        ApplyDialogFrame(dialog); dialog.ShowDialog();
    }

    private bool ConfirmSshHostKey(Window owner, string host, int port, string fingerprint, CancellationToken cancellationToken)
    {
        bool Prompt()
        {
            if (cancellationToken.IsCancellationRequested || !owner.IsVisible) return false;
            string endpoint = port == 22 ? host : $"{host}:{port}";
            string knownHostsPath = OpenSshKnownHosts.ForCurrentUser().FilePath;
            string message = $"The authenticity of this SSH host is not yet established.\n\nHost: {endpoint}\nSHA-256 fingerprint: {fingerprint}\n\nTrust this host key and save it to {knownHostsPath}? Verify the fingerprint through a trusted channel if you are unsure.";
            return WayPointMessageDialog.Show(owner, message, "Trust SSH host key", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        }

        try { return owner.Dispatcher.CheckAccess() ? Prompt() : owner.Dispatcher.Invoke(Prompt, DispatcherPriority.Send); }
        catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException)
        {
            DiagnosticLog.Write("SSH host-key prompt could not be displayed", ex);
            return false;
        }
    }

    private void TerminalOutput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox output || !output.IsLoaded) return;
        _ = output.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (output.IsLoaded) output.ScrollToEnd();
        }));
    }

    private void TerminalGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Grid grid) return;
        var output = grid.Children.OfType<TextBox>().FirstOrDefault(textBox => Grid.GetRow(textBox) == 1);
        var input = grid.Children.OfType<TextBox>().FirstOrDefault(textBox => Grid.GetRow(textBox) == 2);
        if (output is not null && input is not null) HandleTerminalClipboardShortcut(e, output, input);
    }

    private static void HandleTerminalClipboardShortcut(KeyEventArgs e, TextBox output, TextBox input)
    {
        if (Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift)) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        var focused = Keyboard.FocusedElement as TextBox;
        if (key == Key.C)
        {
            if (focused is not null && (ReferenceEquals(focused, output) || ReferenceEquals(focused, input)) && focused.SelectionLength > 0)
            {
                try { Clipboard.SetText(focused.SelectedText, TextDataFormat.UnicodeText); }
                catch (Exception ex) { DiagnosticLog.Write("SSH terminal copy failed", ex); }
            }
            e.Handled = true;
            return;
        }

        if (key != Key.V) return;
        try
        {
            if (!Clipboard.ContainsText(TextDataFormat.UnicodeText)) { e.Handled = true; return; }
            string pasted = Clipboard.GetText(TextDataFormat.UnicodeText).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
            int start = input.SelectionStart;
            int length = input.SelectionLength;
            input.Text = input.Text.Remove(start, length).Insert(start, pasted);
            input.CaretIndex = start + pasted.Length;
            input.Focus();
        }
        catch (Exception ex) { DiagnosticLog.Write("SSH terminal paste failed", ex); }
        e.Handled = true;
    }

    private void ShowVncConnection(ConnectionNode node, bool openInWindow = false)
    {
        string sourceWorkspaceIdentity = viewModel.WorkspaceIdentity;
        int defaultPort = viewModel.GetEffectiveSettings(node.Id)?.Port ?? node.Port ?? 5900;
        var saved = ReadSavedCredential(node, defaultPort);
        string initialPassword = GetSqlStoredCredentials(node)?.Password ?? saved?.Password ?? "";
        var dialog = new Window
        {
            Title = "Connect to VNC",
            Owner = this,
            Width = 540,
            Height = 440,
            MinWidth = 480,
            MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize
        };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = $"Connect to {node.Name}", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        var warning = new Border { Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 12), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7) };
        warning.SetResourceReference(BackgroundProperty, "AccentSoftBrush");
        warning.SetResourceReference(BorderBrushProperty, "AccentBrush");
        warning.Child = new TextBlock
        {
            Text = "VNC does not encrypt screen, input, or clipboard traffic. Classic VNC passwords are limited to eight characters and do not encrypt the session. Connect only across a trusted network or VPN.",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.Medium
        };
        panel.Children.Add(warning);
        var host = NameControl(new TextBox { Text = node.Host }, "Host");
        var port = NameControl(new TextBox { Text = defaultPort.ToString() }, "Port");
        var password = NameControl(new PasswordBox { Password = initialPassword, MaxLength = 8 }, "VNC password (up to eight characters)");
        var remember = new CheckBox
        {
            Content = "Remember securely in Windows Credential Manager",
            IsChecked = saved?.Password is not null,
            Visibility = viewModel.IsSqlWorkspace || viewModel.FindById(node.Id) is null ? Visibility.Collapsed : Visibility.Visible,
            Margin = new Thickness(0, 8, 0, 0)
        };
        var acknowledge = NameControl(new CheckBox { Content = "I understand this VNC connection is unencrypted" }, "Unencrypted VNC acknowledgement");
        panel.Children.Add(new TextBlock { Text = "Host" }); panel.Children.Add(host);
        panel.Children.Add(new TextBlock { Text = "Port", Margin = new Thickness(0, 8, 0, 0) }); panel.Children.Add(port);
        panel.Children.Add(new TextBlock { Text = "VNC password (optional)", Margin = new Thickness(0, 8, 0, 0) }); panel.Children.Add(password);
        panel.Children.Add(remember);
        panel.Children.Add(acknowledge);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        result.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(result);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 10, 22, 18) };
        CancellationTokenSource? attemptCancellation = null;
        bool isConnecting = false, cancelRequested = false;
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) =>
        {
            cancelRequested = true;
            attemptCancellation?.Cancel();
            dialog.Close();
        };
        var connect = new Button { Content = "Connect", IsDefault = true, MinWidth = 100, MinHeight = 34, Style = (Style)FindResource("PrimaryButton"), IsEnabled = false };
        acknowledge.Checked += (_, _) => connect.IsEnabled = true;
        acknowledge.Unchecked += (_, _) => connect.IsEnabled = false;
        connect.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(host.Text) || !int.TryParse(port.Text, out int portNumber) || portNumber is < 1 or > 65535)
            {
                WayPointMessageDialog.Show(dialog, "Enter a VNC host and a port from 1 to 65535.", "VNC connection", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            isConnecting = true;
            connect.IsEnabled = false;
            cancel.Content = "Cancel connection";
            result.Text = "Connecting to VNC…";
            var cancellation = attemptCancellation = new CancellationTokenSource();
            var vncControl = new VncControl
            {
                AllowInput = true,
                AllowClipboardSharingFromServer = false,
                AllowClipboardSharingToServer = false,
                SizeMode = VncControlSizeMode.Zoom
            };
            var vncSession = new VncSession(vncControl.Client);
            string sessionPassword = password.Password;
            try
            {
                await vncSession.ConnectAsync(host.Text.Trim(), portNumber, sessionPassword, cancellation.Token);
                password.Clear();
                bool workspaceChanged = !viewModel.IsCurrentWorkspace(sourceWorkspaceIdentity);
                if (!workspaceChanged && !SaveOrForgetCredential(node, portNumber, remember.IsChecked == true, "", sessionPassword))
                    WayPointMessageDialog.Show(dialog, "The VNC session connected, but Credential Manager could not save the password preference.", "Credential storage", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (openInWindow)
                {
                    var window = CreateDetachedSessionWindow($"{node.Name} · {node.Host}", vncControl, node, sourceWorkspaceIdentity);
                    window.Closed += (_, _) => vncSession.Dispose();
                    ShowDetachedSessionWindow(window);
                }
                else viewModel.AddVncSession(node, vncSession, vncControl, sourceWorkspaceIdentity);
                if (workspaceChanged)
                    WayPointMessageDialog.Show(dialog, "The connection completed after the workspace changed. The session remains tied to its original workspace, and credential changes were skipped.", "Workspace changed", MessageBoxButton.OK, MessageBoxImage.Information);
                isConnecting = false;
                dialog.Close();
            }
            catch (Exception) when (cancellation.IsCancellationRequested)
            {
                vncSession.Dispose();
                isConnecting = false;
                password.Clear();
                if (dialog.IsVisible) dialog.Close();
            }
            catch (Exception ex)
            {
                vncSession.Dispose();
                isConnecting = false;
                password.Clear();
                cancel.Content = "Cancel";
                cancel.IsEnabled = true;
                connect.IsEnabled = acknowledge.IsChecked == true;
                DiagnosticLog.Write("VNC connection failed", ex);
                result.Text = "VNC connection failed. Check the host, port, password, and remote server configuration.";
            }
            finally
            {
                cancellation.Dispose();
                if (ReferenceEquals(attemptCancellation, cancellation)) attemptCancellation = null;
            }
        };
        actions.Children.Add(cancel); actions.Children.Add(connect);
        dialog.Closing += (_, _) =>
        {
            if (isConnecting && !cancelRequested)
            {
                cancelRequested = true;
                attemptCancellation?.Cancel();
            }
        };
        dialog.Content = CreateScrollableDialogLayout(panel, actions);
        dialog.Loaded += (_, _) => host.Focus();
        ApplyDialogFrame(dialog); dialog.ShowDialog();
    }

    private void ShowTelnetConnection(ConnectionNode node, bool openInWindow = false)
    {
        string sourceWorkspaceIdentity = viewModel.WorkspaceIdentity;
        int defaultPort = viewModel.GetEffectiveSettings(node.Id)?.Port ?? node.Port ?? 23;
        var dialog = new Window
        {
            Title = "Unencrypted Telnet connection",
            Owner = this,
            Width = 500,
            Height = 370,
            MinWidth = 460,
            MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize
        };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = $"Connect to {node.Name}", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        var warning = new Border { Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 12), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7) };
        warning.SetResourceReference(BackgroundProperty, "AccentSoftBrush");
        warning.SetResourceReference(BorderBrushProperty, "AccentBrush");
        warning.Child = new TextBlock
        {
            Text = "Telnet does not encrypt traffic. Usernames, passwords, commands and server responses are sent in plaintext.",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.Medium
        };
        panel.Children.Add(warning);
        var host = NameControl(new TextBox { Text = node.Host }, "Host");
        var port = NameControl(new TextBox { Text = defaultPort.ToString() }, "Port");
        var acknowledge = NameControl(new CheckBox { Content = "I understand this connection is unencrypted" }, "Unencrypted connection acknowledgement");
        panel.Children.Add(new TextBlock { Text = "Host" }); panel.Children.Add(host);
        panel.Children.Add(new TextBlock { Text = "Port", Margin = new Thickness(0, 10, 0, 0) }); panel.Children.Add(port);
        panel.Children.Add(acknowledge);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = (Brush)FindResource("MutedBrush") };
        panel.Children.Add(result);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 10, 22, 18) };
        CancellationTokenSource? attemptCancellation = null;
        bool isConnecting = false, cancelRequested = false;
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) =>
        {
            if (isConnecting && attemptCancellation is not null)
            {
                cancelRequested = true;
                attemptCancellation.Cancel();
                cancel.Content = "Cancelling…";
                cancel.IsEnabled = false;
            }
            dialog.Close();
        };
        var connect = new Button { Content = "Connect", IsDefault = true, MinWidth = 100, MinHeight = 34, Style = (Style)FindResource("PrimaryButton"), IsEnabled = false };
        acknowledge.Checked += (_, _) => connect.IsEnabled = true;
        acknowledge.Unchecked += (_, _) => connect.IsEnabled = false;
        connect.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(host.Text) || !int.TryParse(port.Text, out int portNumber) || portNumber is < 1 or > 65535)
            {
                result.Text = "Enter a valid host and port.";
                return;
            }
            connect.IsEnabled = false;
            cancel.Content = "Cancel connection";
            isConnecting = true;
            var cts = attemptCancellation = new CancellationTokenSource();
            try
            {
                result.Text = "Opening the Telnet connection…";
                var telnet = await TelnetSession.ConnectAsync(host.Text.Trim(), portNumber, cts.Token);
                if (cts.IsCancellationRequested || !dialog.IsVisible)
                {
                    telnet.Dispose();
                    return;
                }
                if (openInWindow) ShowDetachedTelnetSession(node, host.Text.Trim(), portNumber, telnet, sourceWorkspaceIdentity);
                else viewModel.AddTelnetSession(node, telnet, host.Text.Trim(), portNumber, sourceWorkspaceIdentity);
                isConnecting = false;
                dialog.Close();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                isConnecting = false;
                if (dialog.IsVisible) dialog.Close();
            }
            catch (Exception ex)
            {
                isConnecting = false;
                DiagnosticLog.Write("Telnet connection failed", ex);
                result.Text = "Could not open the Telnet connection. Check the host, port and network access.";
                connect.IsEnabled = acknowledge.IsChecked == true;
                cancel.Content = "Cancel";
                cancel.IsEnabled = true;
            }
            finally
            {
                cts.Dispose();
                if (ReferenceEquals(attemptCancellation, cts)) attemptCancellation = null;
            }
        };
        actions.Children.Add(cancel); actions.Children.Add(connect);
        dialog.Closing += (_, _) =>
        {
            if (isConnecting && !cancelRequested)
            {
                cancelRequested = true;
                attemptCancellation?.Cancel();
            }
        };
        dialog.Content = CreateScrollableDialogLayout(panel, actions);
        dialog.Loaded += (_, _) => host.Focus();
        ApplyDialogFrame(dialog);
        dialog.ShowDialog();
    }

    private void ShowDetachedTelnetSession(ConnectionNode connection, string host, int port, TelnetSession telnet, string sourceWorkspaceIdentity)
    {
        TerminalOutputPump? outputPump = null;
        Action<string>? outputHandler = null;
        Action? disconnectedHandler = null;
        var detachedCleanup = new DetachedSessionResourceCleanup(
            exception => DiagnosticLog.Write("Detached Telnet session cleanup failed", exception),
            () => { if (outputHandler is not null) telnet.OutputReceived -= outputHandler; },
            () => { if (disconnectedHandler is not null) telnet.Disconnected -= disconnectedHandler; },
            () => outputPump?.Dispose(),
            telnet.Dispose);

        try
        {
            var session = new ConnectionSession(connection.Name, "TELNET", host, connection.Id, sourceWorkspaceIdentity)
            { LiveTelnetSession = telnet, TerminalOutput = $"Connected to {host}:{port}. Telnet traffic is unencrypted; do not enter sensitive information.\r\n" };
            var buffer = new TerminalOutputBuffer();
            buffer.Append(session.TerminalOutput);
            var output = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Cascadia Code, Consolas"), Background = (Brush)FindResource("BackgroundBrush"), BorderThickness = new Thickness(0), Padding = new Thickness(18), Text = buffer.Text };
            var input = new TextBox { Margin = new Thickness(12), ToolTip = "Type a line and press Enter", IsEnabled = telnet.IsConnected };
            AutomationProperties.SetName(input, "Telnet terminal input");
            outputPump = new TerminalOutputPump(text => { buffer.Append(text); output.Text = buffer.Text; output.ScrollToEnd(); }, Dispatcher);
            outputHandler = outputPump.Append;
            disconnectedHandler = () => Dispatcher.BeginInvoke(new Action(() => { buffer.Append("\r\n[Telnet connection closed]\r\n"); output.Text = buffer.Text; input.IsEnabled = false; }));
            telnet.Disconnected += disconnectedHandler;
            telnet.OutputReceived += outputHandler;
            var layout = new DockPanel();
            DockPanel.SetDock(input, Dock.Bottom);
            layout.Children.Add(input); layout.Children.Add(output);
            input.KeyDown += async (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                string line = input.Text; input.Clear();
                try { await telnet.SendLineAsync(line); }
                catch (Exception ex) { DiagnosticLog.Write("Telnet input failed", ex); }
            };
            var window = CreateDetachedSessionWindow($"{connection.Name} · {host}", layout, connection, sourceWorkspaceIdentity);
            window.Closed += (_, _) => detachedCleanup.Dispose();
            ShowDetachedSessionWindow(window);
        }
        catch
        {
            detachedCleanup.Dispose();
            throw;
        }
    }

    private async void TerminalInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox input || viewModel.SelectedTab is not ConnectionSession { IsLiveTerminal: true } session) return;
        var command = input.Text; input.Clear(); e.Handled = true;
        try { await viewModel.SendTerminalInputAsync(session, command); }
        catch (Exception ex) { DiagnosticLog.Write(session.Protocol == "TELNET" ? "Telnet input failed" : "SSH input failed", ex); WayPointMessageDialog.Show(this, "The terminal input could not be sent. The session may have closed.", "Terminal session", MessageBoxButton.OK, MessageBoxImage.Information); }
    }

}
