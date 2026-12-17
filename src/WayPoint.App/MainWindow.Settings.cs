using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using RemoteViewing.WPF;
using Microsoft.Win32;
using Microsoft.Data.SqlClient;
using System.ComponentModel;
using System.Threading;


namespace WayPoint.App;

public partial class MainWindow
{
    private void SetAutoResizeRdp(bool enabled)
    {
        settings = settings with { AutoResizeRdp = enabled };
        SaveSettings();
        foreach (var session in viewModel.Sessions.Where(session => session.IsLiveRdp))
            if (session.LiveRdpControl is { } control) control.SetAutoResizeEnabled(enabled);
    }
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        string menuAction = sender is MenuItem { Header: string header } ? header : "";
        bool openDatabaseSettings = menuAction.StartsWith("Database configuration", StringComparison.OrdinalIgnoreCase) ||
            menuAction.StartsWith("Test database connection", StringComparison.OrdinalIgnoreCase);
        bool runDatabaseTest = menuAction.StartsWith("Test database connection", StringComparison.OrdinalIgnoreCase);
        var dialog = new Window { Title = "Settings", Owner = this, Width = 840, Height = 500, MinWidth = 680, MinHeight = 460, MaxHeight = Math.Max(460, SystemParameters.WorkArea.Height - 60), WindowStartupLocation = WindowStartupLocation.CenterOwner, WindowStyle = WindowStyle.None, AllowsTransparency = false, ResizeMode = ResizeMode.CanResize, Background = Brushes.Transparent };
        dialog.SourceInitialized += (_, _) => WindowBackdrop.Apply(dialog, dark: !IsLightTheme(), WindowBackdrop.TransientWindowMaterial);
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome { CaptionHeight = 42, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(12), UseAeroCaptionButtons = false });
        var frame = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Effect = (System.Windows.Media.Effects.Effect)FindResource("DialogShadow"), SnapsToDevicePixels = true };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush"); frame.SetResourceReference(Border.BorderBrushProperty, "DialogFrameBrush");
        var layout = new DockPanel();
        var titleBar = new Border { Padding = new Thickness(20, 0, 10, 0), BorderThickness = new Thickness(0, 0, 0, 1), Height = 48, Background = Brushes.Transparent };
        titleBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        titleBar.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) is not null) return; if (e.ClickCount == 2) dialog.WindowState = dialog.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; else if (e.LeftButton == MouseButtonState.Pressed) dialog.DragMove(); };
        var titleContent = new DockPanel { LastChildFill = true };
        var close = new Button { Content = "×", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(12, 4, 12, 4) };
        AutomationProperties.SetName(close, "Close dialog");
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        close.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; dialog.Close(); };
        close.Click += (_, _) => dialog.Close(); DockPanel.SetDock(close, Dock.Right); titleContent.Children.Add(close);
        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "⚙", FontSize = 17, Foreground = (Brush)FindResource("AccentBrush"), Margin = new Thickness(0, 0, 10, 0) });
        title.Children.Add(new TextBlock { Text = "Settings", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }); titleContent.Children.Add(title);
        titleBar.Child = titleContent; DockPanel.SetDock(titleBar, Dock.Top); layout.Children.Add(titleBar);
        var appearancePage = new StackPanel { Margin = new Thickness(12) };
        var connectionDefaultsPage = new StackPanel { Margin = new Thickness(12) };
        var databasePage = new StackPanel { Margin = new Thickness(12) };
        var appearanceCard = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 14) };
        appearanceCard.SetResourceReference(Border.BackgroundProperty, "PanelBrush"); appearanceCard.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        var appearance = new StackPanel();
        appearance.Children.Add(new TextBlock { Text = "Appearance", FontSize = 16, FontWeight = FontWeights.SemiBold });
        var themeLabel = new TextBlock { Text = "Choose a theme", Margin = new Thickness(0, 10, 0, 6) };
        appearance.Children.Add(themeLabel);
        var picker = NameControl(new ComboBox { ItemsSource = new[] { "Dark", "Light", "System" }, SelectedItem = theme, Padding = new Thickness(6) }, "Theme", themeLabel);
        picker.SelectionChanged += (_, _) => { theme = (string)picker.SelectedItem; SaveSettings(); ApplyTheme(); };
        appearance.Children.Add(picker);
        var accentLabel = new TextBlock { Text = "Accent colour", Margin = new Thickness(0, 12, 0, 6) };
        appearance.Children.Add(accentLabel);
        var accentPicker = NameControl(new ComboBox { ItemsSource = new[] { "Cyan", "Blue", "Violet", "Emerald" }, SelectedItem = settings.Accent, Padding = new Thickness(6) }, "Accent colour", accentLabel);
        accentPicker.SelectionChanged += (_, _) => { if (accentPicker.SelectedItem is string value) { settings = settings with { Accent = value }; SaveSettings(); ApplyTheme(); } };
        appearance.Children.Add(accentPicker);
        var densityLabel = new TextBlock { Text = "Connection tree density", Margin = new Thickness(0, 12, 0, 6) };
        appearance.Children.Add(densityLabel);
        var densityPicker = NameControl(new ComboBox { ItemsSource = new[] { "Comfortable", "Compact" }, SelectedItem = settings.TreeDensity, Padding = new Thickness(6) }, "Connection tree density", densityLabel);
        densityPicker.SelectionChanged += (_, _) => { if (densityPicker.SelectedItem is string value) { settings = settings with { TreeDensity = value }; SaveSettings(); ApplyTheme(); } };
        appearance.Children.Add(densityPicker);
        var note = new TextBlock { Text = "Preferences are saved for this Windows user.", Margin = new Thickness(0, 8, 0, 0) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        appearance.Children.Add(note); appearanceCard.Child = appearance; appearancePage.Children.Add(appearanceCard);
        var updatesCard = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(16) };
        updatesCard.SetResourceReference(Border.BackgroundProperty, "PanelBrush"); updatesCard.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        var updates = new StackPanel();
        updates.Children.Add(new TextBlock { Text = "Updates", FontSize = 16, FontWeight = FontWeights.SemiBold });
        var checkForUpdates = new CheckBox { Content = "Check for updates when WayPoint starts", IsChecked = settings.CheckForUpdatesOnStartup, Margin = new Thickness(0, 10, 0, 0) };
        checkForUpdates.Checked += (_, _) => { settings = settings with { CheckForUpdatesOnStartup = true }; SaveSettings(); };
        checkForUpdates.Unchecked += (_, _) => { settings = settings with { CheckForUpdatesOnStartup = false }; SaveSettings(); };
        updates.Children.Add(checkForUpdates);
        var updateHelp = new TextBlock { Text = "WayPoint checks the public GitHub release. You choose whether to download an update and when to restart to apply it.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 3, 0, 0) };
        updateHelp.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); updates.Children.Add(updateHelp);
        var checkNow = new Button { Content = "Check for updates now", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        checkNow.Click += CheckForUpdates_Click;
        updates.Children.Add(checkNow); updatesCard.Child = updates; appearancePage.Children.Add(updatesCard);
        var connectionDefaultsCard = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 14) };
        connectionDefaultsCard.SetResourceReference(Border.BackgroundProperty, "PanelBrush"); connectionDefaultsCard.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        var connectionDefaults = new StackPanel();
        connectionDefaults.Children.Add(new TextBlock { Text = "Connection defaults", FontSize = 16, FontWeight = FontWeights.SemiBold });
        var defaultProtocolLabel = new TextBlock { Text = "Default protocol for new connections and Quick Connect", Margin = new Thickness(0, 10, 0, 4) };
        connectionDefaults.Children.Add(defaultProtocolLabel);
        var defaultProtocol = NameControl(new ComboBox { ItemsSource = new[] { "RDP", "SSH" }, SelectedItem = settings.DefaultConnectionProtocol, Padding = new Thickness(6) }, "Default connection protocol", defaultProtocolLabel);
        defaultProtocol.SelectionChanged += (_, _) => { if (defaultProtocol.SelectedItem is string value) { settings = settings with { DefaultConnectionProtocol = value }; SaveSettings(); } };
        connectionDefaults.Children.Add(defaultProtocol);
        var defaultClipboard = new CheckBox { Content = "Redirect clipboard for all RDP connections", IsChecked = settings.DefaultRdpClipboard, Margin = new Thickness(0, 10, 0, 0) };
        defaultClipboard.Checked += (_, _) => SetGlobalRdpClipboard(true);
        defaultClipboard.Unchecked += (_, _) => SetGlobalRdpClipboard(false);
        connectionDefaults.Children.Add(defaultClipboard);
        var defaultClipboardHelp = new TextBlock { Text = "Overrides each connection's clipboard option, including saved and newly created connections. Active RDP sessions need to reconnect to apply a change.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 3, 0, 0) };
        defaultClipboardHelp.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        connectionDefaults.Children.Add(defaultClipboardHelp);
        var confirmDisconnect = new CheckBox { Content = "Ask before disconnecting a live session", IsChecked = settings.ConfirmLiveDisconnect, Margin = new Thickness(0, 10, 0, 0) };
        confirmDisconnect.Checked += (_, _) => { settings = settings with { ConfirmLiveDisconnect = true }; SaveSettings(); };
        confirmDisconnect.Unchecked += (_, _) => { settings = settings with { ConfirmLiveDisconnect = false }; SaveSettings(); };
        connectionDefaults.Children.Add(confirmDisconnect);
        var autoResizeRdp = new CheckBox { Content = "Automatically resize RDP sessions to fit their window", IsChecked = settings.AutoResizeRdp, Margin = new Thickness(0, 10, 0, 0) };
        autoResizeRdp.Checked += (_, _) => SetAutoResizeRdp(true);
        autoResizeRdp.Unchecked += (_, _) => SetAutoResizeRdp(false);
        connectionDefaults.Children.Add(autoResizeRdp);
        var autoResizeHelp = new TextBlock { Text = "Updates the remote desktop resolution when you resize the session window.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 3, 0, 0) };
        autoResizeHelp.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        connectionDefaults.Children.Add(autoResizeHelp);
        connectionDefaultsCard.Child = connectionDefaults; connectionDefaultsPage.Children.Add(connectionDefaultsCard);
        var databaseCard = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(16) };
        databaseCard.SetResourceReference(Border.BackgroundProperty, "PanelBrush"); databaseCard.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        var databasePanel = new StackPanel();
        databasePanel.Children.Add(new TextBlock { Text = "SQL connection", FontSize = 16, FontWeight = FontWeights.SemiBold });
        var description = new TextBlock { Text = "Test access, then connect to detect an existing mRemoteNG database or an empty database. WayPoint asks before creating or changing schema; databases with other tables are left untouched.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) }; description.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); databasePanel.Children.Add(description);
        var server = AddSettingField(databasePanel, "Server or instance", settings.SqlServer);
        var database = AddSettingField(databasePanel, "Database", settings.SqlDatabase);
        var authenticationLabel = new TextBlock { Text = "Authentication", Margin = new Thickness(0, 3, 0, 2) };
        var auth = NameControl(new ComboBox { ItemsSource = new[] { "Windows authentication", "SQL Server authentication" }, SelectedIndex = settings.SqlIntegrated ? 0 : 1, Margin = new Thickness(0, 3, 0, 8), Padding = new Thickness(2, 6, 6, 6) }, "Database authentication", authenticationLabel);
        databasePanel.Children.Add(authenticationLabel); databasePanel.Children.Add(auth);
        var username = AddSettingField(databasePanel, "SQL username", settings.SqlUsername);
        var sqlFieldPadding = new Thickness(2, 8, 8, 8);
        server.Padding = database.Padding = username.Padding = sqlFieldPadding;
        string? initialSqlPassword = null;
        if (settings.RememberSqlPassword && !settings.SqlIntegrated &&
            !string.IsNullOrWhiteSpace(settings.SqlServer) && !string.IsNullOrWhiteSpace(settings.SqlDatabase))
        {
            try
            {
                var savedProfile = new SqlServerProfile(settings.SqlServer, settings.SqlDatabase, UseWindowsAuthentication: false, settings.SqlUsername);
                initialSqlPassword = WindowsCredentialStore.ReadSqlWorkspace(savedProfile)?.Password;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
            {
                DiagnosticLog.Write("Saved SQL credential could not be loaded into Settings", ex);
            }
        }
        var password = new PasswordBox { Password = initialSqlPassword ?? "", Padding = sqlFieldPadding, Margin = new Thickness(0, 3, 0, 10) };
        var sqlOperationCancellation = new CancellationTokenSource();
        dialog.Closed += (_, _) => { sqlOperationCancellation.Cancel(); password.Clear(); };
        var usernameLabel = (TextBlock)databasePanel.Children[databasePanel.Children.Count - 2];
        var passwordLabel = new TextBlock { Text = "SQL password", Margin = new Thickness(0, 2, 0, 2) };
        AutomationProperties.SetName(password, "SQL password");
        AutomationProperties.SetLabeledBy(password, passwordLabel);
        databasePanel.Children.Add(passwordLabel); databasePanel.Children.Add(password);
        var reconnectSql = new CheckBox { Content = "Reconnect to this database when WayPoint starts", IsChecked = settings.ReconnectSqlOnStartup, Margin = new Thickness(0, 2, 0, 8) };
        reconnectSql.Checked += (_, _) => { settings = settings with { ReconnectSqlOnStartup = true }; SaveSettings(); };
        reconnectSql.Unchecked += (_, _) =>
        {
            settings = settings with { ReconnectSqlOnStartup = false };
            SaveSettings();
            sqlWorkspaceSwitchAttempts.Invalidate();
        };
        databasePanel.Children.Add(reconnectSql);
        var rememberSqlPassword = new CheckBox { Content = "Remember SQL password securely in Windows Credential Manager", IsChecked = settings.RememberSqlPassword, Margin = new Thickness(0, 0, 0, 8) };
        databasePanel.Children.Add(rememberSqlPassword);
        SqlServerProfile CurrentSqlProfile(bool windowsAuth) => new(server.Text.Trim(), database.Text.Trim(), windowsAuth, username.Text.Trim());
        var forgetConnectionListPassword = new Button { Content = "Forget saved connection-list password", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
        forgetConnectionListPassword.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(server.Text) || string.IsNullOrWhiteSpace(database.Text))
            {
                WayPointMessageDialog.Show(dialog, "Enter the SQL Server and database whose saved connection-list password you want to remove.", "SQL workspace required", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                WindowsCredentialStore.DeleteSqlConnectionListPassword(CurrentSqlProfile(auth.SelectedIndex == 0));
                WayPointMessageDialog.Show(dialog, "The saved connection-list password was removed from this Windows account.", "Credential removed", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
            {
                DiagnosticLog.Write("Saved connection-list password could not be removed", ex);
                WayPointMessageDialog.Show(dialog, "Windows Credential Manager could not remove the saved connection-list password.", "Credential removal failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        databasePanel.Children.Add(forgetConnectionListPassword);
        var rotateConnectionListKey = new Button { Content = "Rotate SQL connection-list key…", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), IsEnabled = viewModel.IsSqlWorkspace && sqlWorkspaceContexts.Current is not null };
        rotateConnectionListKey.ToolTip = "Re-encrypt every live and archived SQL credential and update the root marker in one transaction. Requires privileged database maintenance permissions.";
        rotateConnectionListKey.Click += async (_, _) =>
        {
            var workspace = sqlWorkspaceContexts.Current;
            var profile = workspace?.Profile;
            long generation = sqlWorkspaceGeneration.Current;
            string? sessionSqlPassword = workspace?.SessionPassword;
            if (!viewModel.IsSqlWorkspace || profile is null || !sqlSchemaReady)
            {
                WayPointMessageDialog.Show(dialog, "Connect to a prepared SQL workspace before rotating its connection-list key.", "SQL workspace required", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (WayPointMessageDialog.Show(dialog,
                $"Rotate the connection-list key for {profile.Server} / {profile.Database}?\n\nWayPoint will re-encrypt credentials in every live connection and recycle-bin archive, then change the root marker in one SQL transaction. This operation requires privileged maintenance permissions. Other WayPoint users must reconnect with the new key. Back up the database and securely distribute the new key before proceeding.",
                "Rotate SQL connection-list key", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

            if (generation != sqlWorkspaceGeneration.Current || !viewModel.IsSqlWorkspace ||
                !string.Equals(GetSqlWorkspaceIdentity(profile), viewModel.WorkspaceIdentity, StringComparison.OrdinalIgnoreCase)) return;
            string? currentKey = workspace?.RootPassword;
            bool rememberKey = currentKey is not null && ReadSqlConnectionListPassword(profile) is not null;
            if (currentKey is null)
            {
                var oldKeyPrompt = PromptForConnectionListPassword(dialog);
                currentKey = oldKeyPrompt.Password;
                if (currentKey is null) return;
                var verified = await sqlWorkspaceTreeLoader.LoadWithRootPasswordAsync(profile, sessionSqlPassword, currentKey, sqlOperationCancellation.Token);
                if (generation != sqlWorkspaceGeneration.Current) return;
                if (!verified.SuppliedRootPasswordAuthenticated)
                {
                    WayPointMessageDialog.Show(dialog, "The current connection-list key did not unlock this SQL database. No credentials were changed.", "Key verification failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                rememberKey = oldKeyPrompt.Remember;
            }

            var newKeyDialog = new Window { Owner = dialog, Title = "Set a new connection-list key", Width = 480, Height = 390, MinWidth = 440, MinHeight = 360, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            newKeyDialog.SetResourceReference(BackgroundProperty, "PanelBrush");
            var keyPanel = new StackPanel { Margin = new Thickness(22) };
            keyPanel.Children.Add(new TextBlock { Text = "New connection-list key", FontSize = 17, FontWeight = FontWeights.SemiBold });
            var keyHelp = new TextBlock { Text = "Enter a new random key with at least 32 characters. Store and share it through your approved secure channel. Every user will need the new key; it is never written to application settings.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 12) };
            keyHelp.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); keyPanel.Children.Add(keyHelp);
            var newKey = new PasswordBox { MaxLength = 512, Margin = new Thickness(0, 0, 0, 8) };
            var confirmKey = new PasswordBox { MaxLength = 512, Margin = new Thickness(0, 0, 0, 8) };
            var newKeyLabel = new TextBlock { Text = "New key" };
            var confirmKeyLabel = new TextBlock { Text = "Confirm new key" };
            AutomationProperties.SetName(newKey, "New connection-list key");
            AutomationProperties.SetLabeledBy(newKey, newKeyLabel);
            AutomationProperties.SetName(confirmKey, "Confirm new connection-list key");
            AutomationProperties.SetLabeledBy(confirmKey, confirmKeyLabel);
            keyPanel.Children.Add(newKeyLabel); keyPanel.Children.Add(newKey);
            keyPanel.Children.Add(confirmKeyLabel); keyPanel.Children.Add(confirmKey);
            var rememberNewKey = new CheckBox { Content = "Remember securely in Windows Credential Manager on this account", IsChecked = rememberKey, Margin = new Thickness(0, 4, 0, 8) };
            keyPanel.Children.Add(rememberNewKey);
            var keyActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var cancelKey = new Button { Content = "Cancel", IsCancel = true, MinWidth = 86, Margin = new Thickness(0, 0, 8, 0) };
            var rotateKey = new Button { Content = "Rotate key", IsDefault = true, MinWidth = 100, Style = (Style)FindResource("PrimaryButton") };
            keyActions.Children.Add(cancelKey); keyActions.Children.Add(rotateKey); keyPanel.Children.Add(keyActions);
            newKeyDialog.Content = keyPanel;
            string? selectedNewKey = null;
            bool rememberSelectedKey = false;
            rotateKey.Click += (_, _) =>
            {
                if (newKey.Password.Length < 32 || !string.Equals(newKey.Password, confirmKey.Password, StringComparison.Ordinal))
                {
                    WayPointMessageDialog.Show(newKeyDialog, "Enter matching new keys with at least 32 characters.", "Check new key", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                selectedNewKey = newKey.Password;
                rememberSelectedKey = rememberNewKey.IsChecked == true;
                newKeyDialog.DialogResult = true;
            };
            newKeyDialog.Closed += (_, _) => { newKey.Clear(); confirmKey.Clear(); };
            ApplyDialogFrame(newKeyDialog);
            if (newKeyDialog.ShowDialog() != true || selectedNewKey is null) return;
            if (generation != sqlWorkspaceGeneration.Current || !viewModel.IsSqlWorkspace ||
                !string.Equals(GetSqlWorkspaceIdentity(profile), viewModel.WorkspaceIdentity, StringComparison.OrdinalIgnoreCase))
            {
                selectedNewKey = null;
                return;
            }

            rotateConnectionListKey.IsEnabled = false;
            try
            {
                var result = await new SqlCredentialRotationService().RotateAsync(profile, sessionSqlPassword, currentKey, selectedNewKey, sqlOperationCancellation.Token);
                if (generation != sqlWorkspaceGeneration.Current)
                {
                    WayPointMessageDialog.Show(dialog, "The key rotation committed to the selected SQL workspace, but WayPoint has since switched workspaces. Reconnect to that database with the new key.", "Key rotation completed", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                sqlWorkspaceContexts.TryUpdateRootPassword(profile, sessionSqlPassword, selectedNewKey);
                if (rememberSelectedKey) SaveSqlConnectionListPassword(profile, selectedNewKey, dialog);
                else ForgetSqlConnectionListPassword(profile);
                try { await ReloadSqlWorkspaceAsync(); }
                catch (Exception ex)
                {
                    if (generation != sqlWorkspaceGeneration.Current) return;
                    InvalidatePendingSqlRefreshPublications();
                    sqlRefreshFailed = true;
                    sqlSchemaReady = false;
                    viewModel.SuspendSqlWrites();
                    ApplySqlWorkspaceUi();
                    DiagnosticLog.Write("SQL tree reload failed after connection-list key rotation", ex);
                    WayPointMessageDialog.Show(dialog, "The key rotation committed, but WayPoint could not reload the tree. The new key is active; reconnect with it before editing.", "Rotation committed; refresh required", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                WayPointMessageDialog.Show(dialog,
                    $"The SQL connection-list key was rotated successfully. Re-encrypted credentials in {result.LiveConnectionsUpdated:N0} live connection(s) and {result.ArchivedConnectionsUpdated:N0} archived connection(s). Other users must enter the new key when they reconnect.",
                    "Key rotation completed", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (SqlCredentialRotationOutcomeUnknownException ex)
            {
                DiagnosticLog.Write("SQL connection-list key rotation commit outcome is unknown", ex);
                if (generation != sqlWorkspaceGeneration.Current || !viewModel.IsSqlWorkspace)
                {
                    WayPointMessageDialog.Show(dialog,
                        "SQL did not confirm whether the key rotation committed. Reconnect to the selected database and verify its root marker with the old and proposed new keys before retrying. The proposed key was not saved by WayPoint; keep it available through your approved secure channel until the marker is verified.",
                        "Check key rotation status", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                SqlConnectionTreeReadResult? newKeyCheck = null;
                Exception? newKeyProbeFailure = null;
                try
                {
                    newKeyCheck = await sqlWorkspaceTreeLoader.LoadWithRootPasswordAsync(profile, sessionSqlPassword, selectedNewKey, CancellationToken.None);
                }
                catch (Exception probeException)
                {
                    newKeyProbeFailure = probeException;
                    DiagnosticLog.Write("SQL root marker probe with the proposed key failed after an uncertain rotation commit", probeException);
                }

                if (newKeyCheck?.SuppliedRootPasswordAuthenticated == true)
                {
                    if (generation != sqlWorkspaceGeneration.Current || !viewModel.IsSqlWorkspace ||
                        !string.Equals(GetSqlWorkspaceIdentity(profile), viewModel.WorkspaceIdentity, StringComparison.OrdinalIgnoreCase))
                    {
                        WayPointMessageDialog.Show(dialog,
                            "The root marker confirms that the new key is active in the selected database, but WayPoint has since switched workspaces. Reconnect to that database with the proposed new key.",
                            "Rotation confirmed", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    sqlWorkspaceContexts.TryUpdateRootPassword(profile, sessionSqlPassword, selectedNewKey);
                    if (rememberSelectedKey) SaveSqlConnectionListPassword(profile, selectedNewKey, dialog);
                    else ForgetSqlConnectionListPassword(profile);
                    try { await ReloadSqlWorkspaceAsync(); }
                    catch (Exception reloadException)
                    {
                        if (generation == sqlWorkspaceGeneration.Current)
                        {
                            InvalidatePendingSqlRefreshPublications();
                            sqlRefreshFailed = true;
                            sqlSchemaReady = false;
                            viewModel.SuspendSqlWrites();
                            ApplySqlWorkspaceUi();
                            DiagnosticLog.Write("SQL tree reload failed after confirmed credential key rotation", reloadException);
                        }
                        WayPointMessageDialog.Show(dialog,
                            "The root marker confirms that the new key is active. WayPoint could not reload the tree; reconnect with the new key before editing.",
                            "Rotation confirmed; refresh required", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    WayPointMessageDialog.Show(dialog,
                        $"The commit response was lost, but the root marker confirms that key rotation committed. Re-encrypted credentials in {ex.RotationResult.LiveConnectionsUpdated:N0} live connection(s) and {ex.RotationResult.ArchivedConnectionsUpdated:N0} archived connection(s).",
                        "Key rotation confirmed", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                SqlConnectionTreeReadResult? oldKeyCheck = null;
                Exception? oldKeyProbeFailure = null;
                try
                {
                    oldKeyCheck = await sqlWorkspaceTreeLoader.LoadWithRootPasswordAsync(profile, sessionSqlPassword, currentKey, CancellationToken.None);
                }
                catch (Exception probeException)
                {
                    oldKeyProbeFailure = probeException;
                    DiagnosticLog.Write("SQL root marker probe with the old key failed after an uncertain rotation commit", probeException);
                }

                if (oldKeyCheck?.SuppliedRootPasswordAuthenticated == true)
                {
                    WayPointMessageDialog.Show(dialog,
                        "The root marker still authenticates with the old key, so the rotation did not commit. The proposed new key was not saved by WayPoint; keep it available through your approved secure channel. You can safely retry after confirming the workspace.",
                        "Rotation did not commit", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (newKeyProbeFailure is not null || oldKeyProbeFailure is not null)
                {
                    string failedProbes = newKeyProbeFailure is not null && oldKeyProbeFailure is not null
                        ? "SQL could not complete either root-marker check."
                        : newKeyProbeFailure is not null
                            ? oldKeyCheck is null
                                ? "SQL could not complete the proposed-key check, and the old-key check also did not complete."
                                : "The proposed-key probe did not complete; the old-key probe completed but the old key did not authenticate."
                            : newKeyCheck is null
                                ? "The proposed-key check did not complete, and SQL could not complete the old-key check."
                                : "The proposed-key probe completed but the proposed key did not authenticate; the old-key probe did not complete.";
                    WayPointMessageDialog.Show(dialog,
                        $"{failedProbes} The commit outcome remains unknown. Do not retry yet. Reconnect to this database and inspect its root marker. The proposed new key was not saved by WayPoint; keep it available through your approved secure channel until the marker is verified.",
                        "Key rotation status needs verification", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (newKeyCheck is not null && oldKeyCheck is not null)
                {
                    WayPointMessageDialog.Show(dialog,
                        "Both root-marker checks completed, but neither the old nor proposed new key authenticated. The database may now use a different key or its marker may have changed. Do not retry. Reconnect and inspect the root marker before proceeding. The proposed new key was not saved by WayPoint; keep it available through your approved secure channel.",
                        "Key rotation status needs verification", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                // A completed authentication probe normally returns a result, so this is a defensive fail-closed case.
                WayPointMessageDialog.Show(dialog,
                    "WayPoint could not establish the key-rotation status. Do not retry. Reconnect and inspect the root marker before proceeding. Keep the proposed new key available through your approved secure channel.",
                    "Key rotation status needs verification", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (generation != sqlWorkspaceGeneration.Current) return;
                DiagnosticLog.Write("SQL connection-list key rotation failed", ex);
                string failureMessage = SqlCredentialRotationService.WasRollbackConfirmed(ex)
                    ? "Key rotation failed before commit. WayPoint confirmed the transaction rollback. Verify this account has privileged maintenance permissions for live rows, the recycle-bin archive and audit log, then reconnect and retry."
                    : SqlCredentialRotationService.HasUnknownOutcome(ex)
                        ? "SQL could not confirm whether the transaction rolled back. Do not retry yet. Reconnect to this database and verify its root marker with the old and proposed new keys. The proposed new key was not saved by WayPoint; keep it available through your approved secure channel."
                        : "Key rotation failed before WayPoint received a commit confirmation. Reconnect to this database and verify its root marker before retrying. The proposed new key was not saved by WayPoint; keep it available through your approved secure channel.";
                WayPointMessageDialog.Show(dialog, failureMessage, SqlCredentialRotationService.HasUnknownOutcome(ex) ? "Check key rotation status" : "Key rotation failed", MessageBoxButton.OK,
                    SqlCredentialRotationService.HasUnknownOutcome(ex) ? MessageBoxImage.Warning : MessageBoxImage.Error);
            }
            finally { if (dialog.IsVisible) rotateConnectionListKey.IsEnabled = true; }
        };
        databasePanel.Children.Add(rotateConnectionListKey);
        rememberSqlPassword.Checked += (_, _) => { settings = settings with { RememberSqlPassword = true }; SaveSettings(); };
        rememberSqlPassword.Unchecked += (_, _) =>
        {
            settings = settings with { RememberSqlPassword = false }; SaveSettings();
            if (auth.SelectedIndex == 0) return;
            try { WindowsCredentialStore.DeleteSqlWorkspace(CurrentSqlProfile(windowsAuth: false)); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
            {
                DiagnosticLog.Write("Saved SQL credential could not be removed", ex);
                WayPointMessageDialog.Show(dialog, "Remembering is disabled, but Windows Credential Manager could not remove the saved SQL password for this profile.", "SQL credential removal failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        void UpdateSqlAuthenticationFields()
        {
            bool showSqlCredentials = auth.SelectedIndex != 0;
            usernameLabel.Visibility = username.Visibility = passwordLabel.Visibility = password.Visibility = showSqlCredentials ? Visibility.Visible : Visibility.Collapsed;
            rememberSqlPassword.Visibility = showSqlCredentials ? Visibility.Visible : Visibility.Collapsed;
        }
        auth.SelectionChanged += (_, _) => UpdateSqlAuthenticationFields();
        UpdateSqlAuthenticationFields();
        var result = new TextBlock { Text = "Use Test Connection to verify access, then Connect to DB to identify and load the selected database.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 12 };
        result.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var resultViewport = new ScrollViewer { Content = result, MaxHeight = 112, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var resultFrame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(2), Margin = new Thickness(0, 0, 0, 10), Child = resultViewport };
        resultFrame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); databasePanel.Children.Add(resultFrame);
        var test = new Button { Content = "Test Connection", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) };
        var connect = new Button { Content = "Connect to DB", Style = (Style)FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Right };
        bool ConfirmSqlTarget()
        {
            if (string.IsNullOrWhiteSpace(server.Text) || string.IsNullOrWhiteSpace(database.Text)) { result.Text = "Enter a SQL Server and database name first."; return false; }
            return WayPointMessageDialog.Show(dialog, $"Confirm this database target:\n\n{server.Text.Trim()}\n{database.Text.Trim()}\n\nWayPoint will identify its schema and ask separately before creating tables or applying migration changes.", "Confirm database access", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        }
        test.Click += async (_, _) =>
        {
            if (!ConfirmSqlTarget()) return;
            bool windowsAuth = auth.SelectedIndex == 0; var profile = CurrentSqlProfile(windowsAuth);
            test.IsEnabled = connect.IsEnabled = false; result.Text = "Connecting securely…";
            try
            {
                var response = await new SqlSchemaInspector().TestConnectionAsync(profile, windowsAuth ? null : password.Password, sqlOperationCancellation.Token);
                if (dialog.IsVisible) result.Text = $"Connection successful\n{response.DatabaseName} · SQL Server {response.ServerVersion}";
            }
            catch (OperationCanceledException) { if (dialog.IsVisible) result.Text = "Database operation canceled."; }
            catch (SqlException ex) { DiagnosticLog.Write("SQL connection test failed", ex); if (dialog.IsVisible) result.Text = $"Connection failed (SQL error {ex.Number}). Check the server, database, permissions and TLS certificate."; }
            catch (Exception ex) { DiagnosticLog.Write("SQL connection test failed", ex); if (dialog.IsVisible) result.Text = "Connection failed. Check the server details, authentication and certificate trust."; }
            finally { if (dialog.IsVisible) test.IsEnabled = connect.IsEnabled = true; }
        };
        connect.Click += async (_, _) =>
        {
            if (!ConfirmSqlTarget()) return;
            WorkspaceSwitchAttempt switchAttempt = BeginSqlWorkspaceSwitchAttempt();
            var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(sqlOperationCancellation.Token, switchAttempt.CancellationToken);
            CancellationToken connectToken = connectCancellation.Token;
            bool windowsAuth = auth.SelectedIndex == 0; var profile = CurrentSqlProfile(windowsAuth);
            test.IsEnabled = connect.IsEnabled = false; result.Text = "Identifying database and loading connections…";
            try
            {
                string? sqlPassword = windowsAuth ? null : password.Password;
                var schemaManager = new SqlWorkspaceSchemaManager();
                bool needsMigration = false;
                var report = await new SqlSchemaInspector().InspectAsync(profile, sqlPassword, connectToken);
                ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                if (!report.LooksLikeMRemoteNg && report.UserTableCount == 0)
                {
                    var choice = WayPointMessageDialog.Show(dialog,
                        $"This database is empty:\n\n{profile.Server.Trim()}\n{profile.Database.Trim()}\n\nCreate the WayPoint connection tables, credential-protection marker, rowversion safeguards, audit log and recovery archive? This creates schema in this database; no SQL Server database is created.",
                        "Prepare empty database for WayPoint", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (choice != MessageBoxResult.Yes) { if (dialog.IsVisible) result.Text = "Empty database detected. No changes were made."; return; }
                    await schemaManager.InitializeEmptyDatabaseAsync(profile, sqlPassword, connectToken);
                    ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                }
                else if (!report.LooksLikeMRemoteNg)
                {
                    if (dialog.IsVisible) result.Text = $"Unsupported database: {report.UserTableCount:N0} user tables were found, but they do not match the supported mRemoteNG layout. Nothing was changed.";
                    return;
                }
                else if (!await schemaManager.IsReadyAsync(profile, sqlPassword, connectToken))
                {
                    needsMigration = true;
                }
                ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);

                string? rememberedRootPassword = ReadSqlConnectionListPassword(profile);
                var treeLoad = await sqlWorkspaceTreeLoader.LoadAsync(profile, sqlPassword, rememberedRootPassword, connectToken);
                string? rootPassword = treeLoad.RootPassword;
                var loaded = treeLoad.Tree;
                ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                if (treeLoad.RememberedRootPasswordRejected) ForgetSqlConnectionListPassword(profile);
                if (loaded.RequiresMasterPassword)
                {
                    ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                    var passwordPrompt = PromptForConnectionListPassword(dialog);
                    string? promptedRootPassword = passwordPrompt.Password;
                    if (promptedRootPassword is null) { if (dialog.IsVisible) result.Text = "The connection list is protected. Enter its mRemoteNG connection-list password to use stored credentials."; return; }
                    loaded = await sqlWorkspaceTreeLoader.LoadWithRootPasswordAsync(profile, sqlPassword, promptedRootPassword, connectToken);
                    ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                    if (!loaded.SuppliedRootPasswordAuthenticated)
                    {
                        if (dialog.IsVisible) result.Text = "That mRemoteNG connection-list password did not unlock the stored credentials. The SQL tree was not switched.";
                        return;
                    }
                    rootPassword = promptedRootPassword;
                    if (passwordPrompt.Remember) SaveSqlConnectionListPassword(profile, rootPassword, dialog);
                }
                if (needsMigration)
                {
                    ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                    var choice = WayPointMessageDialog.Show(dialog,
                        $"mRemoteNG Database Connected\n\n{profile.Server.Trim()}\n{profile.Database.Trim()}\n\nPrepare DB for WayPoint migration? This adds rowversion, archive, audit and schema-version safeguards in one transaction. Back up the database first. WayPoint must be the only application writing to this database while connected.",
                        "Prepare DB for WayPoint migration", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (choice == MessageBoxResult.Yes)
                    {
                        await schemaManager.ApplyAsync(profile, sqlPassword, connectToken);
                        ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                        var migratedTreeLoad = await sqlWorkspaceTreeLoader.LoadAsync(profile, sqlPassword, rootPassword, connectToken);
                        loaded = migratedTreeLoad.Tree;
                        rootPassword = migratedTreeLoad.RootPassword;
                        ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                    }
                }
                connectToken.ThrowIfCancellationRequested();
                ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                bool schemaReady = await schemaManager.IsReadyAsync(profile, sqlPassword, connectToken);
                ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                AdvanceSqlWorkspaceGeneration();
                InvalidatePendingSqlRefreshPublications();
                sqlCredentials.Clear();
                sqlWorkspaceContexts.Publish(new SqlWorkspaceContext(profile, sqlPassword, rootPassword));
                sqlWorkspaceRevision = loaded.Revision;
                sqlSchemaReady = schemaReady;
                sqlRefreshFailed = false;
                LoadSqlWorkspacePreferences(profile);
                ReplaceSqlStoredCredentials(loaded, GetSqlWorkspaceIdentity(profile));
                viewModel.ShowSqlWorkspace(loaded.Roots, profile.Database.Trim(), sqlSchemaReady, GetSqlWorkspaceIdentity(profile));
                ApplySqlWorkspaceUi();
                reconnectSql.IsChecked = true;
                settings = settings with { ReconnectSqlOnStartup = true, SqlServer = profile.Server.Trim(), SqlDatabase = profile.Database.Trim(), SqlIntegrated = profile.UseWindowsAuthentication, SqlUsername = (profile.Username ?? "").Trim() };
                SqlWorkspaceCredentialAction credentialAction = WindowsCredentialStore.GetSqlWorkspaceCredentialAction(
                    profile, rememberSqlPassword.IsChecked == true, sqlPassword);
                if (credentialAction == SqlWorkspaceCredentialAction.Save)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(sqlPassword)) throw new ArgumentException("The credential policy requested a save without a password.");
                        WindowsCredentialStore.SaveSqlWorkspace(profile, sqlPassword);
                        settings = settings with { RememberSqlPassword = true };
                        rememberSqlPassword.IsChecked = true;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
                    {
                        DiagnosticLog.Write("SQL password could not be saved in Windows Credential Manager", ex);
                        WayPointMessageDialog.Show(dialog, "The database is connected, but Windows Credential Manager could not save the SQL password. WayPoint will ask for it again when reconnecting at startup.", "SQL password not saved", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                else if (credentialAction == SqlWorkspaceCredentialAction.Delete)
                {
                    try { WindowsCredentialStore.DeleteSqlWorkspace(profile); }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
                    {
                        DiagnosticLog.Write("Saved SQL credential could not be removed", ex);
                        WayPointMessageDialog.Show(dialog, "The database is connected, but Windows Credential Manager could not remove the saved SQL password.", "SQL credential removal failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                SaveSettings();
                result.Text = sqlSchemaReady
                    ? $"Connected to {profile.Database.Trim()}. Loaded {loaded.ConnectionCount:N0} connections ({loaded.UnresolvedParentCount} unresolved parents). WayPoint writes are enabled."
                    : $"mRemoteNG Database Connected. Loaded {loaded.ConnectionCount:N0} connections ({loaded.UnresolvedParentCount} unresolved parents). Choose Connect to DB again after migration to enable writes.";
                SetDatabaseStatus("SQL DB Connected", true);
                dialog.Close();
            }
            catch (OperationCanceledException)
            {
                if (sqlWorkspaceSwitchAttempts.IsCurrent(switchAttempt.Generation) && dialog.IsVisible)
                    result.Text = "Database operation canceled.";
            }
            catch (SqlException ex)
            {
                if (!sqlWorkspaceSwitchAttempts.IsCurrent(switchAttempt.Generation)) return;
                DiagnosticLog.Write("SQL connection tree load failed", ex);
                if (dialog.IsVisible) result.Text = $"Could not connect or read the mRemoteNG table (SQL error {ex.Number}). Check access to dbo.tblCons.";
            }
            catch (Exception ex)
            {
                if (!sqlWorkspaceSwitchAttempts.IsCurrent(switchAttempt.Generation)) return;
                DiagnosticLog.Write("SQL connection tree load failed", ex);
                if (dialog.IsVisible) result.Text = "Could not load the connection tree. Check the mRemoteNG table schema and server details.";
            }
            finally
            {
                connectCancellation.Dispose();
                sqlWorkspaceSwitchAttempts.Complete(switchAttempt.Generation);
                if (dialog.IsVisible) test.IsEnabled = connect.IsEnabled = true;
            }
        };
        var databaseActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        databaseActions.Children.Add(test); databaseActions.Children.Add(connect); databasePanel.Children.Add(databaseActions); databaseCard.Child = databasePanel; databasePage.Children.Add(databaseCard);

        var categories = new[] { "General", "Appearance", "Connection Defaults", "Templates", "Credentials", "Database", "Security", "Backup and Recovery", "Advanced", "About" };
        var pages = new Dictionary<string, UIElement>(StringComparer.Ordinal)
        {
            ["Appearance"] = appearancePage,
            ["Connection Defaults"] = connectionDefaultsPage,
            ["Database"] = databasePage
        };
        Border MakeInfoCard(string heading, string description)
        {
            var card = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 12) };
            card.SetResourceReference(Border.BackgroundProperty, "PanelBrush"); card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = heading, FontSize = 16, FontWeight = FontWeights.SemiBold });
            var text = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0) };
            text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); content.Children.Add(text); card.Child = content;
            return card;
        }
        Button AddPageAction(Border card, string label, RoutedEventHandler action)
        {
            var content = (StackPanel)card.Child;
            var button = new Button { Content = label, Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 14, 0, 0) };
            button.Click += action; content.Children.Add(button); return button;
        }
        var generalPage = new StackPanel { Margin = new Thickness(12) };
        var generalCard = MakeInfoCard("Startup", "Choose how the WayPoint window opens. Window size and position continue to be saved automatically.");
        var generalContent = (StackPanel)generalCard.Child;
        var startupMode = NameControl(new ComboBox { ItemsSource = new[] { "Remember window size", "Start maximized" }, SelectedIndex = settings.StartMaximized ? 1 : 0, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(6) }, "Startup window behavior");
        startupMode.SelectionChanged += (_, _) => { settings = settings with { StartMaximized = startupMode.SelectedIndex == 1 }; SaveSettings(); };
        generalContent.Children.Add(startupMode); generalPage.Children.Add(generalCard); pages["General"] = generalPage;

        var templatesPage = new StackPanel { Margin = new Thickness(12) };
        var templatesCard = MakeInfoCard("Connection templates", "Create reusable connection profiles, set a default template, and choose which values are fixed, inherited, or requested.");
        AddPageAction(templatesCard, "Manage templates…", (_, _) => { dialog.Close(); ManageTemplates_Click(this, new RoutedEventArgs()); });
        templatesPage.Children.Add(templatesCard); pages["Templates"] = templatesPage;

        var credentialsPage = new StackPanel { Margin = new Thickness(12) };
        var credentialsCard = MakeInfoCard("Saved credentials", "Passwords are stored only in this Windows user’s Credential Manager. WayPoint never displays a saved password.");
        AddPageAction(credentialsCard, "Open Credential Manager…", (_, _) => { dialog.Close(); CredentialManager_Click(this, new RoutedEventArgs()); });
        credentialsPage.Children.Add(credentialsCard); pages["Credentials"] = credentialsPage;

        var securityPage = new StackPanel { Margin = new Thickness(12) };
        securityPage.Children.Add(MakeInfoCard("Protected local data", "Connection data and preferences are protected with Windows DPAPI for this Windows user. SQL and SSH passwords are never persisted in workspace files."));
        securityPage.Children.Add(MakeInfoCard("Remote credentials and SSH trust", "Optional RDP and SSH credentials use Windows Credential Manager. On first SSH use, WayPoint asks whether to trust the server key and saves accepted keys in this Windows user's OpenSSH known_hosts file. Changed or revoked host keys are blocked."));
        securityPage.Children.Add(MakeInfoCard("Database transport", "SQL connections use encrypted transport with certificate validation. Once prepared, WayPoint writes individual connection records with rowversion checks, transactions, audit and a recoverable archive."));
        pages["Security"] = securityPage;

        var backupPage = new StackPanel { Margin = new Thickness(12) };
        var backupCard = MakeInfoCard("Backup and recovery", "Create a protected backup or restore a validated archive. A rollback copy is kept before a restore is applied.");
        AddPageAction(backupCard, "Open Backup and Recovery…", (_, _) => { dialog.Close(); BackupRecovery_Click(this, new RoutedEventArgs()); });
        backupPage.Children.Add(backupCard); pages["Backup and Recovery"] = backupPage;

        var advancedPage = new StackPanel { Margin = new Thickness(12) };
        var advancedCard = MakeInfoCard("Workspace and diagnostics", "Workspace: Local profile\nLogs: Stored in the current protected workspace.");
        AddPageAction(advancedCard, "Open diagnostic logs", (_, _) => { dialog.Close(); ViewLogs_Click(this, new RoutedEventArgs()); });
        advancedPage.Children.Add(advancedCard); pages["Advanced"] = advancedPage;

        var aboutPage = new StackPanel { Margin = new Thickness(12) };
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        var aboutCard = MakeInfoCard("WayPoint Connection Manager", $"Version {version}\nA focused workspace for local connections and secure remote sessions.");
        AddPageAction(aboutCard, "Documentation", (_, _) => { dialog.Close(); Documentation_Click(this, new RoutedEventArgs()); });
        AddPageAction(aboutCard, "Keyboard shortcuts", (_, _) => { dialog.Close(); Shortcuts_Click(this, new RoutedEventArgs()); });
        aboutPage.Children.Add(aboutCard); pages["About"] = aboutPage;

        var settingsBody = new Grid { Margin = new Thickness(12, 10, 16, 14) };
        settingsBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(185) });
        settingsBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var navigation = new ListBox { ItemsSource = categories, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Top };
        System.Windows.Automation.AutomationProperties.SetName(navigation, "Settings categories");
        navigation.ItemTemplate = new DataTemplate(typeof(string));
        var categoryText = new FrameworkElementFactory(typeof(TextBlock)); categoryText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(".")); categoryText.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center); categoryText.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 4, 0)); navigation.ItemTemplate.VisualTree = categoryText;
        var navigationItemStyle = new Style(typeof(ListBoxItem));
        navigationItemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6, 4, 6, 4)));
        navigationItemStyle.Setters.Add(new Setter(Control.MarginProperty, new Thickness(0, 1, 8, 1)));
        navigationItemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        navigationItemStyle.Setters.Add(new Setter(Control.ForegroundProperty, FindResource("TextBrush")));
        navigationItemStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        navigationItemStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        var selectedTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selectedTrigger.Setters.Add(new Setter(Control.BackgroundProperty, FindResource("AccentSoftBrush")));
        selectedTrigger.Setters.Add(new Setter(Control.ForegroundProperty, FindResource("AccentBrush")));
        navigationItemStyle.Triggers.Add(selectedTrigger); navigation.ItemContainerStyle = navigationItemStyle;
        Grid.SetColumn(navigation, 0); settingsBody.Children.Add(navigation);
        var settingsScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var pageHost = new ContentControl();
        settingsScroll.Content = pageHost; Grid.SetColumn(settingsScroll, 1); settingsBody.Children.Add(settingsScroll);
        navigation.SelectionChanged += (_, _) =>
        {
            if (navigation.SelectedItem is string category && pages.TryGetValue(category, out var page))
            {
                pageHost.Content = page;
                pageHost.Focusable = true;
                settingsScroll.ScrollToTop();
            }
        };
        navigation.SelectedIndex = openDatabaseSettings ? Array.IndexOf(categories, "Database") : 0;
        layout.Children.Add(settingsBody);
        if (openDatabaseSettings) dialog.Loaded += (_, _) =>
        {
            Dispatcher.BeginInvoke(settingsScroll.ScrollToEnd);
            if (runDatabaseTest)
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (auth.SelectedIndex == 0)
                    {
                        test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else
                    {
                        result.Text = "Enter the session-only SQL password, then choose Test Connection or Connect to DB.";
                        password.Focus();
                    }
                }), System.Windows.Threading.DispatcherPriority.ContextIdle);
        };
        var clippedFrame = new Border { CornerRadius = new CornerRadius(11), ClipToBounds = true, Child = layout };
        clippedFrame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        frame.Child = clippedFrame; dialog.Content = frame; dialog.ShowDialog();
    }

    private void SetGlobalRdpClipboard(bool enabled)
    {
        settings = settings with { DefaultRdpClipboard = enabled };
        SaveSettings();
        int activeRdpSessions = viewModel.Sessions.Count(session => session.IsLiveRdp);
        if (activeRdpSessions > 0)
            WayPointMessageDialog.Show(this,
                $"Clipboard redirection is now {(enabled ? "enabled" : "disabled")} for all RDP connections. Reconnect the {activeRdpSessions} active RDP session{(activeRdpSessions == 1 ? "" : "s")} to apply the change.",
                "RDP clipboard setting", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void SqlAutoRefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsEnabled || !viewModel.IsSqlWorkspace || sqlWorkspaceContexts.Current is not { } workspace)
            return;

        await sqlWorkspaceRefresh.PollAsync(workspace, sqlRefreshFailed, sqlWorkspaceRevision,
            reloadWorkspace: recheckSchema => ReloadSqlWorkspaceAsync(recheckSchema: recheckSchema),
            handleFailure: (exception, unexpected) =>
            {
                InvalidatePendingSqlRefreshPublications();
                sqlRefreshFailed = true;
                sqlSchemaReady = false;
                viewModel.SuspendSqlWrites();
                ApplySqlWorkspaceUi();
                SetDatabaseStatus("SQL refresh failed");
                DiagnosticLog.Write(unexpected
                    ? "Unexpected background SQL refresh failure"
                    : "Background SQL connection refresh failed", exception);
            });
    }

    private async Task RestoreLastSqlWorkspaceAsync()
    {
        if (!settings.ReconnectSqlOnStartup || string.IsNullOrWhiteSpace(settings.SqlServer) || string.IsNullOrWhiteSpace(settings.SqlDatabase)) return;
        WorkspaceSwitchAttempt switchAttempt = BeginSqlWorkspaceSwitchAttempt();
        var profile = new SqlServerProfile(settings.SqlServer, settings.SqlDatabase, settings.SqlIntegrated, settings.SqlUsername);
        string? sqlPassword = null;
        try
        {
            if (!profile.UseWindowsAuthentication)
            {
                if (settings.RememberSqlPassword)
                {
                    try { sqlPassword = WindowsCredentialStore.ReadSqlWorkspace(profile)?.Password; }
                    catch (System.ComponentModel.Win32Exception ex) { DiagnosticLog.Write("Saved SQL credential could not be read", ex); }
                }
                if (string.IsNullOrEmpty(sqlPassword)) sqlPassword = PromptForSqlServerPassword(profile);
                if (sqlPassword is null) return;
            }

            string? rememberedRootPassword = ReadSqlConnectionListPassword(profile);
            var treeLoad = await sqlWorkspaceTreeLoader.LoadAsync(profile, sqlPassword, rememberedRootPassword, switchAttempt.CancellationToken);
            string? rootPassword = treeLoad.RootPassword;
            var loaded = treeLoad.Tree;
            ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
            if (treeLoad.RememberedRootPasswordRejected) ForgetSqlConnectionListPassword(profile);
            if (loaded.RequiresMasterPassword)
            {
                ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                var passwordPrompt = PromptForConnectionListPassword(this);
                string? promptedRootPassword = passwordPrompt.Password;
                if (promptedRootPassword is null) return;
                loaded = await sqlWorkspaceTreeLoader.LoadWithRootPasswordAsync(profile, sqlPassword, promptedRootPassword, switchAttempt.CancellationToken);
                ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
                if (!loaded.SuppliedRootPasswordAuthenticated) throw new InvalidDataException("The mRemoteNG connection-list password did not unlock the stored credentials.");
                rootPassword = promptedRootPassword;
                if (passwordPrompt.Remember) SaveSqlConnectionListPassword(profile, rootPassword, this);
            }

            bool schemaReady = await new SqlWorkspaceSchemaManager().IsReadyAsync(profile, sqlPassword, switchAttempt.CancellationToken);
            ThrowIfSqlWorkspaceSwitchAttemptSuperseded(switchAttempt);
            sqlCredentials.Clear();
            AdvanceSqlWorkspaceGeneration();
            InvalidatePendingSqlRefreshPublications();
            sqlWorkspaceContexts.Publish(new SqlWorkspaceContext(profile, sqlPassword, rootPassword));
            sqlWorkspaceRevision = loaded.Revision;
            sqlSchemaReady = schemaReady;
            sqlRefreshFailed = false;
            LoadSqlWorkspacePreferences(profile);
            ReplaceSqlStoredCredentials(loaded, GetSqlWorkspaceIdentity(profile));
            viewModel.ShowSqlWorkspace(loaded.Roots, profile.Database, sqlSchemaReady, GetSqlWorkspaceIdentity(profile));
            ApplySqlWorkspaceUi();
            SetDatabaseStatus("SQL DB Connected", true);
            if (settings.RememberSqlPassword && !profile.UseWindowsAuthentication && !string.IsNullOrEmpty(sqlPassword))
            {
                try { WindowsCredentialStore.SaveSqlWorkspace(profile, sqlPassword); settings = settings with { RememberSqlPassword = true }; SaveSettings(); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
                { DiagnosticLog.Write("SQL password could not be saved in Windows Credential Manager", ex); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or InvalidDataException or IOException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            if (!sqlWorkspaceSwitchAttempts.IsCurrent(switchAttempt.Generation)) return;
            DiagnosticLog.Write("Last SQL workspace could not be reconnected", ex);
            SetDatabaseStatus("SQL reconnect failed");
            WayPointMessageDialog.Show(this, "WayPoint could not reconnect to the last SQL database. Your local connections are still available. Check Settings > Database and try again.", "Database reconnect failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { sqlWorkspaceSwitchAttempts.Complete(switchAttempt.Generation); }
    }

    private string? PromptForSqlServerPassword(SqlServerProfile profile)
    {
        var prompt = new Window { Title = "Reconnect to SQL Server", Owner = this, Width = 430, Height = 230, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        prompt.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = "SQL Server sign-in", FontSize = 17, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = $"Enter the SQL password for {profile.Username} to reconnect to {profile.Server} / {profile.Database}. The password is used only in memory unless you enable secure saving in Settings.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 12) });
        var passwordLabel = new TextBlock { Text = "SQL password", Margin = new Thickness(0, 0, 0, 3) };
        var password = new PasswordBox();
        AutomationProperties.SetName(password, "SQL password");
        AutomationProperties.SetLabeledBy(password, passwordLabel);
        panel.Children.Add(passwordLabel); panel.Children.Add(password);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 15, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var connect = new Button { Content = "Reconnect", IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        connect.Click += (_, _) => { prompt.Tag = password.Password; prompt.DialogResult = true; };
        actions.Children.Add(cancel); actions.Children.Add(connect); panel.Children.Add(actions); prompt.Content = panel; ApplyDialogFrame(prompt);
        string? value = prompt.ShowDialog() == true ? prompt.Tag as string : null;
        password.Clear();
        return value;
    }

    private SqlConnectionWriter CreateSqlWriter()
    {
        var workspace = sqlWorkspaceContexts.Current;
        if (!viewModel.IsSqlWorkspaceWritable || workspace is null || !sqlSchemaReady)
            throw new InvalidOperationException("Connect to a WayPoint-prepared SQL workspace before changing connection records.");
        return new SqlConnectionWriter(workspace.Profile, workspace.SessionPassword, workspace.RootPassword);
    }

    private ISqlWorkspaceMutationWriter CreateSqlMutationWriter(SqlWorkspaceContext capturedWorkspace)
    {
        var activeWorkspace = sqlWorkspaceContexts.Current;
        if (!viewModel.IsSqlWorkspaceWritable || !sqlSchemaReady || activeWorkspace is null ||
            activeWorkspace.Profile != capturedWorkspace.Profile ||
            !string.Equals(activeWorkspace.SessionPassword, capturedWorkspace.SessionPassword, StringComparison.Ordinal))
            throw new InvalidOperationException("The SQL workspace changed or is not ready for writes. Refresh or reconnect before retrying.");

        // Use the latest key snapshot for this workspace; the writer revalidates it against tblRoot
        // under the database mutation lock before it encrypts any credential.
        return new SqlWorkspaceMutationWriterAdapter(
            new SqlConnectionWriter(activeWorkspace.Profile, activeWorkspace.SessionPassword, activeWorkspace.RootPassword));
    }

    private WorkspaceSwitchAttempt BeginSqlWorkspaceSwitchAttempt()
    {
        InvalidatePendingSqlRefreshPublications();
        return sqlWorkspaceSwitchAttempts.BeginAttempt();
    }

    private void ThrowIfSqlWorkspaceSwitchAttemptSuperseded(WorkspaceSwitchAttempt attempt)
    {
        if (!sqlWorkspaceSwitchAttempts.IsCurrent(attempt.Generation))
            throw new OperationCanceledException("A newer SQL workspace connection attempt replaced this operation.");
        attempt.CancellationToken.ThrowIfCancellationRequested();
    }

    private async Task EnsureSqlCredentialKeyAsync(string? plaintext, long expectedGeneration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedGeneration != sqlWorkspaceGeneration.Current)
            throw new OperationCanceledException("The SQL workspace changed before verifying the connection-list password.");
        var workspace = sqlWorkspaceContexts.Current ?? throw new InvalidOperationException("The SQL workspace is no longer connected.");
        if (string.IsNullOrEmpty(plaintext) || !string.IsNullOrEmpty(workspace.RootPassword)) return;
        var profile = workspace.Profile;
        string? password = workspace.SessionPassword;
        var passwordPrompt = PromptForConnectionListPassword(this);
        string? candidate = passwordPrompt.Password;
        if (candidate is null) throw new InvalidOperationException("Enter the mRemoteNG connection-list password to encrypt this SQL credential.");
        if (expectedGeneration != sqlWorkspaceGeneration.Current)
            throw new OperationCanceledException("The SQL workspace changed while the connection-list password prompt was open.");
        var verified = await sqlWorkspaceTreeLoader.LoadWithRootPasswordAsync(profile, password, candidate, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedGeneration != sqlWorkspaceGeneration.Current)
            throw new OperationCanceledException("The SQL workspace changed while verifying the connection-list password.");
        if (!verified.SuppliedRootPasswordAuthenticated) throw new InvalidOperationException("That connection-list password did not authenticate against the mRemoteNG root marker. The SQL row was not changed.");
        if (!sqlWorkspaceContexts.TryUpdateRootPassword(workspace, candidate))
            throw new OperationCanceledException("The SQL workspace changed while verifying the connection-list key.");
        if (passwordPrompt.Remember) SaveSqlConnectionListPassword(profile, candidate, this);
    }

    private static string? ReadSqlConnectionListPassword(SqlServerProfile profile)
    {
        try { return WindowsCredentialStore.ReadSqlConnectionListPassword(profile)?.Password; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
        {
            DiagnosticLog.Write("Saved connection-list password could not be read", ex);
            return null;
        }
    }

    private static void ForgetSqlConnectionListPassword(SqlServerProfile profile)
    {
        try { WindowsCredentialStore.DeleteSqlConnectionListPassword(profile); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
        { DiagnosticLog.Write("Saved connection-list password could not be removed", ex); }
    }

    private void SaveSqlConnectionListPassword(SqlServerProfile profile, string password, Window owner)
    {
        if (MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(password))
        {
            ForgetSqlConnectionListPassword(profile);
            return;
        }
        try
        {
            WindowsCredentialStore.SaveSqlConnectionListPassword(profile, password);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
        {
            DiagnosticLog.Write("Connection-list password could not be saved in Windows Credential Manager", ex);
            WayPointMessageDialog.Show(owner, "The connection-list password could not be saved in Windows Credential Manager. WayPoint will ask for it again next time.", "Connection-list password not saved", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task<bool> ReloadSqlWorkspaceAsync(Guid? selectId = null, Guid? expandFolderId = null, bool recheckSchema = false)
    {
        var workspace = sqlWorkspaceContexts.Current ?? throw new InvalidOperationException("The SQL workspace is no longer connected.");
        long generation = sqlWorkspaceGeneration.Current;
        LatestRequest reloadRequest = sqlWorkspaceReloads.BeginRequest();
        var profile = workspace.Profile;
        string? password = workspace.SessionPassword;
        string? rootPassword = workspace.RootPassword;
        try
        {
            bool schemaReady = recheckSchema
                ? await new SqlWorkspaceSchemaManager().IsReadyAsync(profile, password, reloadRequest.CancellationToken)
                : sqlSchemaReady;
            string workspaceIdentity = GetSqlWorkspaceIdentity(profile);
            if (!sqlTreePublication.CanPublish(reloadRequest.Generation, generation, workspaceIdentity)) return false;
            var expandedFolderIds = EnumerateFolders(viewModel.AllRoots)
                .Where(folder => folder.IsExpanded)
                .Select(folder => folder.Id)
                .ToHashSet();
            if (expandFolderId.HasValue) expandedFolderIds.Add(expandFolderId.Value);
            var cachedCredentialSources = sqlCredentials.CachedRdpConnectionIds.ToDictionary(id => id, CaptureSqlCredentialSource);
            var treeLoad = await sqlWorkspaceTreeLoader.LoadAsync(profile, password, rootPassword, reloadRequest.CancellationToken);
            if (!sqlTreePublication.CanPublish(reloadRequest.Generation, generation, workspaceIdentity)) return false;
            if (treeLoad.RememberedRootPasswordRejected)
                throw new InvalidDataException("The SQL connection-list key changed while WayPoint was connected. Reconnect before refreshing or writing changes.");
            var loaded = treeLoad.Tree;
            if (loaded.RequiresMasterPassword && !loaded.CredentialsUnlocked)
                throw new InvalidOperationException("The mRemoteNG connection-list password is required to reload stored SQL credentials.");
            return sqlTreePublication.TryPublish(reloadRequest.Generation, generation, workspaceIdentity, () =>
            {
                if (treeLoad.RootPassword is { } acceptedRootPassword && !string.Equals(rootPassword, acceptedRootPassword, StringComparison.Ordinal) &&
                    !sqlWorkspaceContexts.TryUpdateRootPassword(workspace, acceptedRootPassword)) return false;

                // Keep every observable part of a refresh behind one final request/workspace check.
                sqlSchemaReady = schemaReady;
                sqlWorkspaceRevision = loaded.Revision;
                sqlRefreshFailed = false;
                ReplaceSqlStoredCredentials(loaded, workspaceIdentity);
                viewModel.ShowSqlWorkspace(loaded.Roots, profile.Database, schemaReady, workspaceIdentity);
                foreach (var entry in cachedCredentialSources)
                    if (!SqlCredentialCachePolicy.ShouldRetain(entry.Value, CaptureSqlCredentialSource(entry.Key)) && viewModel.FindById(entry.Key) is { } credentialNode)
                        sqlCredentials.RemoveRdp(credentialNode);
                foreach (var folder in EnumerateFolders(viewModel.AllRoots))
                    folder.IsExpanded = expandedFolderIds.Contains(folder.Id);
                ApplySqlWorkspaceUi();
                if (selectId.HasValue) viewModel.Selected = viewModel.FindById(selectId.Value);
                return true;
            });
        }
        catch
        {
            if (!sqlTreePublication.CanPublish(reloadRequest.Generation, generation, GetSqlWorkspaceIdentity(profile))) return false;
            throw;
        }
        finally { sqlWorkspaceReloads.Complete(reloadRequest.Generation); }
    }

    private SqlCredentialSource? CaptureSqlCredentialSource(Guid id)
    {
        var node = viewModel.FindById(id);
        var effective = viewModel.GetEffectiveSettings(id);
        if (node is null || effective is null) return null;
        var storedCredentials = GetSqlStoredCredentials(node);
        return new(effective.Protocol, node.Host, effective.Port, effective.Username, storedCredentials?.Password, storedCredentials?.GatewayPassword,
            viewModel.GetEffectiveRdpOptions(id) ?? node.RdpOptions);
    }

    private SqlStoredCredentials? GetSqlStoredCredentials(ConnectionNode node)
    {
        return sqlCredentials.GetStored(node);
    }

    private void ReplaceSqlStoredCredentials(SqlConnectionTreeReadResult loaded, string workspaceIdentity)
    {
        sqlCredentials.ReplaceSnapshot(workspaceIdentity, loaded.Credentials);
    }

    private async Task SaveSqlConnectionPropertiesAsync(ConnectionNode candidate)
    {
        long generation = sqlWorkspaceGeneration.Current;
        await sqlWorkspaceMutations.ExecuteAsync(generation,
            (writer, cancellationToken) => writer.UpdateAsync(candidate, Environment.UserName, cancellationToken),
            selectId: candidate.Id);
    }

    private void SuspendSqlWorkspaceAfterUnconfirmedMutation(string operation, Exception exception, long generation, Window? owner = null)
    {
        SqlServerProfile? affectedProfile = GetSqlWorkspaceTarget(generation);
        var route = SqlMutationOutcomeRouter.Route(SqlMutationOutcomeKind.UnknownCommit, generation,
            sqlWorkspaceGeneration.Current, viewModel.IsSqlWorkspace, affectedProfile);
        if (route.SuspendCurrentWorkspaceWrites)
        {
            InvalidatePendingSqlRefreshPublications();
            sqlRefreshFailed = true;
            sqlSchemaReady = false;
            viewModel.SuspendSqlWrites();
            ApplySqlWorkspaceUi();
            SetDatabaseStatus("SQL refresh failed", true);
        }
        DiagnosticLog.Write($"{operation} outcome could not be confirmed", exception);
        if (route.NotifyUser)
            WayPointMessageDialog.Show(owner ?? this,
                route.TargetIsCurrentWorkspace
                    ? $"WayPoint could not confirm whether {operation} completed in {route.AffectedTarget}. Writes to this workspace are suspended. Refresh or reconnect to inspect the database before retrying."
                    : $"WayPoint could not confirm whether {operation} completed in {route.AffectedTarget}. The active workspace has changed, so its write state was left untouched. Reconnect to {route.AffectedTarget} and inspect the affected records before retrying.",
                "SQL state needs refresh", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private long AdvanceSqlWorkspaceGeneration()
    {
        long previousGeneration = sqlWorkspaceGeneration.Current;
        if (sqlWorkspaceContexts.Current is { } previousWorkspace)
            sqlWorkspaceTargets[previousGeneration] = previousWorkspace.Profile;

        long generation = sqlWorkspaceGeneration.Advance();
        long oldestRetainedGeneration = generation - 64;
        foreach (long staleGeneration in sqlWorkspaceTargets.Keys.Where(key => key < oldestRetainedGeneration).ToArray())
            sqlWorkspaceTargets.Remove(staleGeneration);
        return generation;
    }

    private SqlServerProfile? GetSqlWorkspaceTarget(long generation)
    {
        if (generation == sqlWorkspaceGeneration.Current && sqlWorkspaceContexts.Current is { } currentWorkspace)
            return currentWorkspace.Profile;
        return sqlWorkspaceTargets.GetValueOrDefault(generation);
    }

    private void InvalidatePendingSqlRefreshPublications()
    {
        sqlWorkspaceReloads.Invalidate();
        sqlRefreshOperations.Invalidate();
    }

    private static string GetSqlWorkspaceIdentity(SqlServerProfile profile)
        => SqlWorkspaceKey.For(profile);

    private async Task<bool> ReloadSqlWorkspaceAfterWriteAsync(
        Guid? selectId = null,
        Guid? expandFolderId = null,
        long? expectedGeneration = null,
        Window? owner = null,
        string? failureMessage = null,
        string? failureTitle = null)
    {
        bool refreshed = false;
        void SuspendWritesAfterCommittedRefreshFailure(Exception exception)
        {
            if (expectedGeneration.HasValue && !sqlWorkspaceGeneration.IsCurrent(expectedGeneration.Value)) return;
            if (!viewModel.IsSqlWorkspace) return;
            InvalidatePendingSqlRefreshPublications();
            sqlRefreshFailed = true;
            sqlSchemaReady = false;
            viewModel.SuspendSqlWrites();
            ApplySqlWorkspaceUi();
            SetDatabaseStatus("SQL refresh failed", true);
            DiagnosticLog.Write("SQL write committed but tree reload failed", exception);
            WayPointMessageDialog.Show(owner ?? this,
                failureMessage ?? "The SQL change was saved, but WayPoint could not refresh the tree. Reconnect to the database before making another change; do not repeat the save.",
                failureTitle ?? "Refresh needed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        async Task<bool> RefreshAfterWriteAsync()
        {
            try { return await ReloadSqlWorkspaceAsync(selectId, expandFolderId); }
            catch (Exception ex) { SuspendWritesAfterCommittedRefreshFailure(ex); return false; }
        }

        if (expectedGeneration.HasValue)
        {
            bool continuationCurrent = await sqlWorkspaceGeneration.TryRunAsync(expectedGeneration.Value, async () =>
            {
                refreshed = await sqlWorkspaceRefresh.RefreshAfterCommittedWriteAsync(expectedGeneration.Value, RefreshAfterWriteAsync);
            });
            return continuationCurrent && refreshed;
        }

        long generation = sqlWorkspaceGeneration.Current;
        return await sqlWorkspaceRefresh.RefreshAfterCommittedWriteAsync(generation, RefreshAfterWriteAsync);
    }

}
