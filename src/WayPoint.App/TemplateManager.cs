using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using Microsoft.Data.SqlClient;
using System.Data;

namespace WayPoint.App;

public partial class MainWindow
{
    private sealed record TemplateDestination(Guid? Id, string Label) { public override string ToString() => Label; }
    private readonly LocalTemplateRepository templates = new(WorkspacePaths.File("templates.json"));

    private void NewConnectionMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var blank = new MenuItem { Header = "New blank connection…" }; blank.Click += NewConnection_Click; menu.Items.Add(blank);
        var fromTemplate = new MenuItem { Header = "New connection from template…" }; fromTemplate.Click += ChooseTemplate_Click; menu.Items.Add(fromTemplate);
        try
        {
            var available = templates.Load().OrderByDescending(t => t.IsDefault).ThenBy(t => t.Name).ToArray();
            if (available.Length > 0) menu.Items.Add(new Separator());
            foreach (var template in available)
            {
                var entry = new MenuItem { Header = template.Name };
                entry.Click += (_, _) => CreateFromTemplateDialog(template, viewModel.Selected is { IsFolder: true } folder ? folder.Id : null);
                menu.Items.Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
        { menu.Items.Add(new MenuItem { Header = "Templates unavailable", IsEnabled = false }); }
        menu.IsOpen = true;
    }

    private void ChooseTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireWritableLocalWorkspace()) return;
        IReadOnlyList<ConnectionTemplate> available;
        try { available = templates.Load(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
        { WayPointMessageDialog.Show(this, "The template file could not be read.", "Templates", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (available.Count == 0) { WayPointMessageDialog.Show(this, "Create a template in Settings > Templates > Manage templates first.", "Templates"); return; }
        var dialog = new Window { Owner = this, Title = "Choose a template", Width = 440, Height = 330, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "New connection from template", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        var templateLabel = new TextBlock { Text = "Template" };
        panel.Children.Add(templateLabel);
        var picker = NameControl(new ComboBox { ItemsSource = available.OrderByDescending(t => t.IsDefault).ThenBy(t => t.Name).ToArray(), DisplayMemberPath = "Name", SelectedIndex = 0, Margin = new Thickness(0, 4, 0, 12) }, "Template", templateLabel); panel.Children.Add(picker);
        var destinationLabel = new TextBlock { Text = "Destination folder" };
        panel.Children.Add(destinationLabel);
        var folders = EnumerateFolders(viewModel.AllRoots).ToArray();
        var destinations = new List<TemplateDestination> { new(null, "Top level") };
        destinations.AddRange(folders.Select(f => new TemplateDestination(f.Id, viewModel.GetFolderDisplayPath(f.Id))));
        var folderPicker = NameControl(new ComboBox { ItemsSource = destinations, DisplayMemberPath = "Label", SelectedIndex = 0, Margin = new Thickness(0, 4, 0, 16) }, "Destination folder", destinationLabel);
        if (viewModel.Selected is { IsFolder: true } selected)
        {
            int selectedIndex = destinations.FindIndex(x => x.Id == selected.Id);
            if (selectedIndex >= 0) folderPicker.SelectedIndex = selectedIndex;
        }
        panel.Children.Add(folderPicker);
        var next = new Button { Content = "Continue", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Right };
        next.Click += (_, _) => { if (picker.SelectedItem is ConnectionTemplate template && folderPicker.SelectedItem is TemplateDestination target) { dialog.Close(); CreateFromTemplateDialog(template, target.Id); } };
        panel.Children.Add(next); dialog.Content = panel; ApplyDialogFrame(dialog); dialog.ShowDialog();
    }

    private void SaveAsTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.Selected is not { IsFolder: false } node) return;
        try
        {
            var existing = templates.Load().ToList();
            var draft = new ConnectionTemplate { Name = node.Name + " template", Protocol = node.Protocol.ToUpperInvariant(), Host = node.Host, Username = node.Username, Port = node.Port, HostKeyFingerprint = node.HostKeyFingerprint, RdpOptions = node.RdpOptions with { }, SshOptions = node.SshOptions with { }, HostMode = TemplateFieldMode.PromptRequired, UsernameMode = TemplateFieldMode.PromptOptional, PortMode = node.Port.HasValue ? TemplateFieldMode.Fixed : TemplateFieldMode.Inherit };
            var result = EditTemplate(this, draft);
            if (result is not null) { existing.Add(result); templates.Save(existing); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or FormatException)
        { WayPointMessageDialog.Show(this, "The template could not be saved. Check the template file and its permissions.", "Templates", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void UseTemplateMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu) return;
        menu.Items.Clear();
        var folder = viewModel.Selected is { IsFolder: true } selected ? selected : null;
        if (folder is not null)
        {
            try
            {
                foreach (var template in templates.Load().OrderByDescending(t => t.IsDefault).ThenBy(t => t.Name))
                {
                    var item = new MenuItem { Header = template.Name };
                    item.Click += (_, _) => CreateFromTemplateDialog(template, folder.Id);
                    menu.Items.Add(item);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
            { menu.Items.Add(new MenuItem { Header = "Could not read templates", IsEnabled = false }); }
        }
        else menu.Items.Add(new MenuItem { Header = "Select a destination folder", IsEnabled = false });
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = "Manage templates…" }; manage.Click += ManageTemplates_Click; menu.Items.Add(manage);
    }

    private void CreateFromTemplateDialog(ConnectionTemplate template, Guid? folderId)
    {
        if (!RequireWritableLocalWorkspace()) return;
        var folder = folderId.HasValue ? viewModel.FindById(folderId.Value) : null;
        if (folderId.HasValue && folder is not { IsFolder: true }) return;
        var dialog = new Window { Owner = this, Title = "New connection from template", Width = 520, Height = 640, MinWidth = 480, MinHeight = 560, ResizeMode = ResizeMode.CanResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = template.Name, FontSize = 19, FontWeight = FontWeights.SemiBold });
        var destination = new TextBlock { Text = folder is null ? "Destination: Top level" : $"Destination: {viewModel.GetFolderDisplayPath(folder.Id)}", Margin = new Thickness(0, 6, 0, 16), TextWrapping = TextWrapping.Wrap };
        destination.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); panel.Children.Add(destination);
        var name = AddSettingField(panel, "Connection name", "");
        var passwordLabel = new TextBlock { Text = "Connection password (optional)", Margin = new Thickness(0, 4, 0, 2) };
        var password = NameControl(new PasswordBox { MaxLength = 16_384, Margin = new Thickness(0, 3, 0, 6) }, "Connection password", passwordLabel);
        panel.Children.Add(passwordLabel); panel.Children.Add(password);
        TextBox? host = null, user = null, port = null;
        if (template.HostMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional) host = AddSettingField(panel, "Host", "");
        if (template.UsernameMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional) user = AddSettingField(panel, "Username", "");
        if (template.PortMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional) port = AddSettingField(panel, "Port", "");
        var info = new TextBlock { Text = "Fixed values and folder defaults are applied when the connection is created. Passwords are never stored in a template; an optional password entered here is saved securely with this connection.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 12) };
        info.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); panel.Children.Add(info);
        var advancedPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 10) };
        var advanced = new Expander { Header = "Advanced settings", Content = advancedPanel, IsExpanded = template.RdpOptionsMode == TemplateFieldMode.PromptRequired || template.SshOptionsMode == TemplateFieldMode.PromptRequired, Margin = new Thickness(0, 0, 0, 12) };
        var overrideHost = new CheckBox { Content = "Override template host", Visibility = host is null ? Visibility.Visible : Visibility.Collapsed };
        var advancedHost = new TextBox { Text = template.Host, IsEnabled = false, Margin = new Thickness(0, 0, 0, 8), Visibility = overrideHost.Visibility };
        overrideHost.Checked += (_, _) => advancedHost.IsEnabled = true; overrideHost.Unchecked += (_, _) => advancedHost.IsEnabled = false;
        var overrideUser = new CheckBox { Content = "Override username or folder default", Visibility = user is null ? Visibility.Visible : Visibility.Collapsed };
        var advancedUser = new TextBox { Text = template.UsernameMode == TemplateFieldMode.Fixed ? template.Username : "", IsEnabled = false, Margin = new Thickness(0, 0, 0, 8), Visibility = overrideUser.Visibility };
        overrideUser.Checked += (_, _) => advancedUser.IsEnabled = true; overrideUser.Unchecked += (_, _) => advancedUser.IsEnabled = false;
        var overridePort = new CheckBox { Content = "Override port or folder default", Visibility = port is null ? Visibility.Visible : Visibility.Collapsed };
        var advancedPort = new TextBox { Text = template.PortMode == TemplateFieldMode.Fixed ? template.Port?.ToString() ?? "" : "", IsEnabled = false, Visibility = overridePort.Visibility };
        overridePort.Checked += (_, _) => advancedPort.IsEnabled = true; overridePort.Unchecked += (_, _) => advancedPort.IsEnabled = false;
        advancedPanel.Children.Add(overrideHost); advancedPanel.Children.Add(advancedHost); advancedPanel.Children.Add(overrideUser); advancedPanel.Children.Add(advancedUser); advancedPanel.Children.Add(overridePort); advancedPanel.Children.Add(advancedPort);
        TextBox? rdpDomain = null, rdpWidth = null, rdpHeight = null;
        ComboBox? rdpColorDepth = null;
        TextBox? rdpGatewayHost = null;
        TextBox? rdpGatewayUsername = null, rdpGatewayDomain = null;
        ComboBox? rdpGatewayUsage = null, rdpGatewayAuthentication = null, rdpAudioRedirection = null;
        CheckBox? rdpUseConnectionCredentials = null;
        CheckBox? rdpRedirectMicrophone = null, rdpEnableNla = null, rdpUseMultipleMonitors = null, rdpSmartSizing = null;
        CheckBox? rdpClipboard = null, rdpDrives = null, rdpPrinters = null;
        CheckBox? customizeRdp = null;
        TextBox? sshTimeout = null, sshKeepAlive = null, sshTerminalType = null, sshColumns = null, sshRows = null;
        CheckBox? customizeSsh = null;
        if (template.Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) && template.SshOptionsMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional)
        {
            bool requiredSshPrompt = template.SshOptionsMode == TemplateFieldMode.PromptRequired;
            advancedPanel.Children.Add(new TextBlock { Text = "SSH transport and terminal settings", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
            customizeSsh = new CheckBox { Content = "Customize SSH settings", IsChecked = requiredSshPrompt, IsEnabled = !requiredSshPrompt, Margin = new Thickness(0, 2, 0, 8) };
            advancedPanel.Children.Add(customizeSsh);
            sshTimeout = AddSettingField(advancedPanel, "Connection timeout (seconds)", template.SshOptions.ConnectionTimeoutSeconds.ToString());
            sshKeepAlive = AddSettingField(advancedPanel, "Keep-alive interval (seconds; 0 disables)", template.SshOptions.KeepAliveIntervalSeconds.ToString());
            sshTerminalType = AddSettingField(advancedPanel, "Terminal type", template.SshOptions.TerminalType);
            sshColumns = AddSettingField(advancedPanel, "Terminal columns", template.SshOptions.TerminalColumns.ToString());
            sshRows = AddSettingField(advancedPanel, "Terminal rows", template.SshOptions.TerminalRows.ToString());
            void UpdateSshPromptControls()
            {
                bool enabled = customizeSsh.IsChecked == true;
                sshTimeout.IsEnabled = sshKeepAlive.IsEnabled = sshTerminalType.IsEnabled = sshColumns.IsEnabled = sshRows.IsEnabled = enabled;
            }
            customizeSsh.Checked += (_, _) => UpdateSshPromptControls();
            customizeSsh.Unchecked += (_, _) => UpdateSshPromptControls();
            UpdateSshPromptControls();
        }
        if (template.Protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase) && template.PromptsForRdpSettings)
        {
            advancedPanel.Children.Add(new TextBlock { Text = "RDP connection settings", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
            bool requiredRdpPrompt = new[] { template.EffectiveRdpDomainMode, template.EffectiveRdpDisplayMode, template.EffectiveRdpColorDepthMode, template.EffectiveRdpRedirectionMode, template.EffectiveRdpGatewayMode, template.EffectiveRdpAudioMode, template.EffectiveRdpSecurityMode }.Contains(TemplateFieldMode.PromptRequired);
            customizeRdp = new CheckBox { Content = "Customize prompted RDP settings", IsChecked = requiredRdpPrompt, IsEnabled = !requiredRdpPrompt, Margin = new Thickness(0, 2, 0, 8) };
            advancedPanel.Children.Add(customizeRdp);
            rdpDomain = AddSettingField(advancedPanel, "Domain", template.RdpOptions.Domain);
            var dimensions = CreateDisplaySizeFields(
                template.RdpOptions.DesktopWidth == 0 ? "" : template.RdpOptions.DesktopWidth.ToString(),
                template.RdpOptions.DesktopHeight == 0 ? "" : template.RdpOptions.DesktopHeight.ToString(),
                out var width, out var height);
            rdpWidth = width; rdpHeight = height;
            advancedPanel.Children.Add(dimensions);
            rdpSmartSizing = new CheckBox { Content = "Scale remote image to fit the window", IsChecked = template.RdpOptions.SmartSizing, Margin = new Thickness(0, 2, 0, 6) };
            advancedPanel.Children.Add(rdpSmartSizing);
            advancedPanel.Children.Add(new TextBlock { Text = "Colour depth", Margin = new Thickness(0, 3, 0, 2) });
            rdpColorDepth = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.ColorDepth, DisplayMemberPath = nameof(RdpChoice<int>.Label), SelectedValuePath = nameof(RdpChoice<int>.Value), SelectedValue = template.RdpOptions.ColorDepth, Margin = new Thickness(0, 3, 0, 6) }, "RDP colour depth");
            advancedPanel.Children.Add(rdpColorDepth);
            rdpClipboard = new CheckBox { Content = "Clipboard redirection", IsChecked = template.RdpOptions.RedirectClipboard };
            rdpDrives = new CheckBox { Content = "Drive redirection", IsChecked = template.RdpOptions.RedirectDrives };
            rdpPrinters = new CheckBox { Content = "Printer redirection", IsChecked = template.RdpOptions.RedirectPrinters };
            advancedPanel.Children.Add(rdpClipboard); advancedPanel.Children.Add(rdpDrives); advancedPanel.Children.Add(rdpPrinters);
            rdpGatewayUsage = NameControl(new ComboBox { ItemsSource = new[] { "Do not use", "Always use", "Detect automatically", "Use Windows default", "Bypass for local addresses" }, SelectedIndex = (int)template.RdpOptions.GatewayUsage, Margin = new Thickness(0, 3, 0, 6) }, "RDP gateway usage");
            advancedPanel.Children.Add(new TextBlock { Text = "Gateway usage", Margin = new Thickness(0, 3, 0, 2) }); advancedPanel.Children.Add(rdpGatewayUsage);
            rdpGatewayHost = AddSettingField(advancedPanel, "RD Gateway host", template.RdpOptions.GatewayHost);
            rdpGatewayAuthentication = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.GatewayAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpGatewayAuthentication>.Label), SelectedValuePath = nameof(RdpChoice<RdpGatewayAuthentication>.Value), SelectedValue = template.RdpOptions.GatewayAuthentication, Margin = new Thickness(0, 3, 0, 6) }, "RDP gateway authentication");
            advancedPanel.Children.Add(new TextBlock { Text = "Gateway authentication", Margin = new Thickness(0, 3, 0, 2) }); advancedPanel.Children.Add(rdpGatewayAuthentication);
            rdpUseConnectionCredentials = new CheckBox { Content = "Use the remote computer credentials", IsChecked = template.RdpOptions.UseConnectionCredentials, Margin = new Thickness(0, 4, 0, 6) };
            advancedPanel.Children.Add(rdpUseConnectionCredentials);
            rdpGatewayUsername = AddSettingField(advancedPanel, "RD Gateway username", template.RdpOptions.GatewayUsername);
            rdpGatewayDomain = AddSettingField(advancedPanel, "RD Gateway domain", template.RdpOptions.GatewayDomain);
            rdpAudioRedirection = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.AudioRedirection, DisplayMemberPath = nameof(RdpChoice<RdpAudioRedirection>.Label), SelectedValuePath = nameof(RdpChoice<RdpAudioRedirection>.Value), SelectedValue = template.RdpOptions.AudioRedirection, Margin = new Thickness(0, 3, 0, 6) }, "RDP audio output");
            rdpRedirectMicrophone = new CheckBox { Content = "Redirect microphone", IsChecked = template.RdpOptions.RedirectMicrophone };
            advancedPanel.Children.Add(new TextBlock { Text = "Audio output", Margin = new Thickness(0, 3, 0, 2) }); advancedPanel.Children.Add(rdpAudioRedirection); advancedPanel.Children.Add(rdpRedirectMicrophone);
            rdpEnableNla = new CheckBox { Content = "Network Level Authentication", IsChecked = template.RdpOptions.EnableNetworkLevelAuthentication };
            rdpUseMultipleMonitors = new CheckBox { Content = "Use multiple monitors", IsChecked = template.RdpOptions.UseMultipleMonitors };
            advancedPanel.Children.Add(rdpEnableNla); advancedPanel.Children.Add(rdpUseMultipleMonitors);
            bool promptDomain = template.EffectiveRdpDomainMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional;
            bool promptDisplay = template.EffectiveRdpDisplayMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional;
            bool promptDepth = template.EffectiveRdpColorDepthMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional;
            bool promptRedirection = template.EffectiveRdpRedirectionMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional;
            bool promptGateway = template.EffectiveRdpGatewayMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional;
            bool promptAudio = template.EffectiveRdpAudioMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional;
            bool promptSecurity = template.EffectiveRdpSecurityMode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional;
            void UpdatePromptControls()
            {
                bool enabled = customizeRdp.IsChecked == true;
                rdpDomain.IsEnabled = promptDomain && enabled; rdpWidth.IsEnabled = promptDisplay && enabled; rdpHeight.IsEnabled = promptDisplay && enabled; rdpSmartSizing.IsEnabled = promptDisplay && enabled;
                rdpColorDepth.IsEnabled = promptDepth && enabled; rdpClipboard.IsEnabled = promptRedirection && enabled; rdpDrives.IsEnabled = promptRedirection && enabled; rdpPrinters.IsEnabled = promptRedirection && enabled;
                rdpGatewayHost.IsEnabled = promptGateway && enabled; rdpGatewayUsage.IsEnabled = promptGateway && enabled; rdpGatewayAuthentication.IsEnabled = promptGateway && enabled;
                rdpUseConnectionCredentials.IsEnabled = promptGateway && enabled;
                rdpGatewayUsername.IsEnabled = rdpGatewayDomain.IsEnabled = promptGateway && enabled && rdpUseConnectionCredentials.IsChecked != true;
                rdpAudioRedirection.IsEnabled = promptAudio && enabled; rdpRedirectMicrophone.IsEnabled = promptAudio && enabled;
                rdpEnableNla.IsEnabled = promptSecurity && enabled; rdpUseMultipleMonitors.IsEnabled = promptSecurity && enabled;
            }
            customizeRdp.Checked += (_, _) => UpdatePromptControls(); customizeRdp.Unchecked += (_, _) => UpdatePromptControls(); UpdatePromptControls();
            rdpUseConnectionCredentials.Checked += (_, _) => UpdatePromptControls(); rdpUseConnectionCredentials.Unchecked += (_, _) => UpdatePromptControls();
        }
        panel.Children.Add(advanced);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 10, 24, 18) };
        bool createInProgress = false;
        Button? cancelButton = null;
        Button? createButton = null;
        Button? createAndConnectButton = null;
        async void Create(bool connect)
        {
            if (createInProgress) return;
            createInProgress = true;
            if (cancelButton is not null) cancelButton.IsEnabled = false;
            if (createButton is not null) createButton.IsEnabled = false;
            if (createAndConnectButton is not null) createAndConnectButton.IsEnabled = false;
            try
            {
                var effectiveTemplate = template with {
                    HostMode = overrideHost.IsChecked == true ? TemplateFieldMode.PromptRequired : template.HostMode,
                    UsernameMode = overrideUser.IsChecked == true ? TemplateFieldMode.PromptOptional : template.UsernameMode,
                    PortMode = overridePort.IsChecked == true ? TemplateFieldMode.PromptRequired : template.PortMode
                };
                var portText = overridePort.IsChecked == true ? advancedPort.Text : port?.Text;
                int? portValue = string.IsNullOrWhiteSpace(portText) ? null : int.Parse(portText);
                SshConnectionOptions? sshOptions = sshTimeout is null || customizeSsh?.IsChecked != true ? null : new SshConnectionOptions(
                    int.Parse(sshTimeout.Text), int.Parse(sshKeepAlive!.Text), sshTerminalType!.Text.Trim(), int.Parse(sshColumns!.Text), int.Parse(sshRows!.Text));
                RdpConnectionOptions? rdpOptions = rdpDomain is null || (customizeRdp?.IsChecked != true) ? null : new RdpConnectionOptions(
                    rdpDomain.Text.Trim(),
                    string.IsNullOrWhiteSpace(rdpWidth!.Text) ? 0 : int.Parse(rdpWidth.Text),
                    string.IsNullOrWhiteSpace(rdpHeight!.Text) ? 0 : int.Parse(rdpHeight.Text),
                    RdpOptionChoices.GetColorDepth(rdpColorDepth!.SelectedValue), rdpClipboard!.IsChecked == true, rdpDrives!.IsChecked == true, rdpPrinters!.IsChecked == true,
                    rdpGatewayHost!.Text.Trim(), (RdpGatewayUsageMethod)Math.Max(0, rdpGatewayUsage!.SelectedIndex),
                    rdpGatewayAuthentication!.SelectedValue is RdpGatewayAuthentication gatewayAuth ? gatewayAuth : RdpGatewayAuthentication.Password,
                    rdpAudioRedirection!.SelectedValue is RdpAudioRedirection audioMode ? audioMode : RdpAudioRedirection.PlayOnClient, rdpRedirectMicrophone!.IsChecked == true,
                    rdpEnableNla!.IsChecked == true, rdpUseMultipleMonitors!.IsChecked == true,
                    rdpGatewayUsername!.Text.Trim(), rdpGatewayDomain!.Text.Trim(), rdpUseConnectionCredentials!.IsChecked == true, rdpSmartSizing!.IsChecked == true);
                string hostValue = overrideHost.IsChecked == true ? advancedHost.Text : host?.Text ?? "";
                string userValue = overrideUser.IsChecked == true ? advancedUser.Text : user?.Text ?? "";
                string? credentialPassword = string.IsNullOrEmpty(password.Password) ? null : password.Password;
                ConnectionNode node;
                if (viewModel.IsSqlWorkspace)
                {
                    node = viewModel.BuildConnectionFromTemplate(effectiveTemplate, folderId, name.Text, hostValue, userValue, portValue, rdpOptions, sshOptions);
                    long generation = sqlWorkspaceGeneration.Current;
                    await EnsureSqlCredentialKeyAsync(credentialPassword, generation, CancellationToken.None);
                    var mutation = await sqlWorkspaceMutations.ExecuteAsync(generation,
                        (writer, cancellationToken) => writer.CreateWithCredentialsAsync(node,
                            folderId.HasValue ? viewModel.FindById(folderId.Value) : null, Environment.UserName,
                            new SqlCredentialWriteInput(credentialPassword, null), cancellationToken),
                        selectId: node.Id, expandFolderId: folderId);
                    if (!mutation.RefreshSucceeded)
                    {
                        SuspendSqlWorkspaceAfterCommittedMutation("SQL template connection creation", generation);
                        dialog.Close();
                        return;
                    }
                }
                else
                {
                    node = viewModel.CreateFromTemplate(effectiveTemplate, folderId, name.Text, hostValue, userValue, portValue, rdpOptions, sshOptions);
                    int? credentialPort = viewModel.GetEffectiveSettings(node.Id)?.Port ?? node.Port;
                    if (credentialPassword is not null && !SaveOrForgetCredential(node, credentialPort, true, node.Username, credentialPassword))
                        WayPointMessageDialog.Show(dialog, "The connection was created, but its password could not be saved to Windows Credential Manager. You can enter it when connecting or save it from the connection properties.", "Password not saved", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                dialog.Close(); if (connect) ConnectionRequested(node);
            }
            catch (SqlWorkspaceMutationRefreshException ex)
            {
                SuspendSqlWorkspaceAfterCommittedMutation("SQL template connection creation", sqlWorkspaceGeneration.Current, ex);
                dialog.Close();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is TimeoutException or SqlException or IOException)
            {
                if (viewModel.IsSqlWorkspace)
                {
                    SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL template connection creation", ex, sqlWorkspaceGeneration.Current);
                    dialog.Close();
                }
                else WayPointMessageDialog.Show(dialog, ex.Message, "Could not create connection", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException or OverflowException or DBConcurrencyException or InvalidOperationException or UnauthorizedAccessException)
            { WayPointMessageDialog.Show(dialog, ex.Message, "Check connection details", MessageBoxButton.OK, MessageBoxImage.Information); }
            finally
            {
                if (dialog.IsVisible)
                {
                    createInProgress = false;
                    if (cancelButton is not null) cancelButton.IsEnabled = true;
                    if (createButton is not null) createButton.IsEnabled = true;
                    if (createAndConnectButton is not null) createAndConnectButton.IsEnabled = true;
                }
            }
        }
        var cancel = new Button { Content = "Cancel" }; cancelButton = cancel; cancel.Click += (_, _) => dialog.Close();
        var create = new Button { Content = "Create", Style = (Style)FindResource("PrimaryButton"), IsDefault = true }; createButton = create; create.Click += (_, _) => Create(false);
        var createAndConnect = new Button { Content = "Create and connect" }; createAndConnectButton = createAndConnect; createAndConnect.Click += (_, _) => Create(true);
        buttons.Children.Add(cancel); buttons.Children.Add(create); buttons.Children.Add(createAndConnect);
        var dialogLayout = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        dialogLayout.Children.Add(buttons);
        dialogLayout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        dialog.Content = dialogLayout;
        dialog.Loaded += (_, _) => name.Focus();
        dialog.Closed += (_, _) => password.Clear();
        ApplyDialogFrame(dialog); dialog.ShowDialog();
    }

    private void ManageTemplates_Click(object sender, RoutedEventArgs e)
    {
        List<ConnectionTemplate> items;
        try { items = templates.Load().ToList(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
        { WayPointMessageDialog.Show(this, "The template file could not be read. It has been left untouched.", "Templates", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        var window = new Window { Owner = this, Title = "Manage templates", Width = 720, Height = 560, MinWidth = 560, MinHeight = 440, WindowStartupLocation = WindowStartupLocation.CenterOwner, WindowStyle = WindowStyle.None, AllowsTransparency = false, Background = Brushes.Transparent };
        window.SourceInitialized += (_, _) => WindowBackdrop.Apply(window, dark: !IsLightTheme(), WindowBackdrop.TransientWindowMaterial);
        System.Windows.Shell.WindowChrome.SetWindowChrome(window, new System.Windows.Shell.WindowChrome { CaptionHeight = 42, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(12), UseAeroCaptionButtons = false });
        var frame = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Effect = (System.Windows.Media.Effects.Effect)FindResource("DialogShadow"), SnapsToDevicePixels = true };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush"); frame.SetResourceReference(Border.BorderBrushProperty, "DialogFrameBrush");
        var root = new DockPanel();
        var titleBar = new Border { Height = 48, Padding = new Thickness(20, 0, 10, 0), BorderThickness = new Thickness(0, 0, 0, 1) };
        titleBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        titleBar.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) is not null) return; if (e.ClickCount == 2) window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; else if (e.LeftButton == MouseButtonState.Pressed) window.DragMove(); };
        var titleContent = new DockPanel(); var close = new Button { Content = "×", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(12, 4, 12, 4) }; AutomationProperties.SetName(close, "Close dialog"); System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true); close.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; window.Close(); }; close.Click += (_, _) => window.Close(); DockPanel.SetDock(close, Dock.Right); titleContent.Children.Add(close);
        titleContent.Children.Add(new TextBlock { Text = "Connection templates", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }); titleBar.Child = titleContent;
        DockPanel.SetDock(titleBar, Dock.Top); root.Children.Add(titleBar);
        var layout = new DockPanel { Margin = new Thickness(22) };
        DockPanel.SetDock(layout, Dock.Bottom); root.Children.Add(layout);
        var heading = new TextBlock { Text = "Reusable connection profiles", FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(heading, Dock.Top); layout.Children.Add(heading);
        var search = NameControl(new TextBox { ToolTip = "Search templates by name, protocol or description", Padding = new Thickness(12, 6, 10, 6), MinHeight = 34 }, "Search templates");
        var searchBox = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        searchBox.Children.Add(search);
        var searchHint = new TextBlock { Text = "Search templates…", Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        searchHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var hintStyle = new Style(typeof(TextBlock));
        hintStyle.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        var showHint = new MultiDataTrigger();
        showHint.Conditions.Add(new System.Windows.Condition(new System.Windows.Data.Binding(nameof(TextBox.Text)) { Source = search }, string.Empty));
        showHint.Conditions.Add(new System.Windows.Condition(new System.Windows.Data.Binding(nameof(UIElement.IsKeyboardFocusWithin)) { Source = search }, false));
        showHint.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
        hintStyle.Triggers.Add(showHint);
        searchHint.Style = hintStyle;
        searchBox.Children.Add(searchHint);
        DockPanel.SetDock(searchBox, Dock.Top); layout.Children.Add(searchBox);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom); layout.Children.Add(actions);
        var list = NameControl(new ListBox { Background = (Brush)FindResource("BackgroundBrush"), Foreground = (Brush)FindResource("TextBrush"), BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(5) }, "Connection templates");
        var listItemStyle = new Style(typeof(ListBoxItem));
        listItemStyle.Setters.Add(new Setter(AutomationProperties.NameProperty, new System.Windows.Data.Binding(nameof(ConnectionTemplate.Name))));
        list.ItemContainerStyle = listItemStyle;
        var listArea = new Grid();
        listArea.Children.Add(list);
        var emptyState = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(28), IsHitTestVisible = false };
        var emptyTitle = new TextBlock { Text = "No templates yet", FontSize = 15, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
        var emptyDescription = new TextBlock { Text = "Create a reusable profile to speed up future connection setup.", Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 300 };
        emptyDescription.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        emptyState.Children.Add(emptyTitle);
        emptyState.Children.Add(emptyDescription);
        listArea.Children.Add(emptyState);
        var row = new DataTemplate(typeof(ConnectionTemplate)); var rowPanel = new FrameworkElementFactory(typeof(DockPanel)); rowPanel.SetValue(FrameworkElement.MarginProperty, new Thickness(5, 5, 5, 7));
        var protocol = new FrameworkElementFactory(typeof(Border)); protocol.SetValue(Border.BackgroundProperty, FindResource("AccentSoftBrush")); protocol.SetValue(Border.CornerRadiusProperty, new CornerRadius(4)); protocol.SetValue(Border.PaddingProperty, new Thickness(7, 3, 7, 3)); protocol.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0)); protocol.SetValue(DockPanel.DockProperty, Dock.Left);
        var badgeText = new FrameworkElementFactory(typeof(TextBlock)); badgeText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Protocol")); badgeText.SetValue(TextBlock.FontSizeProperty, 10d); badgeText.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold); badgeText.SetValue(TextBlock.ForegroundProperty, FindResource("AccentBrush")); protocol.AppendChild(badgeText); rowPanel.AppendChild(protocol);
        var textStack = new FrameworkElementFactory(typeof(StackPanel));
        var rowName = new FrameworkElementFactory(typeof(TextBlock)); rowName.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name")); rowName.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold); textStack.AppendChild(rowName);
        var rowDescription = new FrameworkElementFactory(typeof(TextBlock)); rowDescription.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Description")); rowDescription.SetValue(TextBlock.FontSizeProperty, 11d); rowDescription.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis); rowDescription.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); textStack.AppendChild(rowDescription); rowPanel.AppendChild(textStack);
        row.VisualTree = rowPanel; list.ItemTemplate = row;
        layout.Children.Add(listArea);
        var defaultTemplate = new Button { Content = "Set as default", IsEnabled = false };
        void UpdateDefaultButton()
        {
            defaultTemplate.IsEnabled = list.SelectedItem is ConnectionTemplate;
            defaultTemplate.Content = list.SelectedItem is ConnectionTemplate { IsDefault: true } ? "Clear default" : "Set as default";
        }
        list.SelectionChanged += (_, _) => UpdateDefaultButton();
        void Refresh(ConnectionTemplate? keepSelected = null)
        {
            var query = search.Text.Trim();
            var visible = items.Where(t => t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || t.Protocol.Contains(query, StringComparison.OrdinalIgnoreCase) || t.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).OrderByDescending(t => t.IsDefault).ThenBy(t => t.Name).ToArray();
            list.ItemsSource = visible;
            emptyTitle.Text = items.Count == 0 ? "No templates yet" : "No matching templates";
            emptyDescription.Text = items.Count == 0
                ? "Create a reusable profile to speed up future connection setup."
                : "Try a different name, protocol, or description.";
            emptyState.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (keepSelected is not null) list.SelectedItem = visible.FirstOrDefault(t => t.Id == keepSelected.Id);
            UpdateDefaultButton();
        }
        bool Persist(List<ConnectionTemplate> next)
        {
            try { templates.Save(next); items = next; Refresh(list.SelectedItem as ConnectionTemplate); return true; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { WayPointMessageDialog.Show(window, ex.Message, "Templates", MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
        }
        search.TextChanged += (_, _) => Refresh();
        var create = new Button { Content = "New template", Style = (Style)FindResource("PrimaryButton") };
        create.Click += (_, _) => { var value = EditTemplate(window, new ConnectionTemplate()); if (value is not null) Persist([..items, value]); };
        var edit = new Button { Content = "Edit" };
        edit.Click += (_, _) => { if (list.SelectedItem is not ConnectionTemplate selected) return; var value = EditTemplate(window, selected); if (value is not null) Persist(items.Select(t => t.Id == selected.Id ? value : t).ToList()); };
        var duplicate = new Button { Content = "Duplicate" };
        duplicate.Click += (_, _) =>
        {
            if (list.SelectedItem is not ConnectionTemplate selected) return;
            string baseName = selected.Name + " copy";
            string candidate = baseName;
            int suffix = 2;
            while (items.Any(t => string.Equals(t.Name, candidate, StringComparison.OrdinalIgnoreCase))) candidate = $"{baseName} ({suffix++})";
            Persist([..items, selected with { Id = Guid.NewGuid(), Name = candidate, IsDefault = false }]);
        };
        defaultTemplate.Click += (_, _) =>
        {
            if (list.SelectedItem is not ConnectionTemplate selected) return;
            bool clearDefault = selected.IsDefault;
            Persist(items.Select(t => t with { IsDefault = !clearDefault && t.Id == selected.Id }).ToList());
        };
        var delete = new Button { Content = "Delete" };
        delete.Click += (_, _) => { if (list.SelectedItem is ConnectionTemplate selected && WayPointMessageDialog.Show(window, $"Delete template '{selected.Name}'? Existing connections will remain unchanged.", "Delete template", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes) Persist(items.Where(t => t.Id != selected.Id).ToList()); };
        var import = new Button { Content = "Import" };
        import.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "WayPoint templates (*.json)|*.json" };
            if (picker.ShowDialog(window) != true) return;
            try { var incoming = new LocalTemplateRepository(picker.FileName, protect: false, migrateLegacy: false).Load(); Persist(LocalTemplateRepository.MergeImported(items, incoming).ToList()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or FormatException) { WayPointMessageDialog.Show(window, "The template file is invalid or could not be read.", "Import templates", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        var export = new Button { Content = "Export" };
        export.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.SaveFileDialog { Filter = "WayPoint templates (*.json)|*.json", FileName = "waypoint-templates.json" };
            if (picker.ShowDialog(window) != true) return;
            try { new LocalTemplateRepository(picker.FileName, protect: false, migrateLegacy: false).Save(items); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.Cryptography.CryptographicException) { WayPointMessageDialog.Show(window, "The template file could not be written.", "Export templates", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        actions.Children.Add(create); actions.Children.Add(edit); actions.Children.Add(duplicate); actions.Children.Add(defaultTemplate); actions.Children.Add(delete); actions.Children.Add(import); actions.Children.Add(export);
        var clippedFrame = new Border { CornerRadius = new CornerRadius(11), ClipToBounds = true, Child = root };
        clippedFrame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        frame.Child = clippedFrame; window.Content = frame; Refresh(); window.ShowDialog();
    }

    private static Grid CreateDisplaySizeFields(string widthValue, string heightValue, out TextBox width, out TextBox height)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var widthField = new StackPanel { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var heightField = new StackPanel { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        width = AddSettingField(widthField, "Desktop width", widthValue);
        height = AddSettingField(heightField, "Desktop height", heightValue);
        width.MinWidth = 0; width.HorizontalAlignment = HorizontalAlignment.Stretch;
        height.MinWidth = 0; height.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(widthField, 0); Grid.SetColumn(heightField, 2);
        grid.Children.Add(widthField);
        var spacer = new Border { Width = 14 };
        Grid.SetColumn(spacer, 1);
        grid.Children.Add(spacer);
        grid.Children.Add(heightField);
        return grid;
    }

    private ConnectionTemplate? EditTemplate(Window owner, ConnectionTemplate original)
    {
        ConnectionTemplate? result = null;
        var dialog = new Window { Owner = owner, Title = "Template settings", Width = 560, Height = 680, MinWidth = 500, MinHeight = 580, ResizeMode = ResizeMode.CanResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Template settings", FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        var name = AddSettingField(panel, "Template name", original.Name);
        var description = AddSettingField(panel, "Description", original.Description);
        panel.Children.Add(new TextBlock { Text = "Protocol" });
        var protocol = NameControl(new ComboBox { ItemsSource = new[] { "RDP", "SSH", "HTTP", "HTTPS", "VNC", "TELNET" }, SelectedItem = original.Protocol, Margin = new Thickness(0, 4, 0, 8) }, "Protocol"); panel.Children.Add(protocol);
        var host = AddSettingField(panel, "Fixed host (if selected)", original.Host);
        var user = AddSettingField(panel, "Fixed username (if selected)", original.Username);
        var port = AddSettingField(panel, "Fixed port (if selected)", original.Port?.ToString() ?? "");
        var rdpOptions = original.RdpOptions ?? new RdpConnectionOptions();
        var sshSettings = original.SshOptions ?? new SshConnectionOptions();
        var rdpPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        rdpPanel.Children.Add(new TextBlock { Text = "RDP connection defaults", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 6) });
        var rdpDomain = AddSettingField(rdpPanel, "Domain", rdpOptions.Domain);
        var rdpDimensions = CreateDisplaySizeFields(
            rdpOptions.DesktopWidth == 0 ? "" : rdpOptions.DesktopWidth.ToString(),
            rdpOptions.DesktopHeight == 0 ? "" : rdpOptions.DesktopHeight.ToString(),
            out var rdpWidth, out var rdpHeight);
        rdpPanel.Children.Add(rdpDimensions);
        var rdpSmartSizing = new CheckBox { Content = "Scale remote image to fit the window", IsChecked = rdpOptions.SmartSizing, Margin = new Thickness(0, 2, 0, 6) };
        rdpPanel.Children.Add(rdpSmartSizing);
        rdpPanel.Children.Add(new TextBlock { Text = "Colour depth", Margin = new Thickness(0, 3, 0, 2) });
        var rdpColorDepth = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.ColorDepth, DisplayMemberPath = nameof(RdpChoice<int>.Label), SelectedValuePath = nameof(RdpChoice<int>.Value), SelectedValue = rdpOptions.ColorDepth, Margin = new Thickness(0, 3, 0, 6) }, "RDP colour depth"); rdpPanel.Children.Add(rdpColorDepth);
        var rdpClipboard = new CheckBox { Content = "Clipboard redirection", IsChecked = rdpOptions.RedirectClipboard };
        var rdpDrives = new CheckBox { Content = "Drive redirection", IsChecked = rdpOptions.RedirectDrives };
        var rdpPrinters = new CheckBox { Content = "Printer redirection", IsChecked = rdpOptions.RedirectPrinters };
        rdpPanel.Children.Add(rdpClipboard); rdpPanel.Children.Add(rdpDrives); rdpPanel.Children.Add(rdpPrinters);
        rdpPanel.Children.Add(new TextBlock { Text = "RD Gateway", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) });
        var gatewayUsage = NameControl(new ComboBox { ItemsSource = new[] { "Do not use", "Always use", "Detect automatically", "Use Windows default", "Bypass for local addresses" }, SelectedIndex = (int)rdpOptions.GatewayUsage, Margin = new Thickness(0, 3, 0, 6) }, "RDP gateway usage");
        rdpPanel.Children.Add(new TextBlock { Text = "Gateway usage", Margin = new Thickness(0, 3, 0, 2) }); rdpPanel.Children.Add(gatewayUsage);
        var gatewayHost = AddSettingField(rdpPanel, "Gateway host", rdpOptions.GatewayHost);
        var gatewayAuthentication = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.GatewayAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpGatewayAuthentication>.Label), SelectedValuePath = nameof(RdpChoice<RdpGatewayAuthentication>.Value), SelectedValue = rdpOptions.GatewayAuthentication, Margin = new Thickness(0, 3, 0, 6) }, "RDP gateway authentication");
        rdpPanel.Children.Add(new TextBlock { Text = "Gateway authentication", Margin = new Thickness(0, 3, 0, 2) }); rdpPanel.Children.Add(gatewayAuthentication);
        var useConnectionCredentials = new CheckBox { Content = "Use the remote computer credentials", IsChecked = rdpOptions.UseConnectionCredentials, Margin = new Thickness(0, 4, 0, 6) };
        rdpPanel.Children.Add(useConnectionCredentials);
        var gatewayUsername = AddSettingField(rdpPanel, "Gateway username", rdpOptions.GatewayUsername);
        var gatewayDomain = AddSettingField(rdpPanel, "Gateway domain", rdpOptions.GatewayDomain);
        void UpdateGatewayCredentialFields() => gatewayUsername.IsEnabled = gatewayDomain.IsEnabled = useConnectionCredentials.IsChecked != true;
        useConnectionCredentials.Checked += (_, _) => UpdateGatewayCredentialFields();
        useConnectionCredentials.Unchecked += (_, _) => UpdateGatewayCredentialFields();
        UpdateGatewayCredentialFields();
        rdpPanel.Children.Add(new TextBlock { Text = "Audio", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        var audioRedirection = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.AudioRedirection, DisplayMemberPath = nameof(RdpChoice<RdpAudioRedirection>.Label), SelectedValuePath = nameof(RdpChoice<RdpAudioRedirection>.Value), SelectedValue = rdpOptions.AudioRedirection, Margin = new Thickness(0, 3, 0, 6) }, "RDP audio output");
        var redirectMicrophone = new CheckBox { Content = "Redirect microphone", IsChecked = rdpOptions.RedirectMicrophone };
        rdpPanel.Children.Add(audioRedirection); rdpPanel.Children.Add(redirectMicrophone);
        rdpPanel.Children.Add(new TextBlock { Text = "Security and display", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        var enableNla = new CheckBox { Content = "Network Level Authentication", IsChecked = rdpOptions.EnableNetworkLevelAuthentication };
        var useMultipleMonitors = new CheckBox { Content = "Use multiple monitors", IsChecked = rdpOptions.UseMultipleMonitors };
        var serverAuthentication = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.ServerAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpServerAuthenticationLevel>.Label), SelectedValuePath = nameof(RdpChoice<RdpServerAuthenticationLevel>.Value), SelectedValue = rdpOptions.ServerAuthenticationLevel, Margin = new Thickness(0, 3, 0, 6) }, "RDP server authentication");
        rdpPanel.Children.Add(enableNla); rdpPanel.Children.Add(useMultipleMonitors);
        rdpPanel.Children.Add(new TextBlock { Text = "Server authentication", Margin = new Thickness(0, 3, 0, 2) }); rdpPanel.Children.Add(serverAuthentication);
        var rdpModePanel = new StackPanel();
        ComboBox Mode(string label, TemplateFieldMode selected, bool allowInherit, Panel? target = null, bool allowOptional = true)
        {
            target ??= panel;
            var fieldLabel = new TextBlock { Text = label };
            target.Children.Add(fieldLabel);
            var box = NameControl(new ComboBox { ItemsSource = Enum.GetValues<TemplateFieldMode>().Where(m => (allowInherit || m != TemplateFieldMode.Inherit) && (allowOptional || m != TemplateFieldMode.PromptOptional)).ToArray(), SelectedItem = selected, Margin = new Thickness(0, 4, 0, 8) }, label, fieldLabel); target.Children.Add(box); return box;
        }
        var rdpDomainMode = Mode("Domain behavior", original.EffectiveRdpDomainMode, true, rdpModePanel);
        var rdpDisplayMode = Mode("Display behavior", original.EffectiveRdpDisplayMode, true, rdpModePanel);
        var rdpColorDepthMode = Mode("Colour depth behavior", original.EffectiveRdpColorDepthMode, true, rdpModePanel);
        var rdpRedirectionMode = Mode("Clipboard, drive and printer behavior", original.EffectiveRdpRedirectionMode, true, rdpModePanel);
        var rdpGatewayMode = Mode("RD Gateway behavior", original.EffectiveRdpGatewayMode, true, rdpModePanel);
        var rdpAudioMode = Mode("Audio behavior", original.EffectiveRdpAudioMode, true, rdpModePanel);
        var rdpSecurityMode = Mode("Security and monitor behavior", original.EffectiveRdpSecurityMode, true, rdpModePanel);
        var sshSettingsPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        sshSettingsPanel.Children.Add(new TextBlock { Text = "SSH transport and terminal defaults", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 6) });
        var sshTimeout = AddSettingField(sshSettingsPanel, "Connection timeout (seconds)", sshSettings.ConnectionTimeoutSeconds.ToString());
        var sshKeepAlive = AddSettingField(sshSettingsPanel, "Keep-alive interval (seconds; 0 disables)", sshSettings.KeepAliveIntervalSeconds.ToString());
        var sshTerminalType = AddSettingField(sshSettingsPanel, "Terminal type", sshSettings.TerminalType);
        var sshColumns = AddSettingField(sshSettingsPanel, "Terminal columns", sshSettings.TerminalColumns.ToString());
        var sshRows = AddSettingField(sshSettingsPanel, "Terminal rows", sshSettings.TerminalRows.ToString());
        var sshModePanel = new StackPanel();
        var sshOptionsMode = Mode("SSH settings behavior", original.SshOptionsMode, true, sshModePanel);
        var sshPinLabel = new TextBlock { Text = "Optional explicit SSH host-key pin (fixed host only)", Margin = new Thickness(0, 2, 0, 2) };
        var sshPin = new TextBox { Text = original.HostKeyFingerprint, ToolTip = "Optional 64-character SHA-256 hex pin. Leave blank to trust on first use and save the key in the Windows user's OpenSSH known_hosts file." };
        AutomationProperties.SetName(sshPin, "Optional explicit SSH host-key pin");
        AutomationProperties.SetLabeledBy(sshPin, sshPinLabel);
        void UpdateRdpVisibility()
        {
            bool isRdp = Equals(protocol.SelectedItem, "RDP");
            rdpPanel.Visibility = isRdp ? Visibility.Visible : Visibility.Collapsed;
            rdpModePanel.Visibility = isRdp ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateRdpVisibility(); panel.Children.Add(rdpPanel); panel.Children.Add(rdpModePanel);
        panel.Children.Add(sshSettingsPanel); panel.Children.Add(sshModePanel);
        var hostBehavior = original.HostMode == TemplateFieldMode.PromptOptional ? TemplateFieldMode.PromptRequired : original.HostMode;
        var hostMode = Mode("Host behavior", hostBehavior, false, allowOptional: false); var userMode = Mode("Username behavior", original.UsernameMode, true); var portMode = Mode("Port behavior", original.PortMode, true);
        panel.Children.Add(sshPinLabel); panel.Children.Add(sshPin);
        void UpdateSshPinVisibility()
        {
            bool isSsh = string.Equals(protocol.SelectedItem?.ToString(), "SSH", StringComparison.OrdinalIgnoreCase);
            sshPinLabel.Visibility = sshPin.Visibility = isSsh ? Visibility.Visible : Visibility.Collapsed;
            sshSettingsPanel.Visibility = sshModePanel.Visibility = isSsh ? Visibility.Visible : Visibility.Collapsed;
            sshPin.IsEnabled = isSsh && hostMode.SelectedItem is TemplateFieldMode.Fixed;
            sshPin.ToolTip = sshPin.IsEnabled
                ? "Optional 64-character SHA-256 hex pin. Leave blank to trust on first use and save the key in the Windows user's OpenSSH known_hosts file."
                : "Only needed to explicitly pin one fixed host. Leave blank to use first-use trust in the Windows user's OpenSSH known_hosts file.";
        }
        protocol.SelectionChanged += (_, _) => { UpdateRdpVisibility(); UpdateSshPinVisibility(); };
        hostMode.SelectionChanged += (_, _) => UpdateSshPinVisibility();
        UpdateSshPinVisibility();
        var save = new Button { Content = "Save template", Style = (Style)FindResource("PrimaryButton"), MinWidth = 120, MinHeight = 34, HorizontalAlignment = HorizontalAlignment.Right };
        save.Click += (_, _) =>
        {
            try
            {
                int? portValue = string.IsNullOrWhiteSpace(port.Text) ? null : int.Parse(port.Text);
                var selectedHostMode = (TemplateFieldMode)hostMode.SelectedItem;
                var selectedUserMode = (TemplateFieldMode)userMode.SelectedItem;
                var selectedPortMode = (TemplateFieldMode)portMode.SelectedItem;
                var selectedSshOptionsMode = (TemplateFieldMode)sshOptionsMode.SelectedItem;
                int width = string.IsNullOrWhiteSpace(rdpWidth.Text) ? 0 : int.Parse(rdpWidth.Text);
                int height = string.IsNullOrWhiteSpace(rdpHeight.Text) ? 0 : int.Parse(rdpHeight.Text);
                var candidate = original with { Name = name.Text.Trim(), Description = description.Text.Trim(), Protocol = (string)protocol.SelectedItem, Host = selectedHostMode == TemplateFieldMode.Fixed ? host.Text.Trim() : "", Username = selectedUserMode == TemplateFieldMode.Fixed ? user.Text.Trim() : "", Port = selectedPortMode == TemplateFieldMode.Fixed ? portValue : null, HostKeyFingerprint = string.Equals(protocol.SelectedItem?.ToString(), "SSH", StringComparison.OrdinalIgnoreCase) && selectedHostMode == TemplateFieldMode.Fixed ? sshPin.Text.Trim() : "", RdpOptions = new RdpConnectionOptions(rdpDomain.Text.Trim(), width, height, RdpOptionChoices.GetColorDepth(rdpColorDepth.SelectedValue), rdpClipboard.IsChecked == true, rdpDrives.IsChecked == true, rdpPrinters.IsChecked == true, gatewayHost.Text.Trim(), (RdpGatewayUsageMethod)Math.Max(0, gatewayUsage.SelectedIndex), gatewayAuthentication.SelectedValue is RdpGatewayAuthentication gatewayAuth ? gatewayAuth : RdpGatewayAuthentication.Password, audioRedirection.SelectedValue is RdpAudioRedirection audioMode ? audioMode : RdpAudioRedirection.PlayOnClient, redirectMicrophone.IsChecked == true, enableNla.IsChecked == true, useMultipleMonitors.IsChecked == true, gatewayUsername.Text.Trim(), gatewayDomain.Text.Trim(), useConnectionCredentials.IsChecked == true, rdpSmartSizing.IsChecked == true, serverAuthentication.SelectedValue is RdpServerAuthenticationLevel authLevel ? authLevel : RdpServerAuthenticationLevel.Require), SshOptions = new SshConnectionOptions(int.Parse(sshTimeout.Text), int.Parse(sshKeepAlive.Text), sshTerminalType.Text.Trim(), int.Parse(sshColumns.Text), int.Parse(sshRows.Text)), SshOptionsMode = string.Equals(protocol.SelectedItem?.ToString(), "SSH", StringComparison.OrdinalIgnoreCase) ? selectedSshOptionsMode : TemplateFieldMode.Fixed, HostMode = selectedHostMode, UsernameMode = selectedUserMode, PortMode = selectedPortMode, RdpOptionsMode = TemplateFieldMode.Fixed, RdpDomainMode = (TemplateFieldMode)rdpDomainMode.SelectedItem, RdpDisplayMode = (TemplateFieldMode)rdpDisplayMode.SelectedItem, RdpColorDepthMode = (TemplateFieldMode)rdpColorDepthMode.SelectedItem, RdpRedirectionMode = (TemplateFieldMode)rdpRedirectionMode.SelectedItem, RdpGatewayMode = (TemplateFieldMode)rdpGatewayMode.SelectedItem, RdpAudioMode = (TemplateFieldMode)rdpAudioMode.SelectedItem, RdpSecurityMode = (TemplateFieldMode)rdpSecurityMode.SelectedItem };
                LocalTemplateRepository.ValidateAll([candidate]); result = candidate; dialog.Close();
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException) { WayPointMessageDialog.Show(dialog, "Check the template name, field settings, port and optional SSH host-key pin.", "Template settings", MessageBoxButton.OK, MessageBoxImage.Information); }
        };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 10, 24, 18) };
        footer.Children.Add(save);
        var dialogLayout = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        dialogLayout.Children.Add(footer);
        dialogLayout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        dialog.Content = dialogLayout;
        dialog.Loaded += (_, _) => name.Focus();
        ApplyDialogFrame(dialog); dialog.ShowDialog(); return result;
    }
}
