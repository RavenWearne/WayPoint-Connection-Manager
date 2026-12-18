using System.IO;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WayPoint.App;

public partial class MainWindow
{
    private async Task SaveSqlFolderPropertiesAsync(ConnectionNode folder, string name, int? port, string username, RdpConnectionOptions? defaults, SshConnectionOptions? ssh = null, long? expectedGeneration = null)
    {
        long generation = expectedGeneration ?? sqlWorkspaceGeneration.Current;
        if (generation != sqlWorkspaceGeneration.Current) throw new OperationCanceledException("The SQL workspace changed while folder properties were open.");
        var candidate = new ConnectionNode
        {
            Id = folder.Id, SqlConstantId = folder.SqlConstantId, SqlRowVersion = folder.SqlRowVersion?.ToArray(), SqlWorkspaceIdentity = folder.SqlWorkspaceIdentity, SqlOriginalNode = folder,
            Name = name.Trim(), Protocol = "Folder", Host = "", DefaultPort = port,
            DefaultUsername = username.Trim(), Notes = folder.Notes,
            DefaultRdpOptions = defaults, RdpOptions = folder.RdpOptions,
            DefaultSshOptions = ssh, SshOptions = folder.SshOptions,
            InheritPort = folder.InheritPort, InheritUsername = folder.InheritUsername,
            InheritRdpOptions = folder.InheritRdpOptions,
            SqlInheritanceFlags = folder.SqlInheritanceFlags, SqlOriginalInheritanceGroups = folder.SqlOriginalInheritanceGroups,
            SqlInheritPassword = folder.SqlInheritPassword, SqlInheritGatewayPassword = folder.SqlInheritGatewayPassword
        };
        await sqlWorkspaceMutations.ExecuteAsync(generation,
            (writer, cancellationToken) => writer.UpdateAsync(candidate, Environment.UserName, cancellationToken),
            selectId: candidate.Id);
    }

    private void ShowFolderProperties(ConnectionNode folder)
    {
        long sqlDialogGeneration = sqlWorkspaceGeneration.Current;
        viewModel.Selected = viewModel.FindById(folder.Id) ?? folder;
        var dialog = new Window { Owner = this, Title = $"{folder.Name} Properties", Width = 620, Height = 760, MinWidth = 520, MinHeight = 600, WindowStartupLocation = WindowStartupLocation.CenterOwner, WindowStyle = WindowStyle.None, AllowsTransparency = false, ResizeMode = ResizeMode.CanResize, Background = Brushes.Transparent };
        dialog.SourceInitialized += (_, _) => WindowBackdrop.Apply(dialog, dark: !IsLightTheme(), WindowBackdrop.TransientWindowMaterial);
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome { CaptionHeight = 44, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(12), UseAeroCaptionButtons = false });
        var frame = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Effect = (System.Windows.Media.Effects.Effect)FindResource("DialogShadow"), SnapsToDevicePixels = true };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush"); frame.SetResourceReference(Border.BorderBrushProperty, "DialogFrameBrush");
        var root = new DockPanel();
        var header = new Border { Height = 50, Padding = new Thickness(18, 0, 8, 0), BorderThickness = new Thickness(0, 0, 0, 1) };
        header.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        header.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) is not null) return; if (e.ClickCount == 2) dialog.WindowState = dialog.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; else if (e.LeftButton == MouseButtonState.Pressed) dialog.DragMove(); };
        var headerContent = new DockPanel(); var close = new Button { Content = "×", Style = (Style)FindResource("QuietButton") }; AutomationProperties.SetName(close, "Close dialog"); System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true); close.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; dialog.Close(); }; close.Click += (_, _) => dialog.Close(); DockPanel.SetDock(close, Dock.Right); headerContent.Children.Add(close);
        headerContent.Children.Add(new TextBlock { Text = $"{folder.Name}  ·  Folder properties", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        header.Child = headerContent; DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var content = new StackPanel { Margin = new Thickness(22) };
        content.Children.Add(new TextBlock { Text = "Folder defaults", FontSize = 18, FontWeight = FontWeights.SemiBold });
        var description = new TextBlock { Text = "Connections inside this folder inherit these values unless they have their own overrides.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 14) }; description.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); content.Children.Add(description);
        var name = AddSettingField(content, "Folder name", folder.Name);
        var port = AddSettingField(content, "Default port (blank uses each protocol default)", folder.DefaultPort?.ToString() ?? "");
        var username = AddSettingField(content, "Default username", folder.DefaultUsername);
        var useRdpDefaults = new CheckBox { Content = "Provide RDP defaults to connections in this folder", IsChecked = folder.DefaultRdpOptions is not null, Margin = new Thickness(0, 8, 0, 4) };
        content.Children.Add(useRdpDefaults);
        var inheritedRdpOptions = folder.DefaultRdpOptions ?? new RdpConnectionOptions();
        var rdpPanel = new StackPanel { Margin = new Thickness(12, 4, 0, 6), Visibility = useRdpDefaults.IsChecked == true ? Visibility.Visible : Visibility.Collapsed };
        var rdpDomain = AddSettingField(rdpPanel, "Default domain", inheritedRdpOptions.Domain);
        var dimensions = CreateDisplaySizeFields(
            inheritedRdpOptions.DesktopWidth == 0 ? "" : inheritedRdpOptions.DesktopWidth.ToString(),
            inheritedRdpOptions.DesktopHeight == 0 ? "" : inheritedRdpOptions.DesktopHeight.ToString(),
            out var rdpWidth, out var rdpHeight);
        rdpPanel.Children.Add(dimensions);
        var rdpSmartSizing = new CheckBox { Content = "Scale remote image to fit the window", IsChecked = inheritedRdpOptions.SmartSizing, Margin = new Thickness(0, 3, 0, 6) };
        rdpPanel.Children.Add(rdpSmartSizing);
        var rdpDepthLabel = new TextBlock { Text = "Colour depth", Margin = new Thickness(0, 3, 0, 2) };
        AutomationProperties.SetName(rdpDepthLabel, "Colour depth");
        rdpPanel.Children.Add(rdpDepthLabel);
        var rdpDepth = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.ColorDepth, DisplayMemberPath = nameof(RdpChoice<int>.Label), SelectedValuePath = nameof(RdpChoice<int>.Value), SelectedValue = inheritedRdpOptions.ColorDepth, Margin = new Thickness(0, 3, 0, 6) }, "Default RDP colour depth", rdpDepthLabel);
        rdpPanel.Children.Add(rdpDepth);
        var rdpClipboard = new CheckBox { Content = "Clipboard redirection (global setting)", IsChecked = settings.DefaultRdpClipboard, IsEnabled = false, ToolTip = "Controlled by Settings > Connection Defaults for every RDP connection." };
        var rdpDrives = new CheckBox { Content = "Drive redirection", IsChecked = inheritedRdpOptions.RedirectDrives };
        var rdpPrinters = new CheckBox { Content = "Printer redirection", IsChecked = inheritedRdpOptions.RedirectPrinters };
        rdpPanel.Children.Add(rdpClipboard); rdpPanel.Children.Add(rdpDrives); rdpPanel.Children.Add(rdpPrinters);
        rdpPanel.Children.Add(new TextBlock { Text = "RD Gateway", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) });
        var gatewayUsageLabel = new TextBlock { Text = "Gateway usage", Margin = new Thickness(0, 3, 0, 2) };
        AutomationProperties.SetName(gatewayUsageLabel, "Gateway usage");
        var gatewayUsage = NameControl(new ComboBox { ItemsSource = new[] { "Do not use", "Always use", "Detect automatically", "Use Windows default", "Bypass for local addresses" }, SelectedIndex = (int)inheritedRdpOptions.GatewayUsage, Margin = new Thickness(0, 3, 0, 6) }, "Default RDP gateway usage", gatewayUsageLabel);
        rdpPanel.Children.Add(gatewayUsageLabel); rdpPanel.Children.Add(gatewayUsage);
        var gatewayHost = AddSettingField(rdpPanel, "Gateway host", inheritedRdpOptions.GatewayHost);
        var gatewayAuthenticationLabel = new TextBlock { Text = "Gateway authentication", Margin = new Thickness(0, 3, 0, 2) };
        AutomationProperties.SetName(gatewayAuthenticationLabel, "Gateway authentication");
        var gatewayAuthentication = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.GatewayAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpGatewayAuthentication>.Label), SelectedValuePath = nameof(RdpChoice<RdpGatewayAuthentication>.Value), SelectedValue = inheritedRdpOptions.GatewayAuthentication, Margin = new Thickness(0, 3, 0, 6) }, "Default RDP gateway authentication", gatewayAuthenticationLabel);
        rdpPanel.Children.Add(gatewayAuthenticationLabel); rdpPanel.Children.Add(gatewayAuthentication);
        var useConnectionCredentials = new CheckBox { Content = "Use the remote computer credentials", IsChecked = inheritedRdpOptions.UseConnectionCredentials, Margin = new Thickness(0, 4, 0, 6) };
        rdpPanel.Children.Add(useConnectionCredentials);
        var gatewayUsername = AddSettingField(rdpPanel, "Gateway username", inheritedRdpOptions.GatewayUsername);
        var gatewayDomain = AddSettingField(rdpPanel, "Gateway domain", inheritedRdpOptions.GatewayDomain);
        void UpdateFolderGatewayFields()
        {
            gatewayUsername.IsEnabled = gatewayDomain.IsEnabled = useConnectionCredentials.IsChecked != true;
        }
        useConnectionCredentials.Checked += (_, _) => UpdateFolderGatewayFields();
        useConnectionCredentials.Unchecked += (_, _) => UpdateFolderGatewayFields();
        UpdateFolderGatewayFields();
        var audioLabel = new TextBlock { Text = "Audio output", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) };
        AutomationProperties.SetName(audioLabel, "Audio output");
        rdpPanel.Children.Add(audioLabel);
        var audioRedirection = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.AudioRedirection, DisplayMemberPath = nameof(RdpChoice<RdpAudioRedirection>.Label), SelectedValuePath = nameof(RdpChoice<RdpAudioRedirection>.Value), SelectedValue = inheritedRdpOptions.AudioRedirection, Margin = new Thickness(0, 3, 0, 6) }, "Default RDP audio output", audioLabel);
        var redirectMicrophone = new CheckBox { Content = "Redirect microphone", IsChecked = inheritedRdpOptions.RedirectMicrophone };
        rdpPanel.Children.Add(audioRedirection); rdpPanel.Children.Add(redirectMicrophone);
        rdpPanel.Children.Add(new TextBlock { Text = "Security and display", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        var enableNla = new CheckBox { Content = "Network Level Authentication", IsChecked = inheritedRdpOptions.EnableNetworkLevelAuthentication };
        var useMultipleMonitors = new CheckBox { Content = "Use multiple monitors", IsChecked = inheritedRdpOptions.UseMultipleMonitors };
        var serverAuthenticationLabel = new TextBlock { Text = "Server authentication", Margin = new Thickness(0, 3, 0, 2) };
        AutomationProperties.SetName(serverAuthenticationLabel, "Server authentication");
        var serverAuthentication = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.ServerAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpServerAuthenticationLevel>.Label), SelectedValuePath = nameof(RdpChoice<RdpServerAuthenticationLevel>.Value), SelectedValue = inheritedRdpOptions.ServerAuthenticationLevel, Margin = new Thickness(0, 3, 0, 6) }, "Default server authentication", serverAuthenticationLabel);
        rdpPanel.Children.Add(enableNla); rdpPanel.Children.Add(serverAuthenticationLabel); rdpPanel.Children.Add(serverAuthentication); rdpPanel.Children.Add(useMultipleMonitors);
        useRdpDefaults.Checked += (_, _) => rdpPanel.Visibility = Visibility.Visible;
        useRdpDefaults.Unchecked += (_, _) => rdpPanel.Visibility = Visibility.Collapsed;
        content.Children.Add(rdpPanel);
        var useSshDefaults = new CheckBox { Content = "Provide SSH transport and terminal defaults to connections in this folder", IsChecked = folder.DefaultSshOptions is not null, Margin = new Thickness(0, 8, 0, 4) };
        content.Children.Add(useSshDefaults);
        var inheritedSshOptions = folder.DefaultSshOptions ?? new SshConnectionOptions();
        var sshDefaultsPanel = new StackPanel { Margin = new Thickness(12, 4, 0, 6), Visibility = useSshDefaults.IsChecked == true ? Visibility.Visible : Visibility.Collapsed };
        var sshTimeout = AddSettingField(sshDefaultsPanel, "Connection timeout (seconds)", inheritedSshOptions.ConnectionTimeoutSeconds.ToString());
        var sshKeepAlive = AddSettingField(sshDefaultsPanel, "Keep-alive interval (seconds; 0 disables)", inheritedSshOptions.KeepAliveIntervalSeconds.ToString());
        var sshTerminal = AddSettingField(sshDefaultsPanel, "Terminal type", inheritedSshOptions.TerminalType);
        var sshColumns = AddSettingField(sshDefaultsPanel, "Terminal columns", inheritedSshOptions.TerminalColumns.ToString());
        var sshRows = AddSettingField(sshDefaultsPanel, "Terminal rows", inheritedSshOptions.TerminalRows.ToString());
        useSshDefaults.Checked += (_, _) => sshDefaultsPanel.Visibility = Visibility.Visible;
        useSshDefaults.Unchecked += (_, _) => sshDefaultsPanel.Visibility = Visibility.Collapsed;
        content.Children.Add(sshDefaultsPanel);
        var path = new TextBlock { Text = "Path: " + viewModel.GetFolderPath(folder.Id), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12) }; path.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); content.Children.Add(path);
        bool dirty = false, saved = false, saving = false;
        name.TextChanged += (_, _) => dirty = true; port.TextChanged += (_, _) => dirty = true; username.TextChanged += (_, _) => dirty = true;
        rdpDomain.TextChanged += (_, _) => dirty = true; rdpWidth.TextChanged += (_, _) => dirty = true; rdpHeight.TextChanged += (_, _) => dirty = true;
        useRdpDefaults.Checked += (_, _) => dirty = true; useRdpDefaults.Unchecked += (_, _) => dirty = true;
        useSshDefaults.Checked += (_, _) => dirty = true; useSshDefaults.Unchecked += (_, _) => dirty = true;
        foreach (var field in new[] { sshTimeout, sshKeepAlive, sshTerminal, sshColumns, sshRows }) field.TextChanged += (_, _) => dirty = true;
        rdpDepth.SelectionChanged += (_, _) => dirty = true; rdpClipboard.Checked += (_, _) => dirty = true; rdpClipboard.Unchecked += (_, _) => dirty = true;
        rdpDrives.Checked += (_, _) => dirty = true; rdpDrives.Unchecked += (_, _) => dirty = true; rdpPrinters.Checked += (_, _) => dirty = true; rdpPrinters.Unchecked += (_, _) => dirty = true;
        gatewayUsage.SelectionChanged += (_, _) => dirty = true; gatewayHost.TextChanged += (_, _) => dirty = true; gatewayAuthentication.SelectionChanged += (_, _) => dirty = true; gatewayUsername.TextChanged += (_, _) => dirty = true; gatewayDomain.TextChanged += (_, _) => dirty = true; useConnectionCredentials.Checked += (_, _) => dirty = true; useConnectionCredentials.Unchecked += (_, _) => dirty = true; audioRedirection.SelectionChanged += (_, _) => dirty = true;
        serverAuthentication.SelectionChanged += (_, _) => dirty = true;
        redirectMicrophone.Checked += (_, _) => dirty = true; redirectMicrophone.Unchecked += (_, _) => dirty = true; enableNla.Checked += (_, _) => dirty = true; enableNla.Unchecked += (_, _) => dirty = true;
        useMultipleMonitors.Checked += (_, _) => dirty = true; useMultipleMonitors.Unchecked += (_, _) => dirty = true;
        rdpSmartSizing.Checked += (_, _) => dirty = true; rdpSmartSizing.Unchecked += (_, _) => dirty = true;
        dialog.Closing += (_, e) =>
        {
            if (saving)
            {
                e.Cancel = true;
                WayPointMessageDialog.Show(dialog, "A save is still running. Wait for it to finish before closing this window.", "Save in progress", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!dirty || saved) return;
            e.Cancel = WayPointMessageDialog.Show(dialog, "Discard your unsaved folder changes?", "Unsaved changes", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(18, 10, 18, 14) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0) }; cancel.Click += (_, _) => dialog.Close();
        var save = new Button { Content = "Save changes", IsDefault = true, MinWidth = 115, MinHeight = 34, Style = (Style)FindResource("PrimaryButton") };
        save.Click += async (_, _) =>
        {
            try
            {
                if (sqlDialogGeneration != sqlWorkspaceGeneration.Current)
                {
                    WayPointMessageDialog.Show(dialog, "The active workspace changed while these properties were open. Reopen the properties in the current workspace before saving.", "Workspace changed", MessageBoxButton.OK, MessageBoxImage.Information);
                    dialog.Close();
                    return;
                }
                int? value = string.IsNullOrWhiteSpace(port.Text) ? null : int.Parse(port.Text);
                int width = string.IsNullOrWhiteSpace(rdpWidth.Text) ? 0 : int.Parse(rdpWidth.Text);
                int height = string.IsNullOrWhiteSpace(rdpHeight.Text) ? 0 : int.Parse(rdpHeight.Text);
                RdpConnectionOptions? options = useRdpDefaults.IsChecked == true
                    ? new RdpConnectionOptions(rdpDomain.Text.Trim(), width, height, RdpOptionChoices.GetColorDepth(rdpDepth.SelectedValue),
                        rdpClipboard.IsChecked == true, rdpDrives.IsChecked == true, rdpPrinters.IsChecked == true, gatewayHost.Text.Trim(),
                        (RdpGatewayUsageMethod)Math.Max(0, gatewayUsage.SelectedIndex),
                        gatewayAuthentication.SelectedValue is RdpGatewayAuthentication gatewayAuth ? gatewayAuth : RdpGatewayAuthentication.Password,
                        audioRedirection.SelectedValue is RdpAudioRedirection audioMode ? audioMode : RdpAudioRedirection.PlayOnClient,
                        redirectMicrophone.IsChecked == true, enableNla.IsChecked == true, useMultipleMonitors.IsChecked == true,
                        gatewayUsername.Text.Trim(), gatewayDomain.Text.Trim(), useConnectionCredentials.IsChecked == true, rdpSmartSizing.IsChecked == true,
                        serverAuthentication.SelectedValue is RdpServerAuthenticationLevel serverAuth ? serverAuth : RdpServerAuthenticationLevel.Require)
                    : null;
                SshConnectionOptions? ssh = useSshDefaults.IsChecked == true
                    ? new SshConnectionOptions(int.Parse(sshTimeout.Text), int.Parse(sshKeepAlive.Text), sshTerminal.Text.Trim(), int.Parse(sshColumns.Text), int.Parse(sshRows.Text))
                    : null;
                viewModel.Selected = viewModel.FindById(folder.Id) ?? throw new ArgumentException("The folder no longer exists.");
                if (viewModel.IsSqlWorkspace)
                {
                    saving = true;
                    save.IsEnabled = false;
                    cancel.IsEnabled = false;
                    await SaveSqlFolderPropertiesAsync(folder, name.Text, value, username.Text, options, ssh, sqlDialogGeneration);
                    saving = false;
                }
                else
                {
                    viewModel.UpdateSelectedFolder(name.Text, value, username.Text, options, ssh, clearSshDefaults: useSshDefaults.IsChecked != true);
                }
                saved = true;
                dialog.Close();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or OverflowException or SqlException or DBConcurrencyException or InvalidOperationException or InvalidDataException or TimeoutException)
            {
                if (folder.SqlWorkspaceIdentity is not null && (ex is TimeoutException or SqlException or IOException))
                    SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL folder update", ex, sqlDialogGeneration, dialog);
                else
                    WayPointMessageDialog.Show(dialog, ex.Message, "Check folder properties", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                if (folder.SqlWorkspaceIdentity is not null)
                    SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL folder update", ex, sqlDialogGeneration, dialog);
                else
                {
                    DiagnosticLog.Write("Folder property save failed", ex);
                    WayPointMessageDialog.Show(dialog, "WayPoint could not save the folder properties. The dialog is still open so you can review the values and try again.", "Folder update failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            finally
            {
                saving = false;
                if (dialog.IsVisible) save.IsEnabled = cancel.IsEnabled = true;
            }
        };
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "PanelBrush"); footer.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); footer.Child = buttons;
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var clippedFrame = new Border { CornerRadius = new CornerRadius(11), ClipToBounds = true, Child = root };
        clippedFrame.SetResourceReference(Border.BackgroundProperty, "BackgroundBrush");
        frame.Child = clippedFrame; dialog.Content = frame; dialog.ShowDialog();
    }

    private void ShowConnectionProperties(ConnectionNode node, Func<ConnectionNode, Task>? saveSql = null)
    {
        long sqlDialogGeneration = sqlWorkspaceGeneration.Current;
        viewModel.Selected = viewModel.FindById(node.Id) ?? node;
        var dialog = new Window
        {
            Title = $"{node.Name} Properties", Owner = this, Width = 720, Height = 520,
            MinWidth = 620, MinHeight = 480, ResizeMode = ResizeMode.CanResize,
            WindowStyle = WindowStyle.None, AllowsTransparency = false, Background = Brushes.Transparent,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 48, ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(12), UseAeroCaptionButtons = false
        });
        dialog.SourceInitialized += (_, _) => WindowBackdrop.Apply(dialog, dark: !IsLightTheme(), WindowBackdrop.TransientWindowMaterial);

        var frame = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Effect = (System.Windows.Media.Effects.Effect)FindResource("DialogShadow"), SnapsToDevicePixels = true };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "DialogFrameBrush");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(64) });

        var titleBar = new Border
        {
            Background = (Brush)FindResource("PanelBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 0, 18, 0)
        };
        titleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) != null) return;
            if (e.ClickCount == 2) dialog.WindowState = dialog.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else if (e.LeftButton == MouseButtonState.Pressed) dialog.DragMove();
        };
        var titleDock = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = $"{node.Name}  ·  Properties", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var close = new Button { Content = "×", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(14, 4, 14, 4) };
        AutomationProperties.SetName(close, "Close dialog");
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        close.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; dialog.Close(); };
        close.Click += (_, _) => dialog.Close();
        DockPanel.SetDock(close, Dock.Right); titleDock.Children.Add(close); titleDock.Children.Add(title); titleBar.Child = titleDock;
        Grid.SetRow(titleBar, 0); root.Children.Add(titleBar);

        var tabs = new TabControl { Margin = new Thickness(18, 14, 18, 10), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        var name = new TextBox { Text = node.Name };
        var protocol = new ComboBox { ItemsSource = new[] { "RDP", "SSH", "HTTPS", "HTTP", "VNC", "Telnet" }, SelectedItem = node.Protocol };
        var host = new TextBox { Text = node.Host };
        // Display the effective values even when only some RDP fields inherit.
        var rdpOptions = viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions;
        var rdpDomain = new TextBox { Text = rdpOptions.Domain };
        var rdpWidth = new TextBox { Text = rdpOptions.DesktopWidth == 0 ? "" : rdpOptions.DesktopWidth.ToString() };
        var rdpHeight = new TextBox { Text = rdpOptions.DesktopHeight == 0 ? "" : rdpOptions.DesktopHeight.ToString() };
        var rdpColorDepth = new ComboBox { ItemsSource = RdpOptionChoices.ColorDepth, DisplayMemberPath = nameof(RdpChoice<int>.Label), SelectedValuePath = nameof(RdpChoice<int>.Value), SelectedValue = rdpOptions.ColorDepth };
        var redirectClipboard = new CheckBox { Content = "Clipboard redirection (global setting)", IsChecked = settings.DefaultRdpClipboard, IsEnabled = false, ToolTip = "Controlled by Settings > Connection Defaults for every RDP connection." };
        var redirectDrives = new CheckBox { Content = "Local drives", IsChecked = rdpOptions.RedirectDrives };
        var redirectPrinters = new CheckBox { Content = "Printers", IsChecked = rdpOptions.RedirectPrinters };
        var gatewayUsage = new ComboBox { ItemsSource = new[] { "Do not use", "Always use", "Detect automatically", "Use Windows default", "Bypass for local addresses" }, SelectedIndex = (int)rdpOptions.GatewayUsage };
        var gatewayHost = new TextBox { Text = rdpOptions.GatewayHost, ToolTip = "RD Gateway hostname" };
        var gatewayAuthentication = new ComboBox { ItemsSource = RdpOptionChoices.GatewayAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpGatewayAuthentication>.Label), SelectedValuePath = nameof(RdpChoice<RdpGatewayAuthentication>.Value), SelectedValue = rdpOptions.GatewayAuthentication };
        var gatewayUsername = new TextBox { Text = rdpOptions.GatewayUsername };
        var gatewayDomain = new TextBox { Text = rdpOptions.GatewayDomain };
        var useConnectionCredentials = new CheckBox { Content = "Use the remote computer credentials", IsChecked = rdpOptions.UseConnectionCredentials };
        var audioRedirection = new ComboBox { ItemsSource = RdpOptionChoices.AudioRedirection, DisplayMemberPath = nameof(RdpChoice<RdpAudioRedirection>.Label), SelectedValuePath = nameof(RdpChoice<RdpAudioRedirection>.Value), SelectedValue = rdpOptions.AudioRedirection };
        var redirectMicrophone = new CheckBox { Content = "Redirect microphone", IsChecked = rdpOptions.RedirectMicrophone };
        var enableNla = new CheckBox { Content = "Network Level Authentication", IsChecked = rdpOptions.EnableNetworkLevelAuthentication };
        var serverAuthentication = new ComboBox { ItemsSource = RdpOptionChoices.ServerAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpServerAuthenticationLevel>.Label), SelectedValuePath = nameof(RdpChoice<RdpServerAuthenticationLevel>.Value), SelectedValue = rdpOptions.ServerAuthenticationLevel };
        var useMultipleMonitors = new CheckBox { Content = "Use multiple monitors", IsChecked = rdpOptions.UseMultipleMonitors };
        var smartSizing = new CheckBox { Content = "Scale remote image to fit the window", IsChecked = rdpOptions.SmartSizing };
        var effective = viewModel.GetEffectiveSettings(node.Id);
        var port = new TextBox { Text = node.Port?.ToString(), ToolTip = $"Effective port: {effective?.Port}" };
        var username = new TextBox { Text = node.Username, ToolTip = $"Inherited username: {effective?.Username}" };
        var hostKey = new TextBox
        {
            Text = node.HostKeyFingerprint, ToolTip = "Optional explicit SHA-256 pin. Leave blank to use first-use trust and the Windows user's OpenSSH known_hosts file."
        };
        var sshSettings = viewModel.GetEffectiveSshOptions(node.Id) ?? node.SshOptions;
        var inheritSshOptions = new CheckBox { Content = "Inherit SSH settings from the nearest folder", IsChecked = node.InheritSshOptions, Margin = new Thickness(0, 0, 0, 8) };
        var sshTimeout = new TextBox { Text = sshSettings.ConnectionTimeoutSeconds.ToString() };
        var sshKeepAlive = new TextBox { Text = sshSettings.KeepAliveIntervalSeconds.ToString(), ToolTip = "Set to 0 to disable keep-alive packets." };
        var sshTerminalType = new TextBox { Text = sshSettings.TerminalType };
        var sshColumns = new TextBox { Text = sshSettings.TerminalColumns.ToString() };
        var sshRows = new TextBox { Text = sshSettings.TerminalRows.ToString() };
        var sshSettingsFields = new FrameworkElement[] { sshTimeout, sshKeepAlive, sshTerminalType, sshColumns, sshRows };
        var sshSettingsLabels = new List<TextBlock>();
        var notes = new TextBox
        {
            Text = node.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        foreach (TextBox field in new[]
        {
            name, host, rdpDomain, rdpWidth, rdpHeight, gatewayHost, gatewayUsername, gatewayDomain,
            port, username, hostKey, sshTimeout, sshKeepAlive, sshTerminalType, sshColumns, sshRows, notes
        })
        {
            field.TextAlignment = TextAlignment.Left;
            field.HorizontalContentAlignment = HorizontalAlignment.Left;
            field.Padding = new Thickness(6, 4, 6, 4);
        }
        notes.VerticalContentAlignment = VerticalAlignment.Top;
        bool dirty = false;
        bool saved = false;
        bool saving = false;
        name.TextChanged += (_, _) => dirty = true;
        host.TextChanged += (_, _) => dirty = true;
        port.TextChanged += (_, _) => dirty = true;
        username.TextChanged += (_, _) => dirty = true;
        hostKey.TextChanged += (_, _) => dirty = true;
        inheritSshOptions.Checked += (_, _) => dirty = true; inheritSshOptions.Unchecked += (_, _) => dirty = true;
        foreach (var field in sshSettingsFields.OfType<TextBox>()) field.TextChanged += (_, _) => dirty = true;
        notes.TextChanged += (_, _) => dirty = true;
        rdpWidth.TextChanged += (_, _) => dirty = true;
        rdpDomain.TextChanged += (_, _) => dirty = true;
        rdpHeight.TextChanged += (_, _) => dirty = true;
        gatewayUsage.SelectionChanged += (_, _) => dirty = true; gatewayHost.TextChanged += (_, _) => dirty = true; gatewayAuthentication.SelectionChanged += (_, _) => dirty = true; gatewayUsername.TextChanged += (_, _) => dirty = true; gatewayDomain.TextChanged += (_, _) => dirty = true; useConnectionCredentials.Checked += (_, _) => dirty = true; useConnectionCredentials.Unchecked += (_, _) => dirty = true; audioRedirection.SelectionChanged += (_, _) => dirty = true; serverAuthentication.SelectionChanged += (_, _) => dirty = true;
        redirectMicrophone.Checked += (_, _) => dirty = true; redirectMicrophone.Unchecked += (_, _) => dirty = true; enableNla.Checked += (_, _) => dirty = true; enableNla.Unchecked += (_, _) => dirty = true;
        useMultipleMonitors.Checked += (_, _) => dirty = true; useMultipleMonitors.Unchecked += (_, _) => dirty = true;
        smartSizing.Checked += (_, _) => dirty = true; smartSizing.Unchecked += (_, _) => dirty = true;
        rdpColorDepth.SelectionChanged += (_, _) => dirty = true;
        redirectClipboard.Checked += (_, _) => dirty = true; redirectClipboard.Unchecked += (_, _) => dirty = true;
        redirectDrives.Checked += (_, _) => dirty = true; redirectDrives.Unchecked += (_, _) => dirty = true;
        redirectPrinters.Checked += (_, _) => dirty = true; redirectPrinters.Unchecked += (_, _) => dirty = true;
        protocol.SelectionChanged += (_, _) => dirty = true;
        var inheritDomain = new CheckBox { Content = "Inherit domain", IsChecked = node.InheritRdpOptions || node.InheritRdpDomain };
        var inheritDisplay = new CheckBox { Content = "Inherit display size", IsChecked = node.InheritRdpOptions || node.InheritRdpDisplay };
        var inheritDepth = new CheckBox { Content = "Inherit colour depth", IsChecked = node.InheritRdpOptions || node.InheritRdpColorDepth };
        var inheritRedirection = new CheckBox { Content = "Inherit redirection", IsChecked = node.InheritRdpOptions || node.InheritRdpRedirection };
        var inheritGateway = new CheckBox { Content = "Inherit gateway", IsChecked = node.InheritRdpOptions || node.InheritRdpGateway };
        var inheritAudioOutput = new CheckBox { Content = "Inherit audio output", IsChecked = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpAudioOutput };
        var inheritMicrophone = new CheckBox { Content = "Inherit microphone redirection", IsChecked = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpMicrophone };
        var inheritSecurity = new CheckBox { Content = "Inherit security and monitor settings", IsChecked = node.InheritRdpOptions || node.InheritRdpSecurity };
        var rdpInheritancePanel = new StackPanel { Margin = new Thickness(14, 12, 14, 0) };
        rdpInheritancePanel.Children.Add(new TextBlock { Text = "Inherit individual groups from the nearest folder", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 4) });
        foreach (var inheritanceOption in new[] { inheritDomain, inheritDisplay, inheritDepth, inheritRedirection, inheritGateway, inheritAudioOutput, inheritMicrophone, inheritSecurity })
        {
            inheritanceOption.Checked += (_, _) => dirty = true;
            inheritanceOption.Unchecked += (_, _) => dirty = true;
            rdpInheritancePanel.Children.Add(inheritanceOption);
        }
        void UpdateRdpInheritanceControls()
        {
            rdpDomain.IsEnabled = inheritDomain.IsChecked != true;
            rdpWidth.IsEnabled = rdpHeight.IsEnabled = useMultipleMonitors.IsEnabled = smartSizing.IsEnabled = inheritDisplay.IsChecked != true;
            rdpColorDepth.IsEnabled = inheritDepth.IsChecked != true;
            redirectClipboard.IsEnabled = false;
            redirectDrives.IsEnabled = redirectPrinters.IsEnabled = inheritRedirection.IsChecked != true;
            bool gatewayEditable = inheritGateway.IsChecked != true;
            gatewayUsage.IsEnabled = gatewayHost.IsEnabled = gatewayAuthentication.IsEnabled = useConnectionCredentials.IsEnabled = gatewayEditable;
            gatewayUsername.IsEnabled = gatewayDomain.IsEnabled = gatewayEditable && useConnectionCredentials.IsChecked != true;
            audioRedirection.IsEnabled = inheritAudioOutput.IsChecked != true;
            redirectMicrophone.IsEnabled = inheritMicrophone.IsChecked != true;
            enableNla.IsEnabled = serverAuthentication.IsEnabled = inheritSecurity.IsChecked != true;
        }
        foreach (var inheritanceOption in new[] { inheritDomain, inheritDisplay, inheritDepth, inheritRedirection, inheritGateway, inheritAudioOutput, inheritMicrophone, inheritSecurity })
        {
            inheritanceOption.Checked += (_, _) => UpdateRdpInheritanceControls();
            inheritanceOption.Unchecked += (_, _) => UpdateRdpInheritanceControls();
        }
        useConnectionCredentials.Checked += (_, _) => UpdateRdpInheritanceControls();
        useConnectionCredentials.Unchecked += (_, _) => UpdateRdpInheritanceControls();
        UpdateRdpInheritanceControls();
        dialog.Closing += (_, e) =>
        {
            if (saving)
            {
                e.Cancel = true;
                WayPointMessageDialog.Show(dialog, "A save is still running. Wait for it to finish before closing this window.", "Save in progress", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (saved || !dirty) return;
            e.Cancel = WayPointMessageDialog.Show(dialog, "Discard your unsaved connection changes?", "Unsaved changes", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes;
        };
        var folderPath = new TextBlock
        {
            Text = viewModel.GetFolderPath(node.Id), Foreground = (Brush)FindResource("MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var general = CreatePropertiesGrid();
        AddPropertyField(general, 0, "Name", name);
        AddPropertyField(general, 1, "Protocol", protocol);
        AddPropertyField(general, 2, "Hostname", host);
        AddPropertyField(general, 3, "Folder", folderPath);
        tabs.Items.Add(new TabItem { Header = "General", Content = general });

        var connection = CreatePropertiesGrid();
        AddPropertyField(connection, 0, "Port override", port);
        AddPropertyField(connection, 1, "Username override", username);
        connection.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var inheritance = new TextBlock
        {
            Text = $"Blank values inherit folder defaults. Effective values: port {effective?.Port}, user {effective?.Username ?? "(not set)"}.",
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 12, 0, 0)
        };
        Grid.SetRow(inheritance, 2); Grid.SetColumnSpan(inheritance, 2); connection.Children.Add(inheritance);
        tabs.Items.Add(new TabItem { Header = "Connection", Content = connection });

        var rdp = new Grid { Margin = new Thickness(14) };
        rdp.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        rdp.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void AddRdpField(int row, string label, FrameworkElement control)
        {
            rdp.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 12, 6) };
            AutomationProperties.SetName(caption, label);
            AutomationProperties.SetName(control, label);
            AutomationProperties.SetLabeledBy(control, caption);
            Grid.SetRow(caption, row); rdp.Children.Add(caption); Grid.SetRow(control, row); Grid.SetColumn(control, 1); control.Margin = new Thickness(0, 4, 0, 4); rdp.Children.Add(control);
        }
        AddRdpField(0, "Domain", rdpDomain); AddRdpField(1, "Desktop width", rdpWidth); AddRdpField(2, "Desktop height", rdpHeight); AddRdpField(3, "Colour depth", rdpColorDepth);
        AddRdpField(4, "Redirect", new StackPanel { Children = { redirectClipboard, redirectDrives, redirectPrinters } });
        AddRdpField(5, "Gateway usage", gatewayUsage); AddRdpField(6, "Gateway host", gatewayHost); AddRdpField(7, "Gateway authentication", gatewayAuthentication);
        var gatewayUsernameLabel = new TextBlock { Text = "Username" };
        var gatewayDomainLabel = new TextBlock { Text = "Domain" };
        AutomationProperties.SetName(gatewayUsername, "Gateway username");
        AutomationProperties.SetLabeledBy(gatewayUsername, gatewayUsernameLabel);
        AutomationProperties.SetName(gatewayDomain, "Gateway domain");
        AutomationProperties.SetLabeledBy(gatewayDomain, gatewayDomainLabel);
        AddRdpField(8, "Gateway credentials", new StackPanel { Children = { useConnectionCredentials, gatewayUsernameLabel, gatewayUsername, gatewayDomainLabel, gatewayDomain } });
        AddRdpField(9, "Audio output", audioRedirection); AddRdpField(10, "Microphone", redirectMicrophone); AddRdpField(11, "Network authentication", enableNla); AddRdpField(12, "Server authentication", serverAuthentication); AddRdpField(13, "Display", new StackPanel { Children = { useMultipleMonitors, smartSizing } });
        var rdpDescription = new TextBlock { Text = "Blank dimensions use the embedded client size. A separate gateway password can be saved independently in Windows Credential Manager.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 12, 0, 0) };
        rdp.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); Grid.SetRow(rdpDescription, 14); Grid.SetColumnSpan(rdpDescription, 2); rdp.Children.Add(rdpDescription);
        var rdpContent = new DockPanel();
        DockPanel.SetDock(rdpInheritancePanel, Dock.Top); rdpContent.Children.Add(rdpInheritancePanel); rdpContent.Children.Add(rdp);
        var rdpTab = new TabItem
        {
            Header = "RDP",
            Content = new ScrollViewer { Content = rdpContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            Visibility = Equals(node.Protocol, "RDP") ? Visibility.Visible : Visibility.Collapsed
        };
        tabs.Items.Add(rdpTab);
        protocol.SelectionChanged += (_, _) => rdpTab.Visibility = Equals(protocol.SelectedItem, "RDP") ? Visibility.Visible : Visibility.Collapsed;

        var security = new StackPanel { Margin = new Thickness(14) };
        var sshHeader = new TextBlock { Text = "SSH host verification", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        var sshDescription = new TextBlock
        {
            Text = "On first connect, WayPoint shows the server's SHA-256 fingerprint and offers to save the key in this Windows user's OpenSSH known_hosts file. Later connections verify it automatically; changed or revoked keys are blocked. An explicit pin can be entered here if required.",
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 8)
        };
        security.Children.Add(sshHeader); security.Children.Add(sshDescription);
        security.Children.Add(inheritSshOptions);
        var hostKeyLabel = new TextBlock { Text = "Optional explicit SHA-256 pin", Margin = new Thickness(0, 4, 0, 5) };
        AutomationProperties.SetName(hostKeyLabel, "Optional explicit SHA-256 pin");
        AutomationProperties.SetName(hostKey, "Optional explicit SHA-256 pin; leave blank for first-use trust");
        AutomationProperties.SetLabeledBy(hostKey, hostKeyLabel);
        security.Children.Add(hostKeyLabel);
        security.Children.Add(hostKey);
        var sshOptionsHeader = new TextBlock { Text = "Transport and terminal", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) };
        var sshOptionsDescription = new TextBlock { Text = "These non-secret settings control connection timeout, keep-alive traffic and the initial shell size.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 6) };
        security.Children.Add(sshOptionsHeader); security.Children.Add(sshOptionsDescription);
        foreach (var field in new (string Label, TextBox Input)[]
        {
            ("Connection timeout (seconds)", sshTimeout), ("Keep-alive interval (seconds; 0 disables)", sshKeepAlive),
            ("Terminal type", sshTerminalType), ("Terminal columns", sshColumns), ("Terminal rows", sshRows)
        })
        {
            var label = new TextBlock { Text = field.Label, Margin = new Thickness(0, 5, 0, 3) };
            AutomationProperties.SetName(label, field.Label);
            AutomationProperties.SetName(field.Input, field.Label);
            AutomationProperties.SetLabeledBy(field.Input, label);
            sshSettingsLabels.Add(label);
            security.Children.Add(label);
            security.Children.Add(field.Input);
        }
        var credentialStatus = new TextBlock { Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 16, 0, 6) };
        var forgetCredential = new Button { Content = "Forget saved credential", HorizontalAlignment = HorizontalAlignment.Left };
        forgetCredential.Click += (_, _) =>
        {
            try
            {
                WindowsCredentialStore.Delete(node, effective?.Port, rdpOptions);
                forgetCredential.IsEnabled = false;
                credentialStatus.Text = "Saved Windows credential removed.";
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
            {
                DiagnosticLog.Write("Credential deletion failed", ex); credentialStatus.Text = "Could not remove the saved credential.";
            }
        };
        security.Children.Add(credentialStatus); security.Children.Add(forgetCredential);
        void UpdateSecurityVisibility()
        {
            bool isSsh = Equals(protocol.SelectedItem, "SSH");
            bool isRemote = isSsh || Equals(protocol.SelectedItem, "RDP");
            sshHeader.Visibility = sshDescription.Visibility = hostKeyLabel.Visibility = hostKey.Visibility = isSsh ? Visibility.Visible : Visibility.Collapsed;
            inheritSshOptions.Visibility = isSsh ? Visibility.Visible : Visibility.Collapsed;
            sshOptionsHeader.Visibility = sshOptionsDescription.Visibility = isSsh ? Visibility.Visible : Visibility.Collapsed;
            foreach (var field in sshSettingsFields) field.Visibility = isSsh ? Visibility.Visible : Visibility.Collapsed;
            foreach (var label in sshSettingsLabels) label.Visibility = isSsh ? Visibility.Visible : Visibility.Collapsed;
            credentialStatus.Visibility = forgetCredential.Visibility = isRemote ? Visibility.Visible : Visibility.Collapsed;
        }
        protocol.SelectionChanged += (_, _) => UpdateSecurityVisibility();
        UpdateSecurityVisibility();
        try
        {
            bool hasCredential = WindowsCredentialStore.Read(node, effective?.Port, rdpOptions) is not null;
            forgetCredential.IsEnabled = hasCredential;
            credentialStatus.Text = hasCredential
                ? "A credential is saved in Windows Credential Manager."
                : "No saved credential in Windows Credential Manager.";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidDataException or InvalidOperationException)
        {
            forgetCredential.IsEnabled = true;
            DiagnosticLog.Write("Credential status lookup failed", ex); credentialStatus.Text = "Credential status is unavailable.";
        }
        tabs.Items.Add(new TabItem { Header = "Security", Content = new ScrollViewer { Content = security, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } });

        var notesTab = new Grid { Margin = new Thickness(14) };
        notesTab.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        notesTab.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var notesLabel = new TextBlock { Text = "Notes / Description", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(notesLabel, "Notes / Description");
        AutomationProperties.SetName(notes, "Notes / Description");
        AutomationProperties.SetLabeledBy(notes, notesLabel);
        notesTab.Children.Add(notesLabel);
        Grid.SetRow(notes, 1); notesTab.Children.Add(notes);
        tabs.Items.Add(new TabItem { Header = "Notes", Content = notesTab });
        Grid.SetRow(tabs, 1); root.Children.Add(tabs);

        var footer = new Border
        {
            Background = (Brush)FindResource("PanelBrush"), BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(18, 0, 18, 0)
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => dialog.Close();
        var save = new Button { Content = "Save changes", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), MinWidth = 115 };
        save.Click += async (_, _) =>
        {
            try
            {
                if (sqlDialogGeneration != sqlWorkspaceGeneration.Current)
                {
                    WayPointMessageDialog.Show(dialog, "The active workspace changed while these properties were open. Reopen the properties in the current workspace before saving.", "Workspace changed", MessageBoxButton.OK, MessageBoxImage.Information);
                    dialog.Close();
                    return;
                }
                int? portValue = string.IsNullOrWhiteSpace(port.Text) ? null : int.Parse(port.Text);
                int dimensionWidth = string.IsNullOrWhiteSpace(rdpWidth.Text) ? 0 : int.Parse(rdpWidth.Text);
                int dimensionHeight = string.IsNullOrWhiteSpace(rdpHeight.Text) ? 0 : int.Parse(rdpHeight.Text);
                var rdpSettings = new RdpConnectionOptions(rdpDomain.Text.Trim(), dimensionWidth, dimensionHeight, RdpOptionChoices.GetColorDepth(rdpColorDepth.SelectedValue), redirectClipboard.IsChecked == true, redirectDrives.IsChecked == true, redirectPrinters.IsChecked == true, gatewayHost.Text.Trim(), (RdpGatewayUsageMethod)Math.Max(0, gatewayUsage.SelectedIndex), gatewayAuthentication.SelectedValue is RdpGatewayAuthentication gatewayAuth ? gatewayAuth : RdpGatewayAuthentication.Password, audioRedirection.SelectedValue is RdpAudioRedirection audioMode ? audioMode : RdpAudioRedirection.PlayOnClient, redirectMicrophone.IsChecked == true, enableNla.IsChecked == true, useMultipleMonitors.IsChecked == true, gatewayUsername.Text.Trim(), gatewayDomain.Text.Trim(), useConnectionCredentials.IsChecked == true, smartSizing.IsChecked == true, serverAuthentication.SelectedValue is RdpServerAuthenticationLevel authLevel ? authLevel : RdpServerAuthenticationLevel.Require);
                var sshConnectionSettings = new SshConnectionOptions(int.Parse(sshTimeout.Text), int.Parse(sshKeepAlive.Text), sshTerminalType.Text.Trim(), int.Parse(sshColumns.Text), int.Parse(sshRows.Text));
                if (saveSql is not null)
                {
                    var candidate = new ConnectionNode
                    {
                        Id = node.Id, SqlConstantId = node.SqlConstantId, SqlRowVersion = node.SqlRowVersion?.ToArray(), SqlWorkspaceIdentity = node.SqlWorkspaceIdentity, SqlOriginalNode = node,
                        Name = name.Text.Trim(), Protocol = protocol.SelectedItem as string ?? node.Protocol, Host = host.Text.Trim(),
                        Port = portValue, Username = username.Text.Trim(), HostKeyFingerprint = hostKey.Text.Trim(), Notes = notes.Text,
                        RdpOptions = rdpSettings, SshOptions = sshConnectionSettings,
                        InheritPort = node.InheritPort, InheritUsername = node.InheritUsername,
                        InheritRdpDomain = inheritDomain.IsChecked == true, InheritRdpDisplay = inheritDisplay.IsChecked == true,
                        InheritRdpColorDepth = inheritDepth.IsChecked == true, InheritRdpRedirection = inheritRedirection.IsChecked == true,
                        InheritRdpGateway = inheritGateway.IsChecked == true,
                        InheritRdpAudioOutput = inheritAudioOutput.IsChecked == true,
                        InheritRdpMicrophone = inheritMicrophone.IsChecked == true,
                        InheritRdpAudio = false,
                        InheritRdpSecurity = inheritSecurity.IsChecked == true, InheritSshOptions = inheritSshOptions.IsChecked == true,
                        // This is only a legacy all-groups shorthand. Derive it from
                        // the submitted group choices so clearing one group is not
                        // overridden by the stale value on the original SQL snapshot.
                        InheritRdpOptions = inheritDomain.IsChecked == true && inheritDisplay.IsChecked == true &&
                            inheritDepth.IsChecked == true && inheritRedirection.IsChecked == true && inheritGateway.IsChecked == true &&
                            inheritAudioOutput.IsChecked == true && inheritMicrophone.IsChecked == true && inheritSecurity.IsChecked == true,
                        SqlInheritanceFlags = node.SqlInheritanceFlags, SqlOriginalInheritanceGroups = node.SqlOriginalInheritanceGroups,
                        SqlInheritPassword = node.SqlInheritPassword, SqlInheritGatewayPassword = node.SqlInheritGatewayPassword
                    };
                    saving = true;
                    save.IsEnabled = false;
                    cancel.IsEnabled = false;
                    await saveSql(candidate);
                    saving = false;
                    saved = true;
                    dialog.Close();
                    return;
                }
                viewModel.Selected = viewModel.FindById(node.Id) ?? node;
                viewModel.UpdateSelected(name.Text, protocol.SelectedItem as string ?? node.Protocol, host.Text, portValue, username.Text, hostKey.Text, rdpSettings,
                    inheritRdpDomain: inheritDomain.IsChecked == true, inheritRdpDisplay: inheritDisplay.IsChecked == true,
                    inheritRdpColorDepth: inheritDepth.IsChecked == true, inheritRdpRedirection: inheritRedirection.IsChecked == true,
                    inheritRdpGateway: inheritGateway.IsChecked == true,
                    inheritRdpAudioOutput: inheritAudioOutput.IsChecked == true,
                    inheritRdpMicrophone: inheritMicrophone.IsChecked == true,
                    inheritRdpSecurity: inheritSecurity.IsChecked == true, sshOptions: sshConnectionSettings,
                    inheritSshOptions: inheritSshOptions.IsChecked == true);
                viewModel.DetailNotes = notes.Text;
                saved = true;
                dialog.Close();
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                WayPointMessageDialog.Show(dialog, ex.Message, "Check connection properties", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) when (ex is SqlException or DBConcurrencyException or InvalidOperationException or InvalidDataException or TimeoutException or IOException)
            {
                if (saveSql is not null && (ex is SqlException or TimeoutException or IOException))
                    SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection update", ex, sqlDialogGeneration, dialog);
                else
                {
                    DiagnosticLog.Write("SQL connection update failed", ex);
                    WayPointMessageDialog.Show(dialog, ex.Message, "SQL update failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex) when (saveSql is not null)
            { SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection update", ex, sqlDialogGeneration, dialog); }
            finally
            {
                saving = false;
                if (dialog.IsVisible) save.IsEnabled = cancel.IsEnabled = true;
            }
        };
        buttons.Children.Add(cancel); buttons.Children.Add(save); footer.Child = buttons;
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        var clippedFrame = new Border { CornerRadius = new CornerRadius(11), ClipToBounds = true, Child = root };
        clippedFrame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        frame.Child = clippedFrame;
        dialog.Content = frame;
        dialog.ShowDialog();
    }

    private static Grid CreatePropertiesGrid()
    {
        var grid = new Grid { Margin = new Thickness(14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return grid;
    }

    private static void AddPropertyField(Grid grid, int row, string label, FrameworkElement control)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 12, 6) };
        AutomationProperties.SetName(caption, label);
        AutomationProperties.SetName(control, label);
        AutomationProperties.SetLabeledBy(control, caption);
        Grid.SetRow(caption, row); Grid.SetColumn(caption, 0); grid.Children.Add(caption);
        control.Margin = new Thickness(0, 4, 0, 4);
        Grid.SetRow(control, row); Grid.SetColumn(control, 1); grid.Children.Add(control);
    }
}
