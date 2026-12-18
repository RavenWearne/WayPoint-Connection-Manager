using System.IO;
using System.Data;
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


namespace WayPoint.App;

public partial class MainWindow
{
    private static IEnumerable<ConnectionNode> EnumerateFolders(IEnumerable<ConnectionNode> nodes) { foreach (var n in nodes) { if (n.IsFolder) { yield return n; foreach (var c in EnumerateFolders(n.Children)) yield return c; } } }
    private SavedCredential? ReadSavedCredential(ConnectionNode node, int? port)
    {
        if (viewModel.IsSqlWorkspace) return null;
        if (viewModel.FindById(node.Id) is null) return null;
        try { return WindowsCredentialStore.Read(node, port, viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidDataException or InvalidOperationException)
        {
            DiagnosticLog.Write("Credential lookup failed", ex);
            return null;
        }
    }
    private bool SaveOrForgetCredential(ConnectionNode node, int? port, bool remember, string username, string password, string? gatewayPassword = null)
    {
        if (viewModel.IsSqlWorkspace) return true;
        if (viewModel.FindById(node.Id) is null) return true;
        try
        {
            if (remember)
            {
                WindowsCredentialStore.Save(node, username, password, port);
                if (gatewayPassword is not null)
                {
                    var gatewayOptions = viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions;
                    if (string.IsNullOrEmpty(gatewayPassword)) WindowsCredentialStore.DeleteGatewayPassword(node, port, gatewayOptions);
                    else WindowsCredentialStore.SaveGatewayPassword(node, gatewayPassword, port, gatewayOptions);
                }
            }
            else WindowsCredentialStore.Delete(node, port, viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
        {
            DiagnosticLog.Write("Credential storage failed", ex);
            return false;
        }
    }
    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireWritableLocalWorkspace()) return;
        if (viewModel.Selected is not { IsFolder: false } node)
        {
            if (viewModel.Selected is not { IsFolder: true } folder) return;
            ShowFolderProperties(folder); return;
        }
        ShowConnectionProperties(node, viewModel.IsSqlWorkspace ? SaveSqlConnectionPropertiesAsync : null);
    }
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireWritableLocalWorkspace()) return;
        var selected = viewModel.Selected;
        if (selected == null) return;
        var message = viewModel.IsSqlWorkspace
            ? selected.IsFolder ? $"Archive and remove '{selected.Name}' and all its descendants from SQL?" : $"Archive and remove '{selected.Name}' from SQL?"
            : selected.IsFolder ? $"Remove '{selected.Name}' and all its contents from this local connection store?" : $"Remove '{selected.Name}' from this local connection store?";
        if (WayPointMessageDialog.Show(this, message, "Remove connection", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!viewModel.IsSqlWorkspace) { viewModel.DeleteSelected(); return; }
        long generation = sqlWorkspaceGeneration.Current;
        try
        {
            var result = await sqlWorkspaceMutations.ExecuteAsync(generation,
                (writer, cancellationToken) => writer.DeleteSubtreeAsync(selected, Environment.UserName, cancellationToken));
            if (!result.RefreshSucceeded)
                SuspendSqlWorkspaceAfterCommittedMutation("SQL connection deletion", generation);
        }
        catch (SqlWorkspaceMutationRefreshException ex)
        {
            SuspendSqlWorkspaceAfterCommittedMutation("SQL connection deletion", generation, ex);
        }
        catch (Exception ex) when (ex is TimeoutException or SqlException or IOException or InvalidOperationException or DBConcurrencyException or InvalidDataException)
        {
            if (ex is TimeoutException or SqlException or IOException)
                SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection deletion", ex, generation);
            else if (generation == sqlWorkspaceGeneration.Current)
            {
                DiagnosticLog.Write("SQL connection deletion failed", ex);
                WayPointMessageDialog.Show(this, ex.Message, "SQL delete failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection deletion", ex, generation);
        }
    }

    private void SuspendSqlWorkspaceAfterCommittedMutation(string operation, long generation, Exception? refreshError = null, Window? owner = null)
    {
        SqlServerProfile? affectedProfile = GetSqlWorkspaceTarget(generation);
        var route = SqlMutationOutcomeRouter.Route(SqlMutationOutcomeKind.CommittedRefreshFailure, generation,
            sqlWorkspaceGeneration.Current, viewModel.IsSqlWorkspace, affectedProfile);
        if (route.SuspendCurrentWorkspaceWrites)
        {
            InvalidatePendingSqlRefreshPublications();
            sqlRefreshFailed = true;
            sqlSchemaReady = false;
            viewModel.SuspendSqlWrites();
            ApplySqlWorkspaceUi();
            SetDatabaseStatus("SQL refresh required", true);
        }
        if (refreshError is not null)
            DiagnosticLog.Write($"{operation} committed but its refresh failed", refreshError);
        string affectedView = route.TargetIsCurrentWorkspace
            ? "WayPoint could not refresh the current connection list. Further SQL writes are suspended."
            : "The SQL workspace changed before WayPoint could refresh its connection list.";
        if (route.NotifyUser)
            WayPointMessageDialog.Show(owner ?? this,
                $"{operation} was committed to {route.AffectedTarget}, but {affectedView} Refresh or reconnect to inspect that database before continuing; do not retry this change.",
                "Refresh required", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireLocalWorkspace()) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "WayPoint connections (*.json)|*.json", DefaultExt = ".json", FileName = "waypoint-connections.json" };
        if (dialog.ShowDialog(this) == true) try { viewModel.Export(dialog.FileName); } catch (IOException ex) { WayPointMessageDialog.Show(this, ex.Message, "Export failed"); }
    }
    private void Import_Click(object sender, RoutedEventArgs e) { if (RequireWritableLocalWorkspace()) ImportConnections(null); }
    private async void ImportConnections(Guid? destinationId)
    {
        if (!RequireWritableLocalWorkspace()) return;
        var dialog = viewModel.IsSqlWorkspace
            ? new Microsoft.Win32.OpenFileDialog { Filter = "WayPoint hosted connection imports (*.json)|*.json", CheckFileExists = true }
            : new Microsoft.Win32.OpenFileDialog { Filter = "Connection files (*.json;*.xml)|*.json;*.xml|WayPoint connections (*.json)|*.json|mRemoteNG connections (*.xml)|*.xml", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        if (viewModel.IsSqlWorkspace)
        {
            await ImportSqlConnectionsAsync(dialog.FileName, destinationId);
            return;
        }
        if (Path.GetExtension(dialog.FileName).Equals(".xml", StringComparison.OrdinalIgnoreCase) &&
            WayPointMessageDialog.Show(this, "Import supported connection settings and folder inheritance from this mRemoteNG XML file? Passwords are ignored. The first SSH connection will ask whether to trust the server key and save it in this Windows user's OpenSSH known_hosts file.", "Import mRemoteNG connections", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        try { viewModel.Import(dialog.FileName, destinationId); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or System.Xml.XmlException or ArgumentException or UnauthorizedAccessException) { WayPointMessageDialog.Show(this, ex.Message, "Import failed"); }
    }

    private async Task ImportSqlConnectionsAsync(string path, Guid? destinationId)
    {
        IReadOnlyList<WayPointImportPreviewRecord> sourceRows;
        IReadOnlyList<SqlImportPreviewRow> previewRows;
        ConnectionNode? destination = destinationId.HasValue ? viewModel.FindById(destinationId.Value) : null;
        if (destinationId.HasValue && destination is not { IsFolder: true })
        {
            WayPointMessageDialog.Show(this, "Choose a connection folder as the import destination.", "Import connections", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            sourceRows = WayPointConnectionImportFile.LoadForPreview(path);
            previewRows = BuildSqlConnectionImportPreview(sourceRows, destination);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            DiagnosticLog.Write("SQL connection import file validation failed", ex);
            WayPointMessageDialog.Show(this, ex.Message, "Import file not valid", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool containsPasswords = sourceRows.Any(row => !string.IsNullOrEmpty(row.Record?.Password));
        string target = destination is null ? "the SQL connection tree" : $"{viewModel.GetFolderDisplayPath(destination.Id)} and its specified subfolders";
        bool publicDefaultCredentialKey = containsPasswords && MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(sqlWorkspaceContexts.Current?.RootPassword);
        var previewDialog = new SqlConnectionImportPreviewDialog(this, previewRows, target, containsPasswords, publicDefaultCredentialKey);
        ApplyDialogFrame(previewDialog);
        if (previewDialog.ShowDialog() != true) return;

        IReadOnlyList<SqlConnectionImportItem> items = previewDialog.ReadyItems;
        if (items.Count == 0) return;

        long generation = sqlWorkspaceGeneration.Current;
        string? firstPassword = items.FirstOrDefault(item => !string.IsNullOrEmpty(item.Password))?.Password;
        try
        {
            await EnsureSqlCredentialKeyAsync(firstPassword, generation, CancellationToken.None);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or SqlException or IOException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            DiagnosticLog.Write("SQL connection import credential-key validation failed", ex);
            WayPointMessageDialog.Show(this, ex.Message, "Import not started", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ImportConnectionsMenuItem.IsEnabled = false;
        try
        {
            var mutation = await sqlWorkspaceMutations.ExecuteAsync(generation,
                (writer, cancellationToken) => writer.ImportConnectionsAsync(items, destination, cancellationToken),
                refreshOverride: (_, expectedGeneration) => RefreshSqlImportAndRevealAsync(items, destination?.Id, expectedGeneration));
            string operation = FormatSqlImportSummary(mutation.Value, previewDialog.DuplicateCount, previewDialog.InvalidCount);
            if (!mutation.RefreshSucceeded)
            {
                SuspendSqlWorkspaceAfterCommittedMutation(operation, generation);
                return;
            }
            WayPointMessageDialog.Show(this, operation, "Import complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (SqlWorkspaceMutationRefreshException ex)
        {
            string operation = ex.CommittedValue is SqlConnectionImportResult committed
                ? FormatSqlImportSummary(committed, previewDialog.DuplicateCount, previewDialog.InvalidCount)
                : "SQL connection import";
            SuspendSqlWorkspaceAfterCommittedMutation(operation, generation, ex);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is TimeoutException or SqlException or IOException)
        {
            SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection import", ex, generation);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DBConcurrencyException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write("SQL connection import failed and was rolled back", ex);
            WayPointMessageDialog.Show(this, ex.Message, "Import failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { ApplySqlWorkspaceUi(); }
    }

    private async Task<bool> RefreshSqlImportAndRevealAsync(
        IReadOnlyList<SqlConnectionImportItem> items, Guid? destinationFolderId, long expectedGeneration)
    {
        Guid? firstImportedId = items.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Node.SqlConstantId))?.Node.Id;
        bool refreshed = await ReloadSqlWorkspaceAfterWriteAsync(
            selectId: firstImportedId, expandFolderId: destinationFolderId, expectedGeneration: expectedGeneration);
        if (!refreshed || !sqlWorkspaceGeneration.IsCurrent(expectedGeneration) || !viewModel.IsSqlWorkspace) return false;

        viewModel.RevealImportedSqlConnections(items, destinationFolderId);
        return sqlWorkspaceGeneration.IsCurrent(expectedGeneration);
    }

    private IReadOnlyList<SqlImportPreviewRow> BuildSqlConnectionImportPreview(IReadOnlyList<WayPointImportPreviewRecord> sourceRows, ConnectionNode? destination)
    {
        var availableTemplates = templates.Load();
        var existingIdentities = FlattenImportConnections(viewModel.AllRoots)
            .Select(SqlImportIdentity.From).ToHashSet(SqlImportIdentityComparer.Instance);
        var importedIdentities = new Dictionary<SqlImportIdentity, int>(SqlImportIdentityComparer.Instance);
        var preview = new List<SqlImportPreviewRow>(sourceRows.Count);
        foreach (var sourceRow in sourceRows)
        {
            if (sourceRow.Issue is not null || sourceRow.Record is null)
            {
                preview.Add(new SqlImportPreviewRow(sourceRow.RowNumber, $"Record {sourceRow.RowNumber}", "", "", "", "—",
                    SqlImportPreviewStatus.Invalid, sourceRow.Issue ?? "The row could not be read.", null));
                continue;
            }

            WayPointImportRecord record = sourceRow.Record;
            string folderDisplay = string.IsNullOrWhiteSpace(record.FolderPath) ? "Root" : record.FolderPath.Replace('\\', '/');
            try
            {
                var folderPath = WayPointConnectionImportFile.ParseFolderPath(record.FolderPath, sourceRow.RowNumber);
                ConnectionNode node;
                if (record.TemplateName is not null)
                {
                    var matches = availableTemplates.Where(template => template.Name.Equals(record.TemplateName, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length != 1)
                        throw new InvalidDataException($"Import record {sourceRow.RowNumber} refers to a template that is not available: {record.TemplateName}.");
                    var template = matches[0];
                    var effectiveTemplate = template with
                    {
                        HostMode = string.IsNullOrWhiteSpace(record.Host) ? template.HostMode : TemplateFieldMode.PromptRequired,
                        UsernameMode = string.IsNullOrWhiteSpace(record.Username) ? template.UsernameMode : TemplateFieldMode.PromptOptional,
                        PortMode = record.Port.HasValue ? TemplateFieldMode.PromptRequired : template.PortMode
                    };
                    var inheritanceFolder = FindExistingImportFolder(destination, folderPath);
                    node = viewModel.BuildConnectionFromTemplate(effectiveTemplate, inheritanceFolder?.Id, record.Name,
                        record.Host, record.Username, record.Port);
                }
                else
                {
                    string protocol = LocalConnectionRepository.NormalizeProtocol(record.Protocol ?? settings.DefaultConnectionProtocol);
                    if (string.IsNullOrWhiteSpace(record.Host))
                        throw new InvalidDataException($"Import record {sourceRow.RowNumber} needs a host because it does not select a template with a fixed host.");
                    node = new ConnectionNode
                    {
                        Name = record.Name,
                        Protocol = protocol,
                        Host = record.Host,
                        Username = record.Username,
                        Port = record.Port,
                        InheritPort = !record.Port.HasValue,
                        InheritUsername = string.IsNullOrWhiteSpace(record.Username),
                        RdpOptions = new RdpConnectionOptions(),
                        SshOptions = new SshConnectionOptions(),
                        InheritSshOptions = protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase)
                    };
                }

                var item = new SqlConnectionImportItem(node, folderPath, record.Password);
                var identity = SqlImportIdentity.From(node);
                SqlImportPreviewStatus status;
                string details;
                if (existingIdentities.Contains(identity))
                {
                    status = SqlImportPreviewStatus.AlreadyExists;
                    details = "A matching connection is already in the current SQL tree.";
                }
                else if (importedIdentities.TryGetValue(identity, out int firstRow))
                {
                    status = SqlImportPreviewStatus.DuplicateInFile;
                    details = $"Matches import row {firstRow}.";
                }
                else
                {
                    status = SqlImportPreviewStatus.Ready;
                    details = "Ready to import.";
                    importedIdentities.Add(identity, sourceRow.RowNumber);
                }

                preview.Add(new SqlImportPreviewRow(sourceRow.RowNumber, node.Name, node.Protocol, node.Host, folderDisplay,
                    string.IsNullOrEmpty(record.Password) ? "—" : "Included", status, details,
                    status == SqlImportPreviewStatus.Ready ? item : null));
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
            {
                preview.Add(new SqlImportPreviewRow(sourceRow.RowNumber, record.Name, record.Protocol ?? "", record.Host,
                    folderDisplay, string.IsNullOrEmpty(record.Password) ? "—" : "Included", SqlImportPreviewStatus.Invalid, ex.Message, null));
            }
        }
        return Array.AsReadOnly(preview.ToArray());
    }

    private static IEnumerable<ConnectionNode> FlattenImportConnections(IEnumerable<ConnectionNode> roots)
    {
        foreach (ConnectionNode node in roots)
        {
            if (node.IsFolder)
            {
                foreach (ConnectionNode child in FlattenImportConnections(node.Children)) yield return child;
            }
            else yield return node;
        }
    }

    private ConnectionNode? FindExistingImportFolder(ConnectionNode? destination, IReadOnlyList<string> folderPath)
    {
        ConnectionNode? current = destination;
        foreach (string segment in folderPath)
        {
            IEnumerable<ConnectionNode> siblings = current is null ? viewModel.AllRoots : current.Children;
            var matches = siblings.Where(item => item.IsFolder && item.Name.Equals(segment, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) break;
            current = matches[0];
        }
        return current;
    }

    internal static string FormatSqlImportSummary(SqlConnectionImportResult result, int previewDuplicateCount = 0, int invalidCount = 0)
    {
        int skippedCount = result.SkippedDuplicateCount + previewDuplicateCount;
        string skippedDescription = previewDuplicateCount == 0
            ? $"{result.SkippedDuplicateCount:N0} existing connection{(result.SkippedDuplicateCount == 1 ? "" : "s")}"
            : $"{skippedCount:N0} existing or duplicate connection{(skippedCount == 1 ? "" : "s")}";
        string summary = $"Imported {result.ImportedCount:N0} connection{(result.ImportedCount == 1 ? "" : "s")}; {skippedDescription} skipped.";
        if (invalidCount > 0) summary += $" {invalidCount:N0} invalid record{(invalidCount == 1 ? "" : "s")} not imported.";
        if (result.CreatedFolderCount > 0)
            summary += $" Created {result.CreatedFolderCount:N0} folder{(result.CreatedFolderCount == 1 ? "" : "s")}.";
        return summary;
    }
    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireWritableLocalWorkspace()) return;
        if (!viewModel.RestoreLast()) WayPointMessageDialog.Show(this, "There is no item available to restore, or its original folder is unavailable.", "Undo delete", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void NewConnection_Click(object sender, RoutedEventArgs e) { if (RequireWritableLocalWorkspace()) ShowCreateDialog(false); }
    private void NewFolder_Click(object sender, RoutedEventArgs e) { if (RequireWritableLocalWorkspace()) ShowCreateDialog(true); }
    private void NewFolderUnder(Guid folderId) { if (RequireWritableLocalWorkspace()) ShowCreateDialog(true, folderId); }
    private void QuickConnect_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window { Title = "Quick Connect", Owner = this, Width = 520, Height = 650, MinWidth = 480, MinHeight = 500, ResizeMode = ResizeMode.CanResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Connect without saving", FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        var protocol = NameControl(new ComboBox { ItemsSource = new[] { "RDP", "SSH" }, SelectedItem = settings.DefaultConnectionProtocol, Margin = new Thickness(0, 3, 0, 8) }, "Protocol");
        var name = AddSettingField(panel, "Display name (optional)", "");
        var host = AddSettingField(panel, "Hostname / IP", "");
        var port = AddSettingField(panel, "Port", string.Equals(protocol.SelectedItem?.ToString(), "SSH", StringComparison.OrdinalIgnoreCase) ? "22" : "3389");
        var username = AddSettingField(panel, "Username (optional)", "");
        panel.Children.Insert(1, new TextBlock { Text = "Protocol", Margin = new Thickness(0, 2, 0, 2) }); panel.Children.Insert(2, protocol);

        var rdpOptionsPanel = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
        var domain = AddSettingField(rdpOptionsPanel, "Domain (optional)", "");
        var gatewayHost = AddSettingField(rdpOptionsPanel, "RD Gateway hostname (optional)", "");
        var useConnectionCredentials = new CheckBox { Content = "Use the remote computer credentials for the gateway", IsChecked = true, Margin = new Thickness(0, 7, 0, 5) };
        rdpOptionsPanel.Children.Add(useConnectionCredentials);
        var gatewayUsername = AddSettingField(rdpOptionsPanel, "Gateway username (optional)", "");
        var gatewayDomain = AddSettingField(rdpOptionsPanel, "Gateway domain (optional)", "");
        var gatewayPasswordLabel = new TextBlock { Text = "Gateway password (optional)", Margin = new Thickness(0, 6, 0, 2) };
        var gatewayPassword = NameControl(new PasswordBox { Margin = new Thickness(0, 3, 0, 6) }, "Gateway password");
        rdpOptionsPanel.Children.Add(gatewayPasswordLabel);
        rdpOptionsPanel.Children.Add(gatewayPassword);
        var gatewayHint = new TextBlock { Text = "Gateway credentials are used for this connection only and are never saved.", TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 2, 0, 4) };
        gatewayHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        rdpOptionsPanel.Children.Add(gatewayHint);
        void UpdateGatewayFields()
        {
            bool gatewayConfigured = !string.IsNullOrWhiteSpace(gatewayHost.Text);
            useConnectionCredentials.IsEnabled = gatewayConfigured;
            bool separateCredentials = gatewayConfigured && useConnectionCredentials.IsChecked != true;
            gatewayUsername.IsEnabled = gatewayDomain.IsEnabled = gatewayPassword.IsEnabled = separateCredentials;
            gatewayPasswordLabel.IsEnabled = separateCredentials;
        }
        gatewayHost.TextChanged += (_, _) => UpdateGatewayFields();
        useConnectionCredentials.Checked += (_, _) => UpdateGatewayFields();
        useConnectionCredentials.Unchecked += (_, _) => UpdateGatewayFields();
        UpdateGatewayFields();
        panel.Children.Add(rdpOptionsPanel);
        string initialProtocol = protocol.SelectedItem?.ToString() ?? "RDP";
        protocol.SelectionChanged += (_, _) =>
        {
            string next = protocol.SelectedItem?.ToString() ?? "RDP";
            if (int.TryParse(port.Text, out int currentPort))
            {
                int priorDefault = initialProtocol == "SSH" ? 22 : 3389;
                if (currentPort == priorDefault) port.Text = next == "SSH" ? "22" : "3389";
            }
            initialProtocol = next;
            rdpOptionsPanel.Visibility = next == "RDP" ? Visibility.Visible : Visibility.Collapsed;
        };
        rdpOptionsPanel.Visibility = initialProtocol == "RDP" ? Visibility.Visible : Visibility.Collapsed;
        var connect = new Button { Content = "Continue", IsDefault = true, MinWidth = 100, MinHeight = 34, Style = (Style)FindResource("PrimaryButton") };
        connect.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(host.Text)) { WayPointMessageDialog.Show(dialog, "Enter a host name or address.", "Quick Connect"); return; }
            if (!int.TryParse(port.Text, out int portNumber) || portNumber is < 1 or > 65535) { WayPointMessageDialog.Show(dialog, "Enter a valid port from 1 to 65535.", "Quick Connect"); return; }
            var itemName = string.IsNullOrWhiteSpace(name.Text) ? host.Text.Trim() : name.Text.Trim();
            string selectedProtocol = protocol.SelectedItem as string ?? settings.DefaultConnectionProtocol;
            bool isRdp = ConnectionProtocolResolver.Resolve(selectedProtocol) == ConnectionProtocolKind.Rdp;
            bool separateGatewayCredentials = isRdp && !string.IsNullOrWhiteSpace(gatewayHost.Text) && useConnectionCredentials.IsChecked != true;
            if (QuickConnectGatewayValidation.HasGatewayDetailsWithoutHost(
                    isRdp, gatewayHost.Text, gatewayUsername.Text, gatewayDomain.Text, gatewayPassword.Password))
            { WayPointMessageDialog.Show(dialog, "Enter the RD Gateway hostname before adding separate gateway credentials.", "Quick Connect"); return; }
            var rdp = new RdpConnectionOptions(
                Domain: domain.Text.Trim(),
                RedirectClipboard: settings.DefaultRdpClipboard,
                GatewayHost: gatewayHost.Text.Trim(),
                GatewayUsage: string.IsNullOrWhiteSpace(gatewayHost.Text) ? RdpGatewayUsageMethod.Direct : RdpGatewayUsageMethod.Always,
                GatewayAuthentication: RdpGatewayAuthentication.Password,
                GatewayUsername: separateGatewayCredentials ? gatewayUsername.Text.Trim() : "",
                GatewayDomain: separateGatewayCredentials ? gatewayDomain.Text.Trim() : "",
                UseConnectionCredentials: !separateGatewayCredentials);
            var connection = new ConnectionNode
            {
                Name = itemName,
                Protocol = selectedProtocol,
                Host = host.Text.Trim(),
                Port = portNumber,
                Username = username.Text.Trim(),
                RdpOptions = rdp
            };
            string? oneTimeGatewayPassword = separateGatewayCredentials && !string.IsNullOrEmpty(gatewayPassword.Password) ? gatewayPassword.Password : null;
            gatewayPassword.Clear();
            dialog.Close();
            switch (ConnectionProtocolResolver.Resolve(connection.Protocol))
            {
                case ConnectionProtocolKind.Ssh: ShowSshConnection(connection); break;
                case ConnectionProtocolKind.Rdp: ShowRdpConnection(connection, initialGatewayPassword: oneTimeGatewayPassword); break;
                default: WayPointMessageDialog.Show(dialog, "Quick Connect supports RDP and SSH.", "Protocol unavailable", MessageBoxButton.OK, MessageBoxImage.Information); break;
            }
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 10, 24, 18) };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(); actions.Children.Add(cancel); actions.Children.Add(connect);
        dialog.Content = CreateScrollableDialogLayout(panel, actions);
        dialog.Loaded += (_, _) => host.Focus();
        ApplyDialogFrame(dialog); dialog.ShowDialog();
    }
    private void ShowCreateDialog(bool folder, Guid? destinationFolderOverride = null)
    {
        var dialog = new Window { Title = folder ? "New folder" : "New connection", Owner = this, Width = folder ? 520 : 580, Height = folder ? 390 : 680, MinWidth = folder ? 480 : 540, MinHeight = folder ? 360 : 600, ResizeMode = folder ? ResizeMode.NoResize : ResizeMode.CanResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var dialogCancellation = new CancellationTokenSource();
        bool saveInProgress = false;
        dialog.Closed += (_, _) =>
        {
            dialogCancellation.Cancel();
            if (!saveInProgress) dialogCancellation.Dispose();
        };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = folder ? "New folder" : "New connection", FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        panel.Children.Add(new TextBlock { Text = "Name", Margin = new Thickness(0, 0, 0, 5) });
        var name = new TextBox(); System.Windows.Automation.AutomationProperties.SetName(name, "Name"); panel.Children.Add(name);
        Guid? defaultDestinationId = destinationFolderOverride ?? (viewModel.Selected is { } selected
            ? selected.IsFolder ? selected.Id : viewModel.GetParentFolderId(selected.Id)
            : null);
        var destinations = new List<FolderCreateDestination> { new(null, "Top level") };
        destinations.AddRange(EnumerateFolders(viewModel.AllRoots)
            .Select(item => new FolderCreateDestination(item.Id, viewModel.GetFolderDisplayPath(item.Id))));
        var destinationPicker = new ComboBox
        {
            ItemsSource = destinations,
            DisplayMemberPath = nameof(FolderCreateDestination.Label),
            SelectedItem = destinations.FirstOrDefault(item => item.Id == defaultDestinationId) ?? destinations[0],
            MinHeight = 34,
            Margin = new Thickness(0, 5, 0, 0)
        };
        var destinationLabel = new TextBlock { Text = "Destination folder", Margin = new Thickness(0, 12, 0, 2) };
        destinationPicker = NameControl(destinationPicker, "Destination folder", destinationLabel);
        panel.Children.Add(destinationLabel);
        panel.Children.Add(destinationPicker);
        var protocol = NameControl(new ComboBox { ItemsSource = new[] { "RDP", "SSH", "HTTPS", "HTTP", "VNC", "Telnet" }, SelectedItem = settings.DefaultConnectionProtocol, Padding = new Thickness(6), Margin = new Thickness(0, 5, 0, 0) }, "Protocol");
        var host = NameControl(new TextBox { Margin = new Thickness(0, 5, 0, 0) }, "Host");
        var port = NameControl(new TextBox { Margin = new Thickness(0, 5, 0, 0) }, "Port");
        var username = NameControl(new TextBox(), "Username");
        var rememberCredential = new CheckBox { Content = "Save password in this Windows user's Credential Manager", Margin = new Thickness(0, 10, 0, 2) };
        var credentialPasswordLabel = new TextBlock { Text = "Credential Manager password", Margin = new Thickness(0, 2, 0, 2), Visibility = Visibility.Collapsed };
        var password = NameControl(new PasswordBox { IsEnabled = false, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 6) }, "Credential Manager password");
        AutomationProperties.SetName(credentialPasswordLabel, "Credential Manager password");
        AutomationProperties.SetLabeledBy(password, credentialPasswordLabel);
        rememberCredential.Checked += (_, _) => { credentialPasswordLabel.Visibility = Visibility.Visible; password.Visibility = Visibility.Visible; password.IsEnabled = true; password.Focus(); };
        rememberCredential.Unchecked += (_, _) => { password.IsEnabled = false; password.Visibility = Visibility.Collapsed; credentialPasswordLabel.Visibility = Visibility.Collapsed; password.Clear(); };
        var sshOptions = new SshConnectionOptions();
        var sshPin = NameControl(new TextBox { ToolTip = "Optional SHA-256 hex pin. Leave blank for first-use trust saved in the Windows user's OpenSSH known_hosts file." }, "Optional explicit SSH host-key pin");
        var sshTimeout = NameControl(new TextBox { Text = sshOptions.ConnectionTimeoutSeconds.ToString() }, "SSH connection timeout in seconds");
        var sshKeepAlive = NameControl(new TextBox { Text = sshOptions.KeepAliveIntervalSeconds.ToString(), ToolTip = "0 disables keep-alive packets" }, "SSH keep-alive interval in seconds");
        var sshTerminalType = NameControl(new TextBox { Text = sshOptions.TerminalType }, "SSH terminal type");
        var sshColumns = NameControl(new TextBox { Text = sshOptions.TerminalColumns.ToString() }, "SSH terminal columns");
        var sshRows = NameControl(new TextBox { Text = sshOptions.TerminalRows.ToString() }, "SSH terminal rows");
        var sshAdvancedPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        sshAdvancedPanel.Children.Add(new TextBlock { Text = "SSH host verification", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 4) });
        sshAdvancedPanel.Children.Add(new TextBlock { Text = "Optional explicit SHA-256 pin (leave blank for first-use trust)", Margin = new Thickness(0, 4, 0, 2) }); sshAdvancedPanel.Children.Add(sshPin);
        sshAdvancedPanel.Children.Add(new TextBlock { Text = "Connection timeout (seconds)", Margin = new Thickness(0, 8, 0, 2) }); sshAdvancedPanel.Children.Add(sshTimeout);
        sshAdvancedPanel.Children.Add(new TextBlock { Text = "Keep-alive interval (seconds; 0 disables)", Margin = new Thickness(0, 8, 0, 2) }); sshAdvancedPanel.Children.Add(sshKeepAlive);
        sshAdvancedPanel.Children.Add(new TextBlock { Text = "Terminal type", Margin = new Thickness(0, 8, 0, 2) }); sshAdvancedPanel.Children.Add(sshTerminalType);
        sshAdvancedPanel.Children.Add(new TextBlock { Text = "Terminal columns", Margin = new Thickness(0, 8, 0, 2) }); sshAdvancedPanel.Children.Add(sshColumns);
        sshAdvancedPanel.Children.Add(new TextBlock { Text = "Terminal rows", Margin = new Thickness(0, 8, 0, 2) }); sshAdvancedPanel.Children.Add(sshRows);
        var sshAdvanced = new Expander { Header = "SSH security and terminal", Content = sshAdvancedPanel, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        var rdpSettingsEnabled = new CheckBox { Content = "Use these RDP display, gateway, and device settings", Margin = new Thickness(0, 3, 0, 8) };
        var rdpPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        var rdpDomain = AddSettingField(rdpPanel, "Domain", "");
        var rdpDimensions = CreateDisplaySizeFields("", "", out var rdpWidth, out var rdpHeight);
        rdpPanel.Children.Add(rdpDimensions);
        var rdpSmartSizing = new CheckBox { Content = "Scale remote image to fit the window", Margin = new Thickness(0, 3, 0, 6) };
        rdpPanel.Children.Add(rdpSmartSizing);
        rdpPanel.Children.Add(new TextBlock { Text = "Colour depth", Margin = new Thickness(0, 3, 0, 2) });
        var rdpDepth = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.ColorDepth, DisplayMemberPath = nameof(RdpChoice<int>.Label), SelectedValuePath = nameof(RdpChoice<int>.Value), SelectedValue = 32, Margin = new Thickness(0, 3, 0, 6) }, "RDP colour depth");
        rdpPanel.Children.Add(rdpDepth);
        var rdpClipboard = new CheckBox { Content = "Clipboard redirection", IsChecked = settings.DefaultRdpClipboard };
        var rdpDrives = new CheckBox { Content = "Drive redirection" };
        var rdpPrinters = new CheckBox { Content = "Printer redirection" };
        rdpPanel.Children.Add(rdpClipboard); rdpPanel.Children.Add(rdpDrives); rdpPanel.Children.Add(rdpPrinters);
        var rdpGatewayUsage = NameControl(new ComboBox { ItemsSource = new[] { "Do not use", "Always use", "Detect automatically", "Use Windows default", "Bypass for local addresses" }, SelectedIndex = 0, Margin = new Thickness(0, 3, 0, 6) }, "RDP gateway usage");
        rdpPanel.Children.Add(new TextBlock { Text = "Gateway usage", Margin = new Thickness(0, 3, 0, 2) }); rdpPanel.Children.Add(rdpGatewayUsage);
        var rdpGatewayHost = AddSettingField(rdpPanel, "RD Gateway host", "");
        var rdpGatewayAuthentication = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.GatewayAuthentication, DisplayMemberPath = nameof(RdpChoice<RdpGatewayAuthentication>.Label), SelectedValuePath = nameof(RdpChoice<RdpGatewayAuthentication>.Value), SelectedValue = RdpGatewayAuthentication.Password, Margin = new Thickness(0, 3, 0, 6) }, "RDP gateway authentication");
        rdpPanel.Children.Add(new TextBlock { Text = "Gateway authentication", Margin = new Thickness(0, 3, 0, 2) }); rdpPanel.Children.Add(rdpGatewayAuthentication);
        var rdpGatewayUseConnectionCredentials = new CheckBox { Content = "Use the remote computer credentials", IsChecked = true, Margin = new Thickness(0, 5, 0, 5) };
        rdpPanel.Children.Add(rdpGatewayUseConnectionCredentials);
        var rdpGatewayUsername = AddSettingField(rdpPanel, "RD Gateway username", "");
        var rdpGatewayDomain = AddSettingField(rdpPanel, "RD Gateway domain", "");
        var rdpAudio = NameControl(new ComboBox { ItemsSource = RdpOptionChoices.AudioRedirection, DisplayMemberPath = nameof(RdpChoice<RdpAudioRedirection>.Label), SelectedValuePath = nameof(RdpChoice<RdpAudioRedirection>.Value), SelectedValue = RdpAudioRedirection.PlayOnClient, Margin = new Thickness(0, 3, 0, 6) }, "RDP audio output");
        var rdpMicrophone = new CheckBox { Content = "Redirect microphone" };
        var rdpNla = new CheckBox { Content = "Network Level Authentication", IsChecked = true };
        var rdpMultimon = new CheckBox { Content = "Use multiple monitors" };
        rdpPanel.Children.Add(new TextBlock { Text = "Audio output", Margin = new Thickness(0, 3, 0, 2) }); rdpPanel.Children.Add(rdpAudio);
        rdpPanel.Children.Add(rdpMicrophone); rdpPanel.Children.Add(rdpNla); rdpPanel.Children.Add(rdpMultimon);
        rdpPanel.Children.Insert(0, rdpSettingsEnabled);
        void UpdateRdpSettingsEnabled()
        {
            foreach (UIElement element in rdpPanel.Children)
                if (!ReferenceEquals(element, rdpSettingsEnabled)) element.IsEnabled = rdpSettingsEnabled.IsChecked == true;
            bool separateGatewayIdentity = rdpSettingsEnabled.IsChecked == true && rdpGatewayUseConnectionCredentials.IsChecked != true;
            rdpGatewayUsername.IsEnabled = separateGatewayIdentity;
            rdpGatewayDomain.IsEnabled = separateGatewayIdentity;
        }
        rdpSettingsEnabled.Checked += (_, _) => UpdateRdpSettingsEnabled();
        rdpSettingsEnabled.Unchecked += (_, _) => UpdateRdpSettingsEnabled();
        rdpGatewayUseConnectionCredentials.Checked += (_, _) => UpdateRdpSettingsEnabled();
        rdpGatewayUseConnectionCredentials.Unchecked += (_, _) => UpdateRdpSettingsEnabled();
        UpdateRdpSettingsEnabled();
        var rdpAdvanced = new Expander { Header = "RDP display and device options", Content = rdpPanel, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        if (!folder)
        {
            if (viewModel.IsSqlWorkspace)
            {
                rememberCredential.Content = "Store password encrypted in the SQL connection record";
                credentialPasswordLabel.Text = "Connection password";
                AutomationProperties.SetName(password, "Connection password");
                AutomationProperties.SetLabeledBy(password, credentialPasswordLabel);
            }
            panel.Children.Add(new TextBlock { Text = "Protocol", Margin = new Thickness(0, 12, 0, 0) }); panel.Children.Add(protocol);
            panel.Children.Add(new TextBlock { Text = "Host", Margin = new Thickness(0, 12, 0, 0) }); panel.Children.Add(host);
            panel.Children.Add(new TextBlock { Text = "Port", Margin = new Thickness(0, 12, 0, 0) }); panel.Children.Add(port);
            panel.Children.Add(new TextBlock { Text = "Username", Margin = new Thickness(0, 12, 0, 0) }); panel.Children.Add(username);
            panel.Children.Add(rememberCredential); panel.Children.Add(credentialPasswordLabel); panel.Children.Add(password);
            panel.Children.Add(sshAdvanced);
            panel.Children.Add(rdpAdvanced);
        }
        int DefaultPort(string selectedProtocol) => selectedProtocol switch { "RDP" => 3389, "SSH" => 22, "HTTP" => 80, "HTTPS" => 443, "Telnet" => 23, "VNC" => 5900, _ => 3389 };
        string currentProtocol = protocol.SelectedItem?.ToString() ?? settings.DefaultConnectionProtocol;
        port.Text = DefaultPort(currentProtocol).ToString();
        sshAdvanced.Visibility = currentProtocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        protocol.SelectionChanged += (_, _) =>
        {
            string nextProtocol = protocol.SelectedItem?.ToString() ?? "RDP";
            if (int.TryParse(port.Text, out int currentPort) && currentPort == DefaultPort(currentProtocol))
                port.Text = DefaultPort(nextProtocol).ToString();
            currentProtocol = nextProtocol;
            sshAdvanced.Visibility = currentProtocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
            rdpAdvanced.Visibility = currentProtocol.Equals("RDP", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
            rememberCredential.Visibility = currentProtocol is "RDP" or "SSH" ? Visibility.Visible : Visibility.Collapsed;
            if (rememberCredential.Visibility != Visibility.Visible) rememberCredential.IsChecked = false;
        };
        rdpAdvanced.Visibility = currentProtocol.Equals("RDP", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        rememberCredential.Visibility = currentProtocol is "RDP" or "SSH" ? Visibility.Visible : Visibility.Collapsed;
        if (!folder)
            panel.Children.Add(new TextBlock { Text = viewModel.IsSqlWorkspace ? "Connection details are written to the connected mRemoteNG tables. Passwords are encrypted with the connection-list key before SQL storage." : "Connection settings are saved locally. Passwords are stored only in Windows Credential Manager when enabled.", Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 10, 24, 18) };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        dialog.Closing += (_, e) =>
        {
            if (!saveInProgress) return;
            e.Cancel = true;
            WayPointMessageDialog.Show(dialog, "The save is still running. Wait for it to finish before closing this window.", "Save in progress", MessageBoxButton.OK, MessageBoxImage.Information);
        };
        var save = new Button { Content = "Create", MinWidth = 90, MinHeight = 34, IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        save.Click += async (_, _) =>
        {
            saveInProgress = true;
            cancel.IsEnabled = false;
            save.IsEnabled = false;
            long? sqlGeneration = null;
            bool sqlMutationCommitted = false;
            bool sqlMutationOutcomeUnknown = false;
            try
            {
                int? portValue = folder || string.IsNullOrWhiteSpace(port.Text) ? null : int.Parse(port.Text);
                string selectedProtocol = folder ? "Folder" : protocol.SelectedItem?.ToString() ?? "RDP";
                var sshProfile = new SshConnectionOptions(int.Parse(sshTimeout.Text), int.Parse(sshKeepAlive.Text), sshTerminalType.Text.Trim(), int.Parse(sshColumns.Text), int.Parse(sshRows.Text));
                if (!folder && rememberCredential.IsChecked == true && string.IsNullOrWhiteSpace(username.Text))
                    throw new ArgumentException("Enter a username before saving a credential.");
                if (!folder && rememberCredential.IsChecked == true && string.IsNullOrEmpty(password.Password))
                    throw new ArgumentException("Enter a password or turn off secure password storage.");
                RdpConnectionOptions? rdpProfile = null;
                if (!folder && selectedProtocol == "RDP" && rdpSettingsEnabled.IsChecked == true)
                {
                    int width = string.IsNullOrWhiteSpace(rdpWidth.Text) ? 0 : int.Parse(rdpWidth.Text);
                    int height = string.IsNullOrWhiteSpace(rdpHeight.Text) ? 0 : int.Parse(rdpHeight.Text);
                    rdpProfile = new RdpConnectionOptions(rdpDomain.Text.Trim(), width, height, RdpOptionChoices.GetColorDepth(rdpDepth.SelectedValue), rdpClipboard.IsChecked == true,
                        rdpDrives.IsChecked == true, rdpPrinters.IsChecked == true, rdpGatewayHost.Text.Trim(), (RdpGatewayUsageMethod)Math.Max(0, rdpGatewayUsage.SelectedIndex),
                        rdpGatewayAuthentication.SelectedValue is RdpGatewayAuthentication gatewayAuth ? gatewayAuth : RdpGatewayAuthentication.Password,
                        rdpAudio.SelectedValue is RdpAudioRedirection audioMode ? audioMode : RdpAudioRedirection.PlayOnClient,
                        rdpMicrophone.IsChecked == true, rdpNla.IsChecked == true, rdpMultimon.IsChecked == true,
                        rdpGatewayUsername.Text.Trim(), rdpGatewayDomain.Text.Trim(), rdpGatewayUseConnectionCredentials.IsChecked == true, rdpSmartSizing.IsChecked == true);
                }
                var destinationFolderId = (destinationPicker.SelectedItem as FolderCreateDestination)?.Id;
                if (viewModel.IsSqlWorkspace)
                {
                    long generation = sqlWorkspaceGeneration.Current;
                    sqlGeneration = generation;
                    string? sqlCredentialPassword = !folder && rememberCredential.IsChecked == true ? password.Password : null;
                    var sqlConnection = new ConnectionNode
                    {
                        Name = name.Text.Trim(), Protocol = selectedProtocol, Host = folder ? "" : host.Text.Trim(), Port = portValue,
                        DefaultPort = folder ? portValue : null, Username = folder ? "" : username.Text.Trim(),
                        DefaultUsername = folder ? username.Text.Trim() : "", HostKeyFingerprint = folder ? "" : sshPin.Text.Trim(),
                        SshOptions = sshProfile, InheritSshOptions = selectedProtocol.Equals("SSH", StringComparison.OrdinalIgnoreCase),
                        RdpOptions = rdpProfile ?? new RdpConnectionOptions(RedirectClipboard: settings.DefaultRdpClipboard), DefaultRdpOptions = folder ? rdpProfile : null,
                        InheritRdpOptions = rdpProfile is null
                    };
                    await EnsureSqlCredentialKeyAsync(sqlCredentialPassword, generation, dialogCancellation.Token);
                    if (generation != sqlWorkspaceGeneration.Current)
                        throw new OperationCanceledException("The SQL workspace changed before the new connection could be written.");
                    ConnectionNode? destination = destinationFolderId.HasValue ? viewModel.FindById(destinationFolderId.Value) : null;
                    save.IsEnabled = false;
                    var result = await sqlWorkspaceMutations.ExecuteAsync(generation,
                        (writer, cancellationToken) => writer.CreateWithCredentialsAsync(sqlConnection, destination, Environment.UserName,
                            new SqlCredentialWriteInput(sqlCredentialPassword, null), cancellationToken),
                        selectId: sqlConnection.Id, cancellationToken: dialogCancellation.Token);
                    sqlMutationCommitted = true;
                    if (!result.RefreshSucceeded)
                        SuspendSqlWorkspaceAfterCommittedMutation("SQL connection creation", generation, owner: dialog);
                }
                else
                {
                    var connection = viewModel.AddLocalToFolder(name.Text, selectedProtocol, host.Text, destinationFolderId, portValue, username.Text, sshPin.Text, sshProfile, rdpProfile, settings.DefaultRdpClipboard);
                    int credentialPort = portValue ?? DefaultPort(selectedProtocol);
                    if (!folder && rememberCredential.IsChecked == true && !SaveOrForgetCredential(connection, credentialPort, true, username.Text, password.Password))
                        WayPointMessageDialog.Show(dialog, "The connection was created, but Windows Credential Manager could not store the password. You can retry from the connection's sign-in dialog.", "Credential storage", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                password.Clear();
                saveInProgress = false;
                dialog.Close();
            }
            catch (OperationCanceledException) { }
            catch (SqlWorkspaceMutationRefreshException ex)
            {
                sqlMutationCommitted = true;
                if (sqlGeneration is long generation)
                    SuspendSqlWorkspaceAfterCommittedMutation("SQL connection creation", generation, ex, dialog);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or IOException or TimeoutException or SqlException or DBConcurrencyException or InvalidOperationException or InvalidDataException)
            {
                if (sqlGeneration.HasValue && (ex is IOException or TimeoutException or SqlException))
                {
                    sqlMutationOutcomeUnknown = true;
                    SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection creation", ex, sqlGeneration.Value, dialog);
                }
                else WayPointMessageDialog.Show(dialog, ex.Message, "Check details", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) when (sqlGeneration.HasValue)
            {
                sqlMutationOutcomeUnknown = true;
                SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection creation", ex, sqlGeneration.Value, dialog);
            }
            finally
            {
                if (sqlMutationCommitted)
                {
                    // A successful SQL write is never offered as a retryable form
                    // failure, even if reporting the stale view itself fails.
                    password.Clear();
                    saveInProgress = false;
                    if (dialog.IsVisible) dialog.Close();
                }
                else
                {
                    saveInProgress = false;
                    if (!dialog.IsVisible) dialogCancellation.Dispose();
                    if (dialog.IsVisible)
                    {
                        save.IsEnabled = !sqlMutationOutcomeUnknown;
                        cancel.IsEnabled = true;
                    }
                }
            }
        };
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        var dialogLayout = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        dialogLayout.Children.Add(buttons);
        dialogLayout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        dialog.Content = dialogLayout;
        dialog.Loaded += (_, _) => name.Focus();
        ApplyDialogFrame(dialog); dialog.ShowDialog();
    }

}
