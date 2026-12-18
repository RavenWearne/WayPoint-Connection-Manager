using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using RemoteViewing.WPF;
using Microsoft.Win32;
using Microsoft.Data.SqlClient;
using System.ComponentModel;
using System.Data;

namespace WayPoint.App;

public partial class MainWindow : Window
{
    private sealed record FolderMoveDestination(Guid Id, string Label) { public override string ToString() => Label; }
    private sealed record FolderCreateDestination(Guid? Id, string Label) { public override string ToString() => Label; }
    private readonly WorkspaceViewModel viewModel = new();
    private readonly SqlWorkspaceCredentialStore sqlCredentials = new();
    private readonly SqlWorkspaceContextStore sqlWorkspaceContexts = new();
    private readonly SqlWorkspaceTreeLoader sqlWorkspaceTreeLoader = new();
    private readonly SqlTreePublicationGate sqlTreePublication;
    private string? sqlWorkspacePreferenceKey;
    private readonly WorkspaceGenerationGate sqlWorkspaceGeneration = new();
    // Keep only non-secret target profiles for generations that have been left
    // behind, so late SQL write outcomes can identify their original database.
    private readonly Dictionary<long, SqlServerProfile> sqlWorkspaceTargets = [];
    private readonly WorkspaceSwitchAttemptGate sqlWorkspaceSwitchAttempts = new();
    private readonly LatestRequestGate sqlWorkspaceReloads = new();
    private readonly ExclusiveOperationGate sqlRefreshOperations = new();
    private readonly SqlWorkspaceRefreshCoordinator sqlWorkspaceRefresh;
    private readonly SqlWorkspaceMutationCoordinator sqlWorkspaceMutations;
    private bool sqlSchemaReady;
    private readonly DetachedSessionWindowRegistry detachedSessionRegistry;
    private string theme = "Dark";
    private System.Windows.Point dragOrigin;
    private ConnectionNode? activeDropNode;
    private TreeDropPlacement activeDropPlacement;
    private double lastTreeWidth = 300;
    private bool isFullscreen;
    private bool navigationMenuExpanded;
    private int navigationMenuAnimationGeneration;
    private bool suppressShutdownPersistence;
    private bool shutdownConfirmed;
    private bool sqlRefreshFailed;
    private string? sqlWorkspaceRevision;
    private readonly System.Windows.Threading.DispatcherTimer sqlAutoRefreshTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly System.Windows.Threading.DispatcherTimer treeDragAutoScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private const double TreeDragAutoScrollEdge = 34;
    private Guid? treeDragSourceId;
    private System.Windows.Point treeDragPosition;
    private int treeDragScrollDirection;
    private bool shutdownInProgress;
    private WindowState preFullscreenState = WindowState.Normal;
    private readonly ApplicationSettingsStore settingsStore = new(WorkspacePaths.File("settings.json"));
    private WindowWorkAreaBehavior? maximizeWorkAreaBehavior;
    private void ApplyMenuIcons()
    {
        foreach (var topLevel in AppMenuBar.Items.OfType<MenuItem>())
        foreach (var item in topLevel.Items.OfType<MenuItem>())
        {
            if (item.HasItems || item.Header is not string label) continue;
            string? glyph = label switch
            {
                var value when value.StartsWith("New connection from template", StringComparison.OrdinalIgnoreCase) => "\uE8D2",
                var value when value.StartsWith("New connection", StringComparison.OrdinalIgnoreCase) => "\uE710",
                var value when value.StartsWith("New folder", StringComparison.OrdinalIgnoreCase) => "\uE8B7",
                var value when value.StartsWith("Database diagnostics", StringComparison.OrdinalIgnoreCase) => "\uE9CE",
                var value when value.StartsWith("Test database", StringComparison.OrdinalIgnoreCase) => "\uE9D9",
                var value when value.StartsWith("Remote Desktop environment", StringComparison.OrdinalIgnoreCase) => "\uE7F4",
                var value when value.StartsWith("Check for duplicate connections", StringComparison.OrdinalIgnoreCase) => "\uE8E6",
                var value when value.StartsWith("Database", StringComparison.OrdinalIgnoreCase) => "\uE80A",
                var value when value.StartsWith("Import", StringComparison.OrdinalIgnoreCase) => "\uE8B5",
                var value when value.StartsWith("Export", StringComparison.OrdinalIgnoreCase) => "\uE8B6",
                var value when value.StartsWith("Switch workspace", StringComparison.OrdinalIgnoreCase) => "\uE8B7",
                var value when value.StartsWith("Undo", StringComparison.OrdinalIgnoreCase) => "\uE7A7",
                var value when value.StartsWith("Exit", StringComparison.OrdinalIgnoreCase) => "\uE8BB",
                var value when value.StartsWith("Favorites", StringComparison.OrdinalIgnoreCase) => "\uE734",
                var value when value.StartsWith("Recently", StringComparison.OrdinalIgnoreCase) => "\uE823",
                var value when value.StartsWith("Active sessions", StringComparison.OrdinalIgnoreCase) => "\uE8D4",
                var value when value.StartsWith("Recycle", StringComparison.OrdinalIgnoreCase) => "\uE74D",
                var value when value.StartsWith("Activity history", StringComparison.OrdinalIgnoreCase) => "\uE823",
                var value when value.StartsWith("Toggle connection tree", StringComparison.OrdinalIgnoreCase) => "\uE8FD",
                var value when value.StartsWith("Show toolbar", StringComparison.OrdinalIgnoreCase) => "\uE7F4",
                var value when value.StartsWith("Show status bar", StringComparison.OrdinalIgnoreCase) => "\uE996",
                var value when value.StartsWith("Appearance", StringComparison.OrdinalIgnoreCase) => "\uE771",
                var value when value.StartsWith("Fullscreen", StringComparison.OrdinalIgnoreCase) => "\uE740",
                var value when value.StartsWith("Reset layout", StringComparison.OrdinalIgnoreCase) => "\uE72C",
                var value when value.StartsWith("Quick connect", StringComparison.OrdinalIgnoreCase) => "\uE774",
                var value when value.StartsWith("Manage templates", StringComparison.OrdinalIgnoreCase) => "\uE8D2",
                var value when value.StartsWith("Credential manager", StringComparison.OrdinalIgnoreCase) => "\uE72E",
                var value when value.StartsWith("Backup", StringComparison.OrdinalIgnoreCase) => "\uE74E",
                var value when value.StartsWith("Settings", StringComparison.OrdinalIgnoreCase) => "\uE713",
                var value when value.StartsWith("Documentation", StringComparison.OrdinalIgnoreCase) => "\uE8A5",
                var value when value.StartsWith("Check for updates", StringComparison.OrdinalIgnoreCase) => "\uE895",
                var value when value.StartsWith("About", StringComparison.OrdinalIgnoreCase) => "\uE946",
                var value when value.StartsWith("Keyboard", StringComparison.OrdinalIgnoreCase) => "\uE765",
                var value when value.StartsWith("View logs", StringComparison.OrdinalIgnoreCase) => "\uE9D9",
                var value when value.StartsWith("All connections", StringComparison.OrdinalIgnoreCase) => "\uE8FD",
                _ => null
            };
            if (glyph is null) continue;
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 14,
                Width = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            item.Icon = icon;
        }
    }
    private void ApplyWindowChrome()
    {
        WindowBackdrop.Apply(this, dark: !IsLightTheme(), WindowBackdrop.MainWindowMaterial);
    }
    private WayPointAppSettings settings = new("Dark");
    private void SaveSettings()
    {
        if (!settingsStore.CanSave) return;
        try
        {
            settings = settings with { Theme = theme, Width = ActualWidth > 0 ? ActualWidth : Width, Height = ActualHeight > 0 ? ActualHeight : Height,
                TreeWidth = TreeColumn.Width.Value > 0 ? TreeColumn.Width.Value : lastTreeWidth };
            settingsStore.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            DiagnosticLog.Write("Application settings could not be protected or saved", ex);
        }
    }
    private static string SqlPreferenceKey(SqlServerProfile profile) =>
        $"{profile.Server.Trim().ToUpperInvariant()}|{profile.Database.Trim().ToUpperInvariant()}|{(profile.UseWindowsAuthentication ? "WINDOWS" : profile.Username?.Trim().ToUpperInvariant())}";
    private void LoadSqlWorkspacePreferences(SqlServerProfile profile)
    {
        sqlWorkspacePreferenceKey = SqlPreferenceKey(profile);
        var favorites = settings.SqlFavorites?.GetValueOrDefault(sqlWorkspacePreferenceKey) ?? [];
        var recent = settings.SqlRecent?.GetValueOrDefault(sqlWorkspacePreferenceKey) ?? [];
        viewModel.SetSqlWorkspacePreferences(favorites, recent);
    }
    private void PersistSqlFavorite(Guid id, bool isFavorite)
    {
        if (sqlWorkspacePreferenceKey is null) return;
        var map = new Dictionary<string, Guid[]>(settings.SqlFavorites ?? new(), StringComparer.OrdinalIgnoreCase);
        var ids = (map.GetValueOrDefault(sqlWorkspacePreferenceKey) ?? []).ToHashSet();
        if (isFavorite) ids.Add(id); else ids.Remove(id);
        if (ids.Count == 0) map.Remove(sqlWorkspacePreferenceKey); else map[sqlWorkspacePreferenceKey] = ids.ToArray();
        settings = settings with { SqlFavorites = map };
        SaveSettings();
    }
    private void PersistSqlRecent(IReadOnlyList<Guid> ids)
    {
        if (sqlWorkspacePreferenceKey is null) return;
        var map = new Dictionary<string, Guid[]>(settings.SqlRecent ?? new(), StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) map.Remove(sqlWorkspacePreferenceKey); else map[sqlWorkspacePreferenceKey] = ids.Take(20).Distinct().ToArray();
        settings = settings with { SqlRecent = map };
        SaveSettings();
    }
    private bool IsLightTheme() => theme == "Light" || (theme == "System" && (int?)(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0)) == 1);
    public MainWindow()
    {
        detachedSessionRegistry = new(viewModel.RegisterDetachedSession, viewModel.UnregisterDetachedSession);
        sqlTreePublication = new(sqlWorkspaceReloads, sqlWorkspaceGeneration,
            () => sqlWorkspaceContexts.Current is { } activeWorkspace ? GetSqlWorkspaceIdentity(activeWorkspace.Profile) : null);
        sqlWorkspaceRefresh = new(sqlRefreshOperations, sqlWorkspaceGeneration);
        sqlWorkspaceMutations = new(sqlWorkspaceContexts, sqlWorkspaceGeneration, CreateSqlMutationWriter,
            (selectId, expandFolderId, generation) => ReloadSqlWorkspaceAfterWriteAsync(selectId, expandFolderId, generation));
        InitializeComponent();
        sqlAutoRefreshTimer.Tick += SqlAutoRefreshTimer_Tick;
        sqlAutoRefreshTimer.Start();
        treeDragAutoScrollTimer.Tick += TreeDragAutoScrollTimer_Tick;
        ApplyMenuIcons();
        WindowCloseButton.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; Close(); };
        ConnectionTree.PreviewMouseDown += Tree_PreviewMouseDown;
        ConnectionTree.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler(TreeExpansionChanged));
        ConnectionTree.AddHandler(TreeViewItem.CollapsedEvent, new RoutedEventHandler(TreeExpansionChanged));
        SessionTabs.PreviewMouseDown += SessionTabs_PreviewMouseDown;
        DataContext = viewModel;
        UpdateTreeExpandCollapseButton();
        ApplySqlWorkspaceUi();
        viewModel.ConnectionRequested += ConnectionRequested;
        var settingsResult = settingsStore.Load(settings);
        settings = settingsResult.Settings;
        if (settings.ReconnectSqlOnStartup && !string.IsNullOrWhiteSpace(settings.SqlServer) && !string.IsNullOrWhiteSpace(settings.SqlDatabase))
            StartupSqlReconnectOverlay.Visibility = Visibility.Visible;
        viewModel.SqlFavoriteChanged += PersistSqlFavorite;
        viewModel.SqlRecentChanged += PersistSqlRecent;
        theme = settings.Theme;
        if (settingsResult.Error is { } settingsError)
        {
            string category = settingsResult.Issue switch
            {
                SettingsStoreIssue.InvalidJson => "Application settings are invalid and were preserved",
                SettingsStoreIssue.Malformed => "Application settings are malformed and were preserved",
                SettingsStoreIssue.DecryptionFailed => "Application settings could not be decrypted for this Windows user",
                SettingsStoreIssue.LegacyMigrationFailed => "Legacy application settings could not be encrypted",
                _ => "Application settings could not be read"
            };
            DiagnosticLog.Write(category, settingsError);
        }
        Width = Math.Clamp(settings.Width, MinWidth, 2400); Height = Math.Clamp(settings.Height, MinHeight, 1600);
        if (settings.StartMaximized) WindowState = WindowState.Maximized;
        UpdateWindowCaptionGlyphs();
        lastTreeWidth = Math.Clamp(settings.TreeWidth, 180, 600);
        ApplyLayoutOptions();
        ApplyTheme();
        var startupWarning = viewModel.StorageWarning ?? WorkspacePaths.StartupWarning;
        if (!string.IsNullOrWhiteSpace(startupWarning)) Loaded += (_, _) => WayPointMessageDialog.Show(this, startupWarning, "Workspace recovery", MessageBoxButton.OK, MessageBoxImage.Warning);
        Loaded += async (_, _) =>
        {
            try { await RestoreLastSqlWorkspaceAsync(); }
            finally { StartupSqlReconnectOverlay.Visibility = Visibility.Collapsed; }
            if (settings.CheckForUpdatesOnStartup) await CheckForUpdatesAsync(automatic: true);
        };
        SourceInitialized += (_, _) => { ApplyWindowChrome(); maximizeWorkAreaBehavior = new WindowWorkAreaBehavior(this, () => isFullscreen); };
        SystemEvents.UserPreferenceChanged += SystemPreferenceChanged;
        Closing += MainWindow_Closing;
        Closed += (_, _) =>
        {
            StopTreeDragAutoScroll();
            sqlWorkspaceSwitchAttempts.Invalidate();
            AdvanceSqlWorkspaceGeneration();
            InvalidatePendingSqlRefreshPublications();
            if (!suppressShutdownPersistence)
            {
                try { viewModel.SaveViewState(); SaveSettings(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                { DiagnosticLog.Write("Window state save failed", ex); }
            }
            SystemEvents.UserPreferenceChanged -= SystemPreferenceChanged;
            ApplyPendingUpdateIfRequested();
        };
    }
    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        bool terminalInputFocused = Keyboard.FocusedElement is FrameworkElement focusedElement &&
            string.Equals(focusedElement.ToolTip as string, "Type a command and press Enter", StringComparison.Ordinal);
        bool textEntryFocused = terminalInputFocused || Keyboard.FocusedElement is TextBoxBase or PasswordBox;
        Key shortcutKey = e.Key == Key.System ? e.SystemKey : e.Key;
        var workspaceShortcut = WorkspaceShortcutResolver.Resolve(shortcutKey, Keyboard.Modifiers, textEntryFocused);
        if (e.Key == Key.F11) { ToggleFullscreen(); e.Handled = true; }
        else if (e.Key == Key.Escape && isFullscreen) { ToggleFullscreen(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; }
        else if (!textEntryFocused && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Enter && viewModel.Selected is { IsFolder: false })
        {
            ContextOpenNewWindow_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (!textEntryFocused && Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter && viewModel.Selected is { IsFolder: false })
        {
            ContextOpenNewTab_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (workspaceShortcut == WorkspaceShortcut.NewConnection)
        {
            if (!viewModel.IsSqlReadOnlyWorkspace) NewConnection_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (workspaceShortcut == WorkspaceShortcut.NewFolder)
        {
            if (!viewModel.IsSqlReadOnlyWorkspace) NewFolder_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (workspaceShortcut == WorkspaceShortcut.CloseSession && viewModel.SelectedTab is ConnectionSession session)
        {
            CloseSessionWithConfirmation(session);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin) { SearchBox.Clear(); ConnectionTree.Focus(); e.Handled = true; }
        else if (e.Key == Key.Delete && ConnectionTree.IsKeyboardFocusWithin) { if (!viewModel.IsSqlReadOnlyWorkspace) Delete_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.F2 && ConnectionTree.IsKeyboardFocusWithin) { if (!viewModel.IsSqlReadOnlyWorkspace) Edit_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (workspaceShortcut == WorkspaceShortcut.ConnectionProperties && viewModel.Selected is not null) { if (!viewModel.IsSqlReadOnlyWorkspace) ConnectionProperties_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (workspaceShortcut == WorkspaceShortcut.Duplicate) { if (!viewModel.IsSqlWorkspace) ContextDuplicate_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (workspaceShortcut == WorkspaceShortcut.Refresh) { RefreshConnections_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }
    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) != null) return;
        if (e.ClickCount == 2) WindowMaximize_Click(this, new RoutedEventArgs());
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    private static T? FindVisualParent<T>(DependencyObject source) where T : DependencyObject
    {
        for (var current = source; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is T match) return match;
        return null;
    }
    private void WindowMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void WindowMaximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Window_StateChanged(object? sender, EventArgs e) => UpdateWindowCaptionGlyphs();
    private void UpdateWindowCaptionGlyphs()
    {
        if (WindowMaximizeGlyph is null || WindowMaximizeButton is null) return;
        bool maximized = WindowState == WindowState.Maximized;
        WindowMaximizeGlyph.Data = Geometry.Parse(maximized
            ? "M4,2 L12,2 L12,10 M2,4 L10,4 L10,12 L2,12 Z"
            : "M2,2 L12,2 L12,12 L2,12 Z");
        WindowMaximizeButton.ToolTip = maximized ? "Restore window" : "Maximize window";
        AutomationProperties.SetName(WindowMaximizeButton, maximized ? "Restore window" : "Maximize window");
    }
    private void WindowClose_Click(object sender, RoutedEventArgs e) => Close();
    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (shutdownConfirmed) return;
        if (shutdownInProgress) { e.Cancel = true; return; }
        var activeSessions = viewModel.Sessions.ToArray();
        var detachedWindows = detachedSessionRegistry.Snapshot();
        int count = activeSessions.Length + detachedWindows.Length;
        bool pendingRdpRetirement = RdpActiveXHost.HasPendingTeardowns();
        if (count == 0 && !pendingRdpRetirement) return;
        if (ShutdownRecoveryPolicy.ShouldConfirmSessionDisconnect(App.FatalShutdownRequested, count, settings.ConfirmLiveDisconnect) && !ConfirmExitWithSessions(count))
        {
            CancelPendingUpdateRestart();
            e.Cancel = true;
            return;
        }

        // Keep the owner HWND and RDP parking visual alive until native ActiveX
        // disconnect and disposal finish. Closing the main window immediately
        // could destroy a still-disconnecting WindowsFormsHost.
        e.Cancel = true;
        shutdownInProgress = true;
        IsEnabled = false;
        ShutdownOverlay.Visibility = Visibility.Visible;
        foreach (var session in activeSessions)
        {
            try { CloseSession(session); }
            catch (Exception ex) { DiagnosticLog.Write("Session cleanup failed during application exit", ex); }
        }
        foreach (var window in detachedWindows)
        {
            try { window.Close(); }
            catch (Exception ex) { DiagnosticLog.Write("Detached session cleanup failed during application exit", ex); }
        }
        _ = CompleteShutdownAsync();
    }
    private async Task CompleteShutdownAsync()
    {
        try
        {
            await RdpActiveXHost.WaitForAllPendingTeardownsAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            DiagnosticLog.Write("Application exit is waiting on an RDP control that did not retire within 20 seconds", new TimeoutException("RDP teardown is still pending."));
            if (!ShutdownRecoveryPolicy.CanKeepRunningAfterRdpTimeout(App.FatalShutdownRequested))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    shutdownInProgress = false;
                    shutdownConfirmed = true;
                    Close();
                });
                return;
            }
            await Dispatcher.InvokeAsync(() =>
            {
                shutdownInProgress = false;
                ShutdownOverlay.Visibility = Visibility.Collapsed;
                IsEnabled = true;
                var choice = WayPointMessageDialog.Show(this,
                    "Windows has not finished disconnecting every Remote Desktop session. WayPoint will not start another control while one is still retiring. You can keep the application open and try again later, or close WayPoint now; active remote sessions may be interrupted.",
                    "Remote Desktop is still closing", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (choice == MessageBoxResult.Yes)
                {
                    shutdownConfirmed = true;
                    Close();
                }
                else CancelPendingUpdateRestart();
            });
            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            shutdownInProgress = false;
            shutdownConfirmed = true;
            Close();
        });
    }
    private bool ConfirmExitWithSessions(int sessionCount)
    {
        var dialog = new Window
        {
            Title = "Disconnect active sessions", Owner = this, Width = 500, Height = 210,
            MinWidth = 470, MinHeight = 190, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        string subject = sessionCount == 1 ? "1 active session" : $"{sessionCount} active sessions";
        panel.Children.Add(new TextBlock { Text = $"Disconnect {subject} and exit WayPoint?", FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "Keep WayPoint open", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var remember = new Button { Content = "Remember and exit", Margin = new Thickness(0, 0, 8, 0) };
        var disconnect = new Button { Content = "Disconnect and exit", IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        remember.Click += (_, _) =>
        {
            settings = settings with { ConfirmLiveDisconnect = false };
            SaveSettings();
            dialog.Tag = true;
            dialog.DialogResult = true;
        };
        disconnect.Click += (_, _) => { dialog.Tag = true; dialog.DialogResult = true; };
        actions.Children.Add(cancel); actions.Children.Add(remember); actions.Children.Add(disconnect); panel.Children.Add(actions);
        dialog.Content = panel;
        ApplyDialogFrame(dialog);
        return dialog.ShowDialog() == true;
    }
    private void About_Click(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "Unknown";
        WayPointMessageDialog.Show(this, $"WayPoint Connection Manager\nA focused workspace for local connections and secure remote sessions.\nVersion {version}", "About WayPoint", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void Documentation_Click(object sender, RoutedEventArgs e)
    {
        const string documentationUrl = "https://github.com/RavenWearne/WayPoint-Connection-Manager/blob/main/docs/USER_GUIDE.md";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(documentationUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            DiagnosticLog.Write("Documentation could not be opened", ex);
            var path = Path.Combine(AppContext.BaseDirectory, "docs", "USER_GUIDE.md");
            try
            {
                if (File.Exists(path))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                    return;
                }
            }
            catch (Exception fallbackError) when (fallbackError is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            { DiagnosticLog.Write("Bundled user guide could not be opened", fallbackError); }
            WayPointMessageDialog.Show(this, $"WayPoint could not open the online user guide. Visit:\n{documentationUrl}", "Documentation unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
    private void ViewLogs_Click(object sender, RoutedEventArgs e)
    {
        var path = WorkspacePaths.File("logs");
        try
        {
            if (!Directory.Exists(path) || !Directory.EnumerateFiles(path, "*.log").Any())
            {
                WayPointMessageDialog.Show(this, "WayPoint has not written any diagnostic logs yet.", "No logs available", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add(path);
            System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            DiagnosticLog.Write("Diagnostic logs could not be opened", ex);
            WayPointMessageDialog.Show(this, "WayPoint could not open the local diagnostic log folder.", "Logs unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
    private void Shortcuts_Click(object sender, RoutedEventArgs e) => WayPointMessageDialog.Show(this, "Ctrl+N  New connection\nCtrl+Shift+N  New folder\nCtrl+F  Search connections\nEnter  Connect selected\nCtrl+Enter  Connect in a new tab\nCtrl+Shift+Enter  Connect in a new window\nCtrl+W  Close selected session\nF2  Edit connection\nAlt+Enter  Connection properties\nCtrl+D  Duplicate selected item\nDelete  Move to recycle bin\nF5  Refresh the connection list\nEsc  Clear search", "Keyboard shortcuts", MessageBoxButton.OK, MessageBoxImage.Information);
    private void Tree_SelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e) => viewModel.Selected = e.NewValue is ConnectionNode node ? viewModel.FindById(node.Id) : null;
    private bool RequireLocalWorkspace()
    {
        if (!viewModel.IsSqlWorkspace) return true;
        WayPointMessageDialog.Show(this, "This action is available in the local workspace. SQL connection records are managed directly in the database.", "SQL workspace", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }
    private bool RequireWritableLocalWorkspace()
    {
        if (viewModel.IsSqlWorkspace)
        {
            if (viewModel.IsSqlWorkspaceWritable) return true;
            WayPointMessageDialog.Show(this, "This database does not have WayPoint's required write safeguards, so it remains read-only. No database schema was changed automatically.", "SQL workspace is read-only", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (viewModel.StorageWritable) return true;
        WayPointMessageDialog.Show(this, viewModel.StorageWarning ?? "The local connection store is read-only to protect its existing files.", "Read-only local workspace", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }
    private void ApplySqlWorkspaceUi()
    {
        bool local = !viewModel.IsSqlWorkspace;
        bool canEditLocal = local && viewModel.StorageWritable;
        bool canEditSql = viewModel.IsSqlWorkspaceWritable;
        ConnectionTree.AllowDrop = canEditLocal || canEditSql;
        foreach (var element in new FrameworkElement[] { ExportConnectionsMenuItem, ActivityHistoryMenuItem })
            element.IsEnabled = local;
        foreach (var element in new FrameworkElement[] { FavoritesToolbarButton, RecentToolbarButton, ShowFavoritesMenuItem, ShowRecentMenuItem })
            element.IsEnabled = true;
        RecycleBinMenuItem.IsEnabled = local || canEditSql;
        foreach (var element in new FrameworkElement[] { NewConnectionToolbarButton, NewFolderToolbarButton, NewConnectionMenuItem, NewFolderMenuItem })
            element.IsEnabled = canEditLocal || canEditSql;
        foreach (var element in new FrameworkElement[] { NewConnectionFromTemplateMenuItem, ImportConnectionsMenuItem })
            element.IsEnabled = canEditLocal || canEditSql;
        UndoDeleteMenuItem.IsEnabled = canEditLocal || canEditSql;
        ImportConnectionsMenuItem.ToolTip = local
            ? canEditLocal ? "Import connections from a WayPoint JSON or readable mRemoteNG XML file." : viewModel.StorageWarning
            : canEditSql ? "Import connections into the connected SQL workspace." : "Import is available after connecting to a writable, WayPoint-prepared SQL database.";
        SwitchWorkspaceMenuItem.IsEnabled = true;
        SwitchWorkspaceMenuItem.Header = local ? "Switch workspace…" : "Return to local workspace…";
        SetDatabaseStatus(local ? "" : "SQL DB Connected", !local);
    }
    private void SetDatabaseStatus(string text, bool connected = false)
    {
        DatabaseConnectionStatus.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        DatabaseConnectionStatusText.Text = text;
        string statusDetail = connected
            ? viewModel.IsSqlWorkspaceWritable
                ? "SQL database connected. WayPoint writes are enabled."
                : sqlRefreshFailed
                    ? "SQL database connected. Writes are suspended because refresh failed; reconnect before editing."
                    : "SQL database connected. Writes are unavailable until the database is prepared and required permissions are granted."
            : text;
        DatabaseConnectionStatus.ToolTip = statusDetail;
        AutomationProperties.SetName(DatabaseConnectionStatus, text);
        AutomationProperties.SetHelpText(DatabaseConnectionStatus, statusDetail);
        DatabaseConnectionStatusDot.Fill = connected
            ? new SolidColorBrush(Color.FromRgb(53, 201, 135))
            : text.Contains("failed", StringComparison.OrdinalIgnoreCase) ? Brushes.IndianRed : (Brush)FindResource("MutedBrush");
        DatabaseConnectionStatusText.Foreground = connected ? (Brush)FindResource("TextBrush") : (Brush)FindResource("MutedBrush");
    }
    private void ReturnToLocalWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (!viewModel.IsSqlWorkspace) return;
        sqlWorkspaceSwitchAttempts.Invalidate();
        AdvanceSqlWorkspaceGeneration();
        InvalidatePendingSqlRefreshPublications();
        settings = settings with { ReconnectSqlOnStartup = false };
        SaveSettings();
        sqlCredentials.Clear();
        sqlWorkspaceContexts.Clear();
        sqlWorkspaceRevision = null;
        sqlSchemaReady = false;
        sqlRefreshFailed = false;
        sqlWorkspacePreferenceKey = null;
        viewModel.SetSqlWorkspacePreferences([], []);
        viewModel.ReturnToLocalWorkspace();
        ApplySqlWorkspaceUi();
    }
    private async void RefreshConnections_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.IsSqlWorkspace)
        {
            if (sqlWorkspaceContexts.Current is null) return;
            bool refreshed = await sqlWorkspaceRefresh.RefreshManuallyAsync(
                reloadWorkspace: () => ReloadSqlWorkspaceAsync(recheckSchema: true),
                isWorkspaceActive: () => viewModel.IsSqlWorkspace,
                handleFailure: (exception, unexpected) =>
                {
                    InvalidatePendingSqlRefreshPublications();
                    sqlRefreshFailed = true;
                    sqlSchemaReady = false;
                    viewModel.SuspendSqlWrites();
                    ApplySqlWorkspaceUi();
                    SetDatabaseStatus("SQL refresh failed");
                    DiagnosticLog.Write(unexpected
                        ? "Unexpected manual SQL refresh failure"
                        : "Manual SQL connection refresh failed", exception);
                    WayPointMessageDialog.Show(this,
                        unexpected
                            ? "WayPoint could not refresh the SQL connection tree. The last loaded tree is retained and writes are suspended until refresh succeeds."
                            : "WayPoint could not refresh the SQL connection tree. The last loaded tree is still shown and writes are suspended until a successful refresh.",
                        "SQL refresh failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                });
            if (refreshed) SetDatabaseStatus("SQL DB Connected", true);
            return;
        }

        try
        {
            viewModel.RefreshCommand.Execute(null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or InvalidDataException or FormatException)
        {
            DiagnosticLog.Write("Connection refresh failed", ex);
            WayPointMessageDialog.Show(this, "WayPoint could not reload the saved connection list. The current tree has been kept unchanged.", "Refresh failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private void Tree_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (FindTreeItem(e.OriginalSource as DependencyObject) is TreeViewItem item && item.DataContext is ConnectionNode node)
        {
            item.IsSelected = true;
            viewModel.Selected = viewModel.FindById(node.Id);
        }
        else viewModel.Selected = null;
    }
    private void Tree_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindTreeItem(source) is TreeViewItem item && item.DataContext is ConnectionNode { IsFolder: false } node)
        {
            viewModel.Selected = viewModel.FindById(node.Id);
            if (viewModel.OpenCommand.CanExecute(null)) viewModel.OpenCommand.Execute(null);
            e.Handled = true;
        }
    }
    private void ConnectionMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        menu.Items.Clear();
        MenuItem Add(string label, RoutedEventHandler action, string shortcut = "")
        {
            var item = CreateContextMenuAction(label, action, shortcut);
            menu.Items.Add(item);
            return item;
        }
        void Separate() => menu.Items.Add(new Separator());
        void AddFolderExpansionToggle(Guid folderId)
        {
            var folder = viewModel.FindById(folderId);
            if (folder is null) return;
            bool anyExpanded = EnumerateFolders([folder]).Any(node => node.IsExpanded);
            Add(anyExpanded ? "Collapse folder tree" : "Expand folder tree",
                (_, _) => SetFolderExpanded(folderId, !anyExpanded));
        }
        var selected = viewModel.Selected;
        if (viewModel.IsSqlWorkspace)
        {
            if (selected is { IsFolder: false })
            {
                if (ConnectionProtocolResolver.Resolve(selected.Protocol) == ConnectionProtocolKind.Web) Add("Open in browser", ContextOpen_Click, "Enter");
                else
                {
                    Add("Connect", ContextOpen_Click, "Enter");
                    Add("Connect in new tab", ContextOpenNewTab_Click, "Ctrl+Enter");
                    Add("Connect in new window", ContextOpenNewWindow_Click, "Ctrl+Shift+Enter");
                }
                if (ConnectionProtocolResolver.Resolve(selected.Protocol) == ConnectionProtocolKind.Rdp)
                {
                    Add("Connect across all monitors", (_, _) => OpenSelectedAcrossAllMonitors(selected.Id));
                    Add("Export RDP and Login Details...", (_, _) => ExportRdpAndLoginDetails(selected.Id));
                }
                AddSessionActions(menu, selected);
                Separate();
                Add(selected.IsFavorite ? "Remove from favorites" : "Add to favorites", ContextFavorite_Click);
                if (viewModel.IsSqlWorkspaceWritable)
                {
                    Add("Move to folder…", Move_Click);
                    Add("Properties…", ConnectionProperties_Click, "Alt+Enter");
                    Add("Delete", Delete_Click, "Delete");
                }
            }
            else if (selected is { IsFolder: true })
            {
                Add("New subfolder here…", (_, _) => NewFolderUnder(selected.Id)).IsEnabled = viewModel.IsSqlWorkspaceWritable;
                AddFolderExpansionToggle(selected.Id);
            }
            else if (selected is null)
            {
                Add("New folder…", NewFolder_Click).IsEnabled = viewModel.IsSqlWorkspaceWritable;
            }
            return;
        }
        if (selected is { IsFolder: false })
        {
            if (ConnectionProtocolResolver.Resolve(selected.Protocol) == ConnectionProtocolKind.Web) Add("Open in browser", ContextOpen_Click, "Enter");
            else
            {
                Add("Connect", ContextOpen_Click, "Enter");
                Add("Connect in new tab", ContextOpenNewTab_Click, "Ctrl+Enter");
                Add("Connect in new window", ContextOpenNewWindow_Click, "Ctrl+Shift+Enter");
            }
            if (ConnectionProtocolResolver.Resolve(selected.Protocol) == ConnectionProtocolKind.Rdp)
            {
                Add("Connect across all monitors", (_, _) => OpenSelectedAcrossAllMonitors(selected.Id));
                Add("Export RDP and Login Details...", (_, _) => ExportRdpAndLoginDetails(selected.Id));
            }
            AddSessionActions(menu, selected);
            Separate();
            Add("Duplicate connection", ContextDuplicate_Click, "Ctrl+D");
            Add("Save as template…", SaveAsTemplate_Click);
            Add(selected.IsFavorite ? "Remove from favorites" : "Add to favorites", ContextFavorite_Click);
            Add("Move to folder…", Move_Click);
            Separate();
            Add("Rename…", Edit_Click, "F2");
            Add("Properties…", ConnectionProperties_Click, "Alt+Enter");
            Add("Delete", Delete_Click, "Delete");
        }
        else if (selected is { IsFolder: true })
        {
            Add("New connection…", NewConnection_Click);
            Add("New subfolder here…", (_, _) => NewFolderUnder(selected.Id));
            Add("Duplicate folder", ContextDuplicate_Click, "Ctrl+D");
            var templatesMenu = CreateContextMenuAction("Use template", (_, _) => { });
            templatesMenu.Items.Add(new MenuItem { Header = "Loading…", IsEnabled = false });
            templatesMenu.SubmenuOpened += UseTemplateMenu_Opened;
            menu.Items.Add(templatesMenu);
            Separate();
            Add("Rename and defaults…", Edit_Click, "F2");
            Add("Move folder…", Move_Click);
            AddFolderExpansionToggle(selected.Id);
            Add("Properties…", ConnectionProperties_Click, "Alt+Enter");
            Add("Delete", Delete_Click, "Delete");
        }
        else
        {
            Add("New connection…", NewConnection_Click);
            Add("New folder…", NewFolder_Click);
            Add("New connection from template…", ChooseTemplate_Click);
            Separate();
            Add("Export connections…", Export_Click);
            Add("Undo delete", Restore_Click);
        }
    }
    private MenuItem CreateContextMenuAction(string label, RoutedEventHandler action, string shortcut = "")
    {
        string glyph = label switch
        {
            var value when value.StartsWith("All connections", StringComparison.OrdinalIgnoreCase) => "\uE8B7",
            var value when value.StartsWith("Recent", StringComparison.OrdinalIgnoreCase) => "\uE81C",
            var value when value.StartsWith("Refresh", StringComparison.OrdinalIgnoreCase) => "\uE72C",
            var value when value.StartsWith("Connect", StringComparison.OrdinalIgnoreCase) => "\uE768",
            var value when value.StartsWith("Open in browser", StringComparison.OrdinalIgnoreCase) => "\uE774",
            var value when value.StartsWith("Disconnect", StringComparison.OrdinalIgnoreCase) => "\uE71A",
            var value when value.StartsWith("Reconnect", StringComparison.OrdinalIgnoreCase) => "\uE72C",
            var value when value.StartsWith("Duplicate", StringComparison.OrdinalIgnoreCase) => "\uE8C8",
            var value when value.StartsWith("Save", StringComparison.OrdinalIgnoreCase) => "\uE74E",
            var value when value.Contains("favorite", StringComparison.OrdinalIgnoreCase) => "\uE734",
            var value when value.StartsWith("Move", StringComparison.OrdinalIgnoreCase) => "\uE8B7",
            var value when value.StartsWith("Rename", StringComparison.OrdinalIgnoreCase) => "\uE70F",
            var value when value.StartsWith("Properties", StringComparison.OrdinalIgnoreCase) => "\uE713",
            var value when value.StartsWith("Delete", StringComparison.OrdinalIgnoreCase) => "\uE74D",
            var value when value.StartsWith("New connection", StringComparison.OrdinalIgnoreCase) => "\uE710",
            var value when value.StartsWith("New folder", StringComparison.OrdinalIgnoreCase) => "\uE8B7",
            var value when value.StartsWith("Use template", StringComparison.OrdinalIgnoreCase) => "\uE8D2",
            var value when value.StartsWith("Import", StringComparison.OrdinalIgnoreCase) => "\uE8B5",
            var value when value.StartsWith("Export", StringComparison.OrdinalIgnoreCase) => "\uE8B6",
            var value when value.StartsWith("Expand", StringComparison.OrdinalIgnoreCase) => "\uE70D",
            var value when value.StartsWith("Collapse", StringComparison.OrdinalIgnoreCase) => "\uE70E",
            var value when value.StartsWith("Sort connections", StringComparison.OrdinalIgnoreCase) => "\uE8CB",
            var value when value.StartsWith("Undo", StringComparison.OrdinalIgnoreCase) => "\uE7A7",
            _ => "\uE8A5"
        };
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            Width = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = label.StartsWith("Delete", StringComparison.OrdinalIgnoreCase) ? Brushes.IndianRed : (Brush)FindResource("AccentBrush")
        };
        var item = new MenuItem { Header = label, InputGestureText = shortcut, Icon = icon };
        item.Click += action;
        return item;
    }
    private void OpenSelectedAcrossAllMonitors(Guid connectionId)
    {
        if (viewModel.FindById(connectionId) is not { IsFolder: false } connection ||
            ConnectionProtocolResolver.Resolve(connection.Protocol) != ConnectionProtocolKind.Rdp) return;
        OpenAcrossAllMonitors(connection, viewModel.FindSessionForConnection(connectionId));
    }
    private void AddSessionActions(ContextMenu menu, ConnectionNode connection)
    {
        var session = viewModel.FindSessionForConnection(connection.Id);
        var detachedSessions = detachedSessionRegistry.Find(viewModel.WorkspaceIdentity, connection.Id);
        if (session is null && detachedSessions.Length == 0) return;

        menu.Items.Add(new Separator());
        if (session is not null)
        {
            string closeLabel = session.IsRdpDisconnected || session.IsVncDisconnected ? "Close disconnected tab" : "Disconnect session";
            menu.Items.Add(CreateContextMenuAction(closeLabel, (_, _) => CloseSessionWithConfirmation(session)));
            menu.Items.Add(CreateContextMenuAction("Reconnect", (_, _) =>
            {
                CloseSession(session);
                viewModel.Selected = viewModel.FindById(connection.Id);
                if (viewModel.Selected is { IsFolder: false } current) LaunchConnection(current, openInWindow: false);
            }));
        }

        if (detachedSessions.Length > 0)
        {
            var detachedMenu = new MenuItem { Header = "Detached sessions" };
            foreach (var window in detachedSessions.Where(IsDetachedSessionVisible).OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray())
            {
                var windowMenu = new MenuItem { Header = window.Title };
                windowMenu.Items.Add(CreateContextMenuAction("Disconnect", (_, _) => CloseDetachedSessionWithConfirmation(window, connection.Name)));
                windowMenu.Items.Add(CreateContextMenuAction("Reconnect", (_, _) => ReconnectDetachedSession(window, connection.Id)));
                detachedMenu.Items.Add(windowMenu);
            }
            if (detachedMenu.Items.Count > 0) menu.Items.Add(detachedMenu);
        }
    }
    private void CloseDetachedSessionWithConfirmation(Window window, string connectionName)
    {
        if (settings.ConfirmLiveDisconnect && !ConfirmSessionDisconnect(connectionName)) return;
        window.Close();
    }
    private void ReconnectDetachedSession(Window window, Guid connectionId)
    {
        if (window.Tag is not string sourceWorkspace || !string.Equals(sourceWorkspace, viewModel.WorkspaceIdentity, StringComparison.OrdinalIgnoreCase) ||
            viewModel.FindById(connectionId) is not { IsFolder: false } connection) return;
        bool allMonitors = nativeMultiMonitorWindows.Contains(window);
        window.Close();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            switch (ConnectionProtocolResolver.Resolve(connection.Protocol))
            {
                case ConnectionProtocolKind.Rdp when allMonitors: OpenAcrossAllMonitors(connection); break;
                case ConnectionProtocolKind.Rdp: ShowRdpConnection(connection, openInWindow: true); break;
                case ConnectionProtocolKind.Ssh: ShowSshConnection(connection, openInWindow: true); break;
                case ConnectionProtocolKind.Vnc: ShowVncConnection(connection, openInWindow: true); break;
                case ConnectionProtocolKind.Telnet: ShowTelnetConnection(connection, openInWindow: true); break;
                case ConnectionProtocolKind.Web: OpenWebConnection(connection); break;
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }
    private void ShowDetachedSessionWindow(Window window)
        => DetachedSessionWindowPresenter.Show(
            window,
            window.Show,
            detachedSessionRegistry.Untrack,
            closeError => DiagnosticLog.Write("Failed detached session window could not be closed", closeError));
    private void ContextOpen_Click(object sender, RoutedEventArgs e) { if (viewModel.OpenCommand.CanExecute(null)) viewModel.OpenCommand.Execute(null); }
    private void ContextOpenNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.Selected is { IsFolder: false } connection) LaunchConnection(connection, openInWindow: false);
    }
    private void ContextOpenNewWindow_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.Selected is not { IsFolder: false } connection) return;
        LaunchConnection(connection, openInWindow: true);
    }
    private void SessionTab_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current is not TabItem) current = VisualTreeHelper.GetParent(current);
        if (current is not TabItem tab || tab.DataContext is not ConnectionSession) return;
        var menu = new ContextMenu { PlacementTarget = tab };
        menu.Opened += SessionMenu_Opened;
        tab.ContextMenu = menu;
    }
    private void SessionMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || menu.PlacementTarget is not TabItem tab || tab.DataContext is not ConnectionSession session) return;
        viewModel.SelectedTab = session;
        menu.Items.Clear();
        var disconnect = CreateContextMenuAction("Disconnect session", (_, _) => CloseSessionWithConfirmation(session));
        menu.Items.Add(disconnect);
        bool sameWorkspace = string.Equals(session.SourceWorkspaceIdentity, viewModel.WorkspaceIdentity, StringComparison.OrdinalIgnoreCase);
        var reconnect = CreateContextMenuAction("Reconnect", (_, _) =>
        {
            if (!sameWorkspace || viewModel.FindById(session.SourceConnectionId) is not { } connection) return;
            CloseSession(session);
            viewModel.Selected = connection;
            LaunchConnection(connection, openInWindow: false);
        });
        reconnect.IsEnabled = sameWorkspace && viewModel.FindById(session.SourceConnectionId) is not null;
        menu.Items.Add(reconnect);
        if (session.Protocol == "RDP")
        {
            var allMonitors = CreateContextMenuAction("Connect across all monitors", (_, _) =>
            {
                if (!sameWorkspace || viewModel.FindById(session.SourceConnectionId) is not { } connection) return;
                OpenAcrossAllMonitors(connection, session);
            });
            allMonitors.IsEnabled = reconnect.IsEnabled;
            menu.Items.Add(allMonitors);
        }
    }
    private void SessionTabs_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current is not TabItem) current = VisualTreeHelper.GetParent(current);
        if (current is not TabItem tab || tab.DataContext is not ConnectionSession session) return;
        e.Handled = true;
        CloseSessionWithConfirmation(session);
    }
    private void SessionClose_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionSession session) CloseSessionWithConfirmation(session);
    }
    private void CloseSessionWithConfirmation(ConnectionSession session)
    {
        if (settings.ConfirmLiveDisconnect && (session.IsLiveRdp || session.IsLiveSsh || session.IsLiveTelnet || session.IsLiveVnc) && !ConfirmSessionDisconnect(session.Name)) return;
        CloseSession(session);
    }
    private void CloseSession(ConnectionSession session)
    {
        session.RdpCredentials = null;
        bool isRdp = session.LiveRdpControl is not null;
        if (isRdp && session.NativeView is System.Windows.Forms.Integration.WindowsFormsHost host)
        {
            // Keep the ActiveX host attached while the native client tears down its transport.
            // AxHost destruction during a live disconnect can stall the dispatcher and make a
            // quick reconnect appear frozen even after the visible RDP surface has closed.
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            session.NativeView = null;
            LogSlowRdpCloseUiPhase("tab content detach", started);
            started = System.Diagnostics.Stopwatch.GetTimestamp();
            ParkRdpHost(host);
            LogSlowRdpCloseUiPhase("host parking", started);
        }
        long closeStarted = isRdp ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        viewModel.CloseSession(session);
        if (isRdp) LogSlowRdpCloseUiPhase("tab removal and disconnect scheduling", closeStarted);
    }
    private static void LogSlowRdpCloseUiPhase(string phase, long started)
    {
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        if (elapsed >= TimeSpan.FromMilliseconds(50))
            DiagnosticLog.WriteTiming($"RDP {phase}", elapsed);
    }
    private void ParkRdpHost(System.Windows.Forms.Integration.WindowsFormsHost host)
    {
        // A server-initiated disconnect parks the host before the user closes
        // its now-disconnected tab. Tab close can reach this path again while
        // ActiveX retirement is still pending; keep parking idempotent.
        if (ReferenceEquals(host.Parent, RdpParkingLot)) return;
        host.Width = Math.Max(1, host.ActualWidth);
        host.Height = Math.Max(1, host.ActualHeight);
        RdpParkingLot.Children.Add(host);
    }
    private bool ConfirmSessionDisconnect(string sessionName)
    {
        var dialog = new Window
        {
            Title = "Disconnect session", Owner = this, Width = 470, Height = 190,
            MinWidth = 450, MinHeight = 180, WindowStartupLocation = WindowStartupLocation.Manual,
            ResizeMode = ResizeMode.NoResize
        };
        dialog.ContentRendered += (_, _) =>
        {
            dialog.Left = Left + (ActualWidth - dialog.ActualWidth) / 2;
            dialog.Top = Top + (ActualHeight - dialog.ActualHeight) / 2;
        };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = $"Disconnect from {sessionName}?", FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var remember = new Button { Content = "Remember for next time", Margin = new Thickness(0, 0, 8, 0) };
        var disconnect = new Button { Content = "Disconnect", IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        remember.Click += (_, _) =>
        {
            settings = settings with { ConfirmLiveDisconnect = false };
            SaveSettings();
            dialog.Tag = true;
            dialog.DialogResult = true;
        };
        disconnect.Click += (_, _) => { dialog.Tag = true; dialog.DialogResult = true; };
        actions.Children.Add(cancel); actions.Children.Add(remember); actions.Children.Add(disconnect); panel.Children.Add(actions);
        dialog.Content = panel;
        ApplyDialogFrame(dialog);
        bool accepted = dialog.ShowDialog() == true;
        return accepted;
    }
    private void ConnectionRequested(ConnectionNode node)
    {
        if (FocusExistingSession(node)) return;
        LaunchConnection(node, openInWindow: false);
    }
    private bool FocusExistingSession(ConnectionNode connection)
    {
        var session = viewModel.FindActiveSessionForConnection(connection.Id);
        if (session is not null)
        {
            viewModel.SelectedTab = session;
            return true;
        }
        var detachedWindows = detachedSessionRegistry.Find(viewModel.WorkspaceIdentity, connection.Id);
        if (detachedWindows.Length > 0)
        {
            var window = detachedWindows.LastOrDefault(IsDetachedSessionVisible);
            if (window is not null)
            {
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
                return true;
            }
        }
        return false;
    }
    private void LaunchConnection(ConnectionNode node, bool openInWindow)
    {
        switch (ConnectionProtocolResolver.Resolve(node.Protocol))
        {
            case ConnectionProtocolKind.Rdp: ShowRdpConnection(node, openInWindow); break;
            case ConnectionProtocolKind.Ssh: ShowSshConnection(node, openInWindow); break;
            case ConnectionProtocolKind.Vnc: ShowVncConnection(node, openInWindow); break;
            case ConnectionProtocolKind.Telnet: ShowTelnetConnection(node, openInWindow); break;
            case ConnectionProtocolKind.Web: OpenWebConnection(node); break;
            default: WayPointMessageDialog.Show(this, $"{node.Protocol} connections are not supported yet. No session was opened.", "Protocol unavailable", MessageBoxButton.OK, MessageBoxImage.Information); break;
        }
    }
    private void OpenWebConnection(ConnectionNode connection)
    {
        var effective = viewModel.GetEffectiveSettings(connection.Id);
        if (effective is null)
        {
            WayPointMessageDialog.Show(this, "The selected website connection is no longer available.", "Website unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var uri = WebConnectionUriBuilder.Build(effective.Protocol, effective.Host, effective.Port);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            try { viewModel.RecordBrowserConnectionOpened(connection); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                DiagnosticLog.Write("Website opened but recent history could not be saved", ex);
            }
        }
        catch (ArgumentException ex)
        {
            WayPointMessageDialog.Show(this, ex.Message, "Invalid website address", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.Security.SecurityException)
        {
            DiagnosticLog.Write("Website connection could not be opened", ex);
            WayPointMessageDialog.Show(this, "WayPoint could not open this website in your default browser. Check that a browser is installed and available.", "Website unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
    private void ContextDuplicate_Click(object sender, RoutedEventArgs e) { if (viewModel.DuplicateCommand.CanExecute(null)) viewModel.DuplicateCommand.Execute(null); }
    private void ContextFavorite_Click(object sender, RoutedEventArgs e) { if (viewModel.ToggleFavoriteCommand.CanExecute(null)) viewModel.ToggleFavoriteCommand.Execute(null); }
    private void Tree_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if ((viewModel.IsSqlWorkspace && !viewModel.IsSqlWorkspaceWritable) || e.LeftButton != MouseButtonState.Pressed || sender is not TreeView tree) return;
        var point = e.GetPosition(tree);
        if (Math.Abs(point.X - dragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(point.Y - dragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (FindTreeItem(e.OriginalSource as DependencyObject) is not TreeViewItem item || item.DataContext is not ConnectionNode node) return;
        viewModel.Selected = node;
        treeDragSourceId = node.Id;
        try { DragDrop.DoDragDrop(item, node.Id, DragDropEffects.Move); }
        finally
        {
            StopTreeDragAutoScroll();
            ClearDropPreview();
            treeDragSourceId = null;
        }
    }
    private void Tree_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (viewModel.IsSqlWorkspace && !viewModel.IsSqlWorkspaceWritable) { ClearDropPreview(); e.Effects = DragDropEffects.None; return; }
        if (!e.Data.GetDataPresent(typeof(Guid)) || sender is not TreeView tree)
        {
            ClearDropPreview(); e.Effects = DragDropEffects.None; return;
        }
        var sourceId = (Guid)e.Data.GetData(typeof(Guid))!;
        treeDragSourceId = sourceId;
        treeDragPosition = e.GetPosition(tree);
        e.Effects = UpdateTreeDropPreview(tree, treeDragPosition, sourceId, e.OriginalSource as DependencyObject)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        UpdateTreeDragAutoScroll(tree, treeDragPosition);
    }
    private bool UpdateTreeDropPreview(TreeView tree, System.Windows.Point point, Guid sourceId, DependencyObject? hitTarget)
    {
        if (viewModel.FindById(sourceId) is not { } source)
        {
            ClearDropPreview(stopAutoScroll: false);
            return false;
        }

        viewModel.Selected = source;
        var targetItem = FindTreeItem(hitTarget);
        if (targetItem?.DataContext is ConnectionNode target)
        {
            var header = targetItem.Template?.FindName("HeaderSurface", targetItem) as FrameworkElement;
            double headerY = header is null ? 0 : tree.TranslatePoint(point, header).Y;
            double fraction = TreeDropPlacementResolver.GetVerticalFraction(
                header is null ? 0.5 : headerY,
                header?.ActualHeight ?? 0);
            var placement = TreeDropPlacementResolver.Resolve(target.IsFolder, fraction);
            if (!viewModel.CanMoveSelectedToDropTarget(target.Id, placement))
            {
                ClearDropPreview(stopAutoScroll: false); return false;
            }
            if (!ReferenceEquals(activeDropNode, target) && activeDropNode is not null) activeDropNode.DropPlacement = TreeDropPlacement.None;
            activeDropNode = target; activeDropPlacement = placement; target.DropPlacement = placement;
            if (placement is TreeDropPlacement.Before or TreeDropPlacement.After && header is not null)
                ShowTreeInsertionIndicator(tree, header, placement);
            else
                TreeInsertionIndicator.Visibility = Visibility.Collapsed;
            TreeRootDropHint.Visibility = Visibility.Collapsed;
            return true;
        }
        else
        {
            if (!viewModel.CanMoveSelectedToDropTarget(null, TreeDropPlacement.AppendRoot))
            {
                ClearDropPreview(stopAutoScroll: false); return false;
            }
            if (activeDropNode is not null) activeDropNode.DropPlacement = TreeDropPlacement.None;
            activeDropNode = null; activeDropPlacement = TreeDropPlacement.AppendRoot;
            TreeInsertionIndicator.Visibility = Visibility.Collapsed;
            TreeRootDropHint.Visibility = Visibility.Visible;
            return true;
        }
    }
    private void UpdateTreeDragAutoScroll(TreeView tree, System.Windows.Point point)
    {
        if (point.X < 0 || point.X > tree.ActualWidth || point.Y < 0 || point.Y > tree.ActualHeight)
        {
            StopTreeDragAutoScroll();
            return;
        }

        int direction = point.Y < TreeDragAutoScrollEdge ? -1
            : point.Y > tree.ActualHeight - TreeDragAutoScrollEdge ? 1
            : 0;
        if (direction == 0)
        {
            StopTreeDragAutoScroll();
            return;
        }

        treeDragScrollDirection = direction;
        if (!treeDragAutoScrollTimer.IsEnabled) treeDragAutoScrollTimer.Start();
    }
    private void TreeDragAutoScrollTimer_Tick(object? sender, EventArgs e)
    {
        if (treeDragSourceId is not Guid sourceId || treeDragScrollDirection == 0 || !ConnectionTree.IsLoaded)
        {
            StopTreeDragAutoScroll();
            return;
        }

        if (treeDragPosition.X < 0 || treeDragPosition.X > ConnectionTree.ActualWidth ||
            treeDragPosition.Y < 0 || treeDragPosition.Y > ConnectionTree.ActualHeight)
        {
            ClearDropPreview();
            return;
        }

        var scrollViewer = FindVisualChild<ScrollViewer>(ConnectionTree);
        if (scrollViewer is null)
        {
            StopTreeDragAutoScroll();
            return;
        }

        double previousOffset = scrollViewer.VerticalOffset;
        if (treeDragScrollDirection < 0) scrollViewer.LineUp(); else scrollViewer.LineDown();
        ConnectionTree.UpdateLayout();
        if (Math.Abs(scrollViewer.VerticalOffset - previousOffset) < 0.001)
        {
            StopTreeDragAutoScroll();
            return;
        }

        var hitTarget = ConnectionTree.InputHitTest(treeDragPosition) as DependencyObject;
        _ = UpdateTreeDropPreview(ConnectionTree, treeDragPosition, sourceId, hitTarget);
    }
    private void StopTreeDragAutoScroll()
    {
        treeDragScrollDirection = 0;
        treeDragAutoScrollTimer.Stop();
    }
    private void Tree_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is not TreeView tree) return;
        var point = e.GetPosition(tree);
        if (point.X < 0 || point.Y < 0 || point.X > tree.ActualWidth || point.Y > tree.ActualHeight) ClearDropPreview();
    }
    private void Tree_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (viewModel.IsSqlWorkspace && !viewModel.IsSqlWorkspaceWritable) { ClearDropPreview(); e.Handled = true; return; }
        if (!e.Data.GetDataPresent(typeof(Guid))) return;
        var sourceId = (Guid)e.Data.GetData(typeof(Guid))!;
        try
        {
            if (activeDropPlacement is TreeDropPlacement.None)
            {
                ClearDropPreview();
                e.Handled = true;
                return;
            }
            viewModel.Selected = viewModel.FindById(sourceId);
            if (viewModel.IsSqlWorkspace)
            {
                var destination = viewModel.ResolveMoveDestination(
                    activeDropPlacement is TreeDropPlacement.AppendRoot ? null : activeDropNode?.Id,
                    activeDropPlacement);
                if (destination is { } target && viewModel.Selected is { } source)
                    _ = MoveSqlConnectionAsync(source, target.Parent, target.Position);
            }
            else if (activeDropPlacement == TreeDropPlacement.AppendRoot)
                _ = viewModel.MoveSelectedToDropTarget(null, TreeDropPlacement.AppendRoot);
            else if (activeDropNode is not null)
                _ = viewModel.MoveSelectedToDropTarget(activeDropNode.Id, activeDropPlacement);
        }
        finally { ClearDropPreview(); }
        e.Handled = true;
    }

    private async Task MoveSqlConnectionAsync(ConnectionNode source, ConnectionNode? destination, int position)
    {
        long generation = sqlWorkspaceGeneration.Current;
        try
        {
            var mutation = await sqlWorkspaceMutations.ExecuteAsync(generation,
                (writer, cancellationToken) => writer.MoveAsync(source, destination, position, Environment.UserName, cancellationToken),
                selectId: source.Id, expandFolderId: destination?.Id);
            if (!mutation.WorkspaceCurrent || generation != sqlWorkspaceGeneration.Current || !mutation.RefreshSucceeded)
                SuspendSqlWorkspaceAfterCommittedMutation("SQL connection move", generation);
        }
        catch (SqlWorkspaceMutationRefreshException ex)
        {
            SuspendSqlWorkspaceAfterCommittedMutation("SQL connection move", generation, ex);
        }
        catch (Exception ex) when (ex is TimeoutException or SqlException or IOException or InvalidOperationException or DBConcurrencyException or InvalidDataException)
        {
            if (ex is TimeoutException or SqlException or IOException)
                SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection move", ex, generation);
            else if (generation == sqlWorkspaceGeneration.Current)
            {
                DiagnosticLog.Write("SQL connection move failed", ex);
                WayPointMessageDialog.Show(this, ex.Message, "SQL move failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL connection move", ex, generation);
        }
    }

    private void ClearDropPreview(bool stopAutoScroll = true)
    {
        if (stopAutoScroll) StopTreeDragAutoScroll();
        if (activeDropNode is not null) activeDropNode.DropPlacement = TreeDropPlacement.None;
        activeDropNode = null; activeDropPlacement = TreeDropPlacement.None;
        TreeInsertionIndicator.Visibility = Visibility.Collapsed;
        TreeRootDropHint.Visibility = Visibility.Collapsed;
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int childCount = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < childCount; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } descendant) return descendant;
        }
        return null;
    }

    private void ShowTreeInsertionIndicator(TreeView tree, FrameworkElement header, TreeDropPlacement placement)
    {
        try
        {
            var headerOrigin = header.TransformToVisual(tree).Transform(new System.Windows.Point(0, 0));
            double left = Math.Max(18, headerOrigin.X + 2);
            double y = placement == TreeDropPlacement.Before ? headerOrigin.Y : headerOrigin.Y + header.ActualHeight;
            double width = Math.Max(0, Math.Min(header.ActualWidth - 4, tree.ActualWidth - left - 3));
            if (width <= 0 || !double.IsFinite(y))
            {
                TreeInsertionIndicator.Visibility = Visibility.Collapsed;
                return;
            }
            TreeInsertionIndicator.Width = width;
            Canvas.SetLeft(TreeInsertionIndicator, left);
            Canvas.SetTop(TreeInsertionIndicator, y - TreeInsertionIndicator.Height / 2);
            TreeInsertionIndicator.Visibility = Visibility.Visible;
        }
        catch (InvalidOperationException)
        {
            TreeInsertionIndicator.Visibility = Visibility.Collapsed;
        }
    }
    private void Tree_PreviewMouseDown(object sender, MouseButtonEventArgs e) => dragOrigin = e.GetPosition((IInputElement)sender);
    private void Tree_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && viewModel.OpenCommand.CanExecute(null))
        {
            viewModel.OpenCommand.Execute(null);
            e.Handled = true;
        }
    }
    private static TreeViewItem? FindTreeItem(DependencyObject? node)
    {
        while (node != null && node is not TreeViewItem) node = VisualTreeHelper.GetParent(node);
        return node as TreeViewItem;
    }
    private void Move_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireWritableLocalWorkspace()) return;
        var selected = viewModel.Selected;
        if (selected is null) return;
        var folders = EnumerateFolders(viewModel.AllRoots)
            .Where(folder => viewModel.CanMoveSelectedToDropTarget(folder.Id, TreeDropPlacement.Into))
            .Select(folder => new FolderMoveDestination(folder.Id, viewModel.GetFolderDisplayPath(folder.Id)))
            .ToList();
        var picker = NameControl(new ComboBox { ItemsSource = folders, DisplayMemberPath = nameof(FolderMoveDestination.Label), SelectedIndex = -1, Margin = new Thickness(0, 6, 0, 12), MinHeight = 34 }, "Destination folder picker");
        var root = new RadioButton { Content = "Top level", IsChecked = true };
        picker.SelectionChanged += (_, _) => root.IsChecked = false;
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = selected.IsFolder ? "Move folder" : "Move connection", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBlock { Text = $"Moving: {selected.Name}", TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = selected.Name, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(new TextBlock { Text = "Destination", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(root);
        panel.Children.Add(picker);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 10, 22, 18) };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var move = new Button { Content = "Move", IsDefault = true, MinWidth = 100, MinHeight = 34, Style = (Style)FindResource("PrimaryButton") };
        var dialog = new Window { Title = "Move item", Owner = this, Width = 460, Height = 310, MinWidth = 420, MinHeight = 280, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = CreateScrollableDialogLayout(panel, actions) };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");
        cancel.Click += (_, _) => dialog.Close();
        move.Click += (_, _) =>
        {
            Guid? destinationId = root.IsChecked == true ? null : (picker.SelectedItem as FolderMoveDestination)?.Id;
            if (root.IsChecked != true && destinationId is null)
            {
                WayPointMessageDialog.Show(dialog, "Choose a destination folder or select Top level.", "Move item", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            viewModel.Selected = viewModel.FindById(selected.Id);
            if (viewModel.IsSqlWorkspace)
            {
                var destination = destinationId.HasValue ? viewModel.FindById(destinationId.Value) : null;
                int position = destination?.Children.Count ?? viewModel.AllRoots.Count();
                dialog.Close();
                _ = MoveSqlConnectionAsync(selected, destination, position);
                return;
            }
            if (viewModel.MoveSelected(destinationId)) dialog.Close();
            else WayPointMessageDialog.Show(dialog, "The destination is no longer valid, or the item is already in that location.", "Move unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
        };
        actions.Children.Add(cancel);
        actions.Children.Add(move);
        ApplyDialogFrame(dialog); dialog.ShowDialog();
    }
    private Window CreateDetachedSessionWindow(string title, UIElement content, ConnectionNode source, string? sourceWorkspaceIdentity = null)
    {
        var window = new Window
        {
            Owner = this,
            Title = title,
            Width = Math.Clamp(ActualWidth, 900, 2200),
            Height = Math.Clamp(ActualHeight, 600, 1500),
            MinWidth = 720,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            Background = (Brush)FindResource("BackgroundBrush"),
            Content = content
        };
        window.SourceInitialized += (_, _) => WindowBackdrop.Apply(window, dark: !IsLightTheme(), WindowBackdrop.MainWindowMaterial);
        detachedSessionRegistry.Track(window, source.Id, sourceWorkspaceIdentity ?? viewModel.WorkspaceIdentity);
        return window;
    }
    private void ShowAll_Click(object sender, RoutedEventArgs e) => viewModel.ShowAll();
    private void ShowFavorites_Click(object sender, RoutedEventArgs e) => viewModel.ShowFavorites();
    private void ShowRecent_Click(object sender, RoutedEventArgs e) => viewModel.ShowRecent();
    private void TreeFilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(CreateContextMenuAction("All connections", (_, _) => viewModel.ShowAll()));
        menu.Items.Add(CreateContextMenuAction("Favorites", (_, _) => viewModel.ShowFavorites()));
        menu.Items.Add(CreateContextMenuAction("Recent connections", (_, _) => viewModel.ShowRecent()));
        menu.IsOpen = true;
    }
    private void TreeMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var sortConnections = CreateContextMenuAction("Sort connections alphanumerically", SortConnectionsAlphanumerically_Click);
        sortConnections.IsEnabled = viewModel.IsSqlWorkspace ? viewModel.IsSqlWorkspaceWritable : viewModel.StorageWritable;
        menu.Items.Add(sortConnections);
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateContextMenuAction("Refresh connections", RefreshConnections_Click));
        menu.IsOpen = true;
    }
    private async void SortConnectionsAlphanumerically_Click(object sender, RoutedEventArgs e)
    {
        if (!viewModel.IsSqlWorkspace)
        {
            try { _ = viewModel.SortConnectionsAlphanumerically(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
            {
                DiagnosticLog.Write("Local connection tree sort failed", ex);
                WayPointMessageDialog.Show(this, ex.Message, "Sort connections failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (!viewModel.IsSqlWorkspaceWritable) return;
        long generation = sqlWorkspaceGeneration.Current;
        var roots = viewModel.AllRoots.ToArray();
        try
        {
            var mutation = await sqlWorkspaceMutations.ExecuteAsync(generation,
                (writer, cancellationToken) => writer.SortAlphanumericallyAsync(roots, Environment.UserName, cancellationToken),
                cancellationToken: CancellationToken.None,
                refreshOverride: (changed, expectedGeneration) => changed
                    ? ReloadSqlWorkspaceAfterWriteAsync(expectedGeneration: expectedGeneration)
                    : Task.FromResult(true));
            if (!mutation.WorkspaceCurrent || generation != sqlWorkspaceGeneration.Current || !mutation.RefreshSucceeded)
                SuspendSqlWorkspaceAfterCommittedMutation("SQL alphanumeric sort", generation);
        }
        catch (SqlWorkspaceMutationRefreshException ex)
        {
            SuspendSqlWorkspaceAfterCommittedMutation("SQL alphanumeric sort", generation, ex);
        }
        catch (Exception ex) when (ex is TimeoutException or SqlException or IOException)
        {
            SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL alphanumeric sort", ex, generation);
        }
        catch (Exception ex) when (ex is DBConcurrencyException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            if (generation != sqlWorkspaceGeneration.Current) return;
            DiagnosticLog.Write("SQL alphanumeric sort was rejected", ex);
            WayPointMessageDialog.Show(this, ex.Message, "Sort connections failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL alphanumeric sort", ex, generation);
        }
    }
    private void SetAllFoldersExpanded(bool expanded)
    {
        foreach (var root in viewModel.AllRoots.Where(node => node.IsFolder).ToArray())
            viewModel.SetExpandedRecursively(root.Id, expanded);
        UpdateTreeExpandCollapseButton();
    }
    private void NavigationMenuToggle_Click(object sender, RoutedEventArgs e)
    {
        navigationMenuExpanded = !navigationMenuExpanded;
        AppMenuBar.IsEnabled = navigationMenuExpanded;
        string label = navigationMenuExpanded ? "Hide navigation menu" : "Show navigation menu";
        NavigationMenuToggleButton.ToolTip = label;
        AutomationProperties.SetName(NavigationMenuToggleButton, label);

        int generation = ++navigationMenuAnimationGeneration;
        double from = AppMenuReveal.ActualWidth;
        double to = navigationMenuExpanded ? AppMenuBar.Width : 0;
        AppMenuReveal.BeginAnimation(FrameworkElement.WidthProperty, null);
        AppMenuReveal.Width = from;
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            if (generation != navigationMenuAnimationGeneration) return;
            AppMenuReveal.BeginAnimation(FrameworkElement.WidthProperty, null);
            AppMenuReveal.Width = to;
        };
        AppMenuReveal.BeginAnimation(FrameworkElement.WidthProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }
    private void TreeExpandCollapse_Click(object sender, RoutedEventArgs e) => SetAllFoldersExpanded(!EnumerateFolders(viewModel.AllRoots).Any(node => node.IsExpanded));
    private void TreeExpansionChanged(object sender, RoutedEventArgs e) => UpdateTreeExpandCollapseButton();
    private void SetFolderExpanded(Guid folderId, bool expanded)
    {
        viewModel.SetExpandedRecursively(folderId, expanded);
        UpdateTreeExpandCollapseButton();
    }
    private void UpdateTreeExpandCollapseButton()
    {
        if (TreeExpandCollapseButton is null) return;
        bool anyExpanded = EnumerateFolders(viewModel.AllRoots).Any(node => node.IsExpanded);
        string action = anyExpanded ? "Collapse" : "Expand";
        TreeExpandCollapseButton.Content = action;
        TreeExpandCollapseButton.ToolTip = $"{action} all folders";
        AutomationProperties.SetName(TreeExpandCollapseButton, $"{action} all folders");
    }
    private void FavoritesMenu_Click(object sender, RoutedEventArgs e) => ShowConnectionListMenu(sender, viewModel.Favorites.OrderBy(n => n.Name).ToArray(), "No favorites yet");
    private void RecentMenu_Click(object sender, RoutedEventArgs e) => ShowConnectionListMenu(sender, viewModel.RecentlyUsed.ToArray(), "No recent connections");
    private void ShowConnectionListMenu(object sender, IReadOnlyList<ConnectionNode> nodes, string emptyLabel)
    {
        if (sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (nodes.Count == 0) menu.Items.Add(new MenuItem { Header = emptyLabel, IsEnabled = false });
        foreach (var node in nodes)
        {
            var entry = new MenuItem { Header = node.Name, ToolTip = $"{node.Protocol} · {node.Host}" };
            entry.Click += (_, _) => { viewModel.ShowAll(); viewModel.Selected = viewModel.FindById(node.Id); };
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }
    private void Panel_Click(object sender, RoutedEventArgs e)
    {
        settings = settings with { ShowConnectionsPanel = !settings.ShowConnectionsPanel };
        ApplyLayoutOptions(); SaveSettings();
    }
    private void TreeSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (TreeColumn.Width.Value > 0) lastTreeWidth = Math.Clamp(TreeColumn.Width.Value, 180, 600);
        SaveSettings();
    }
    private void ToolbarVisibility_Click(object sender, RoutedEventArgs e)
    {
        settings = settings with { ShowToolbar = ShowToolbarMenuItem.IsChecked };
        ApplyLayoutOptions(); SaveSettings();
    }
    private void StatusBarVisibility_Click(object sender, RoutedEventArgs e)
    {
        settings = settings with { ShowStatusBar = ShowStatusBarMenuItem.IsChecked };
        ApplyLayoutOptions(); SaveSettings();
    }
    private void ActiveSessions_Click(object sender, RoutedEventArgs e)
    {
        var session = viewModel.Sessions.LastOrDefault();
        if (session is not null) { viewModel.SelectedTab = session; return; }
        WayPointMessageDialog.Show(this, "There are no active sessions.", "Active sessions", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void ToggleFullscreen()
    {
        isFullscreen = !isFullscreen;
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (isFullscreen)
        {
            preFullscreenState = WindowState;
            TitleBarRow.Height = new GridLength(0); MenuRow.Height = new GridLength(0); StatusBarRow.Height = new GridLength(0);
            if (chrome is not null) chrome.CaptionHeight = 0;
            WindowState = WindowState.Maximized;
        }
        else
        {
            if (preFullscreenState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
                WindowState = WindowState.Maximized;
            }
            else WindowState = preFullscreenState;
            TitleBarRow.Height = new GridLength(48); MenuRow.Height = GridLength.Auto;
            if (chrome is not null) chrome.CaptionHeight = 48;
            ApplyLayoutOptions();
        }
    }
    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        Width = 1320; Height = 800; lastTreeWidth = 300;
        settings = settings with { ShowToolbar = true, ShowStatusBar = true, ShowConnectionsPanel = true };
        ApplyLayoutOptions(); SaveSettings();
    }
    private void ApplyLayoutOptions()
    {
        TreeColumn.Width = settings.ShowConnectionsPanel ? new GridLength(lastTreeWidth) : new GridLength(0);
        TreeSplitterColumn.Width = settings.ShowConnectionsPanel ? new GridLength(5) : new GridLength(0);
        CommandActions.Visibility = settings.ShowToolbar ? Visibility.Visible : Visibility.Collapsed;
        StatusBarRow.Height = settings.ShowStatusBar && !isFullscreen ? new GridLength(30) : new GridLength(0);
        ShowToolbarMenuItem.IsChecked = settings.ShowToolbar;
        ShowStatusBarMenuItem.IsChecked = settings.ShowStatusBar;
    }
    private void Properties_Click(object sender, RoutedEventArgs e) => ConnectionProperties_Click(sender, e);
    private void ConnectionProperties_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireWritableLocalWorkspace()) return;
        if (viewModel.Selected is { IsFolder: false } node) ShowConnectionProperties(node, viewModel.IsSqlWorkspace ? SaveSqlConnectionPropertiesAsync : null);
        else if (viewModel.Selected is { IsFolder: true } folder)
            ShowFolderProperties(folder);
    }
    private void Activity_Click(object sender, RoutedEventArgs e)
    {
        var list = new ListView { ItemsSource = viewModel.Activity, Margin = new Thickness(16) };
        list.ItemTemplate = new DataTemplate(typeof(ActivityEntry));
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        var time = new FrameworkElementFactory(typeof(TextBlock)); time.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Time") { StringFormat = "{}{0:yyyy-MM-dd HH:mm:ss}" }); panel.AppendChild(time);
        var action = new FrameworkElementFactory(typeof(TextBlock)); action.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Action") { StringFormat = "{}{0}" }); panel.AppendChild(action);
        var item = new FrameworkElementFactory(typeof(TextBlock)); item.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Item")); panel.AppendChild(item); list.ItemTemplate.VisualTree = panel;
        var dialog = new Window { Title = "Activity history", Owner = this, Width = 460, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = list };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush"); ApplyDialogFrame(dialog); dialog.ShowDialog();
    }
    private void CredentialManager_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window { Title = "Credential Manager", Owner = this, Width = 560, Height = 480, MinWidth = 460, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var layout = new DockPanel { Margin = new Thickness(22) };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = "Saved credentials", FontSize = 19, FontWeight = FontWeights.SemiBold });
        var status = new TextBlock { Text = "Passwords are stored in this Windows user's Credential Manager. This list never displays them.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); heading.Children.Add(status);
        DockPanel.SetDock(heading, Dock.Top); layout.Children.Add(heading);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var forget = new Button { Content = "Forget selected", IsEnabled = false };
        var close = new Button { Content = "Close", IsCancel = true, Margin = new Thickness(8, 2, 0, 2) };
        close.Click += (_, _) => dialog.Close(); footer.Children.Add(forget); footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var list = new ListBox { Background = (Brush)FindResource("BackgroundBrush"), Foreground = (Brush)FindResource("TextBrush"), BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(5) };
        var rowTemplate = new DataTemplate(typeof(ConnectionNode));
        var row = new FrameworkElementFactory(typeof(StackPanel)); row.SetValue(FrameworkElement.MarginProperty, new Thickness(9, 7, 9, 7));
        var connectionName = new FrameworkElementFactory(typeof(TextBlock)); connectionName.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name")); connectionName.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold); row.AppendChild(connectionName);
        var detail = new FrameworkElementFactory(typeof(TextBlock)); detail.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Host") { StringFormat = "{}{0}" }); detail.SetValue(TextBlock.FontSizeProperty, 11d); detail.SetValue(TextBlock.ForegroundProperty, FindResource("MutedBrush")); row.AppendChild(detail);
        var protocol = new FrameworkElementFactory(typeof(TextBlock)); protocol.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Protocol")); protocol.SetValue(TextBlock.FontSizeProperty, 10d); protocol.SetValue(TextBlock.ForegroundProperty, FindResource("AccentBrush")); row.AppendChild(protocol);
        rowTemplate.VisualTree = row; list.ItemTemplate = rowTemplate;
        void Refresh()
        {
            IEnumerable<ConnectionNode> Flatten(IEnumerable<ConnectionNode> nodes)
            {
                foreach (var node in nodes) { yield return node; foreach (var child in Flatten(node.Children)) yield return child; }
            }
            var saved = new List<ConnectionNode>();
            foreach (var connection in Flatten(viewModel.AllRoots).Where(node => !node.IsFolder))
            {
                try { if (WindowsCredentialStore.Exists(connection, viewModel.GetEffectiveSettings(connection.Id)?.Port, viewModel.GetEffectiveRdpOptions(connection.Id) ?? connection.RdpOptions)) saved.Add(connection); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidDataException)
                { DiagnosticLog.Write("Credential inventory failed", ex); }
            }
            list.ItemsSource = saved;
            status.Text = saved.Count == 0
                ? "No saved credentials were found. Passwords are never displayed in this window."
                : $"{saved.Count} saved credential{(saved.Count == 1 ? "" : "s")}. Passwords are stored in Windows Credential Manager and never displayed here.";
            forget.IsEnabled = false;
        }
        list.SelectionChanged += (_, _) => forget.IsEnabled = list.SelectedItem is ConnectionNode;
        forget.Click += (_, _) =>
        {
            if (list.SelectedItem is not ConnectionNode selected) return;
            if (WayPointMessageDialog.Show(dialog, $"Forget the saved credential for {selected.Name}? You will need to enter it again the next time you connect.", "Forget credential", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { WindowsCredentialStore.Delete(selected, viewModel.GetEffectiveSettings(selected.Id)?.Port, viewModel.GetEffectiveRdpOptions(selected.Id) ?? selected.RdpOptions); Refresh(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidDataException)
            { DiagnosticLog.Write("Credential deletion failed", ex); WayPointMessageDialog.Show(dialog, "Windows Credential Manager could not remove that credential.", "Credential manager", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        layout.Children.Add(list); Refresh(); dialog.Content = layout; ApplyDialogFrame(dialog); dialog.ShowDialog();
    }
    private async void RecycleBin_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.IsSqlWorkspace)
        {
            try { await ShowSqlArchiveAsync(); }
            catch (Exception ex)
            {
                DiagnosticLog.Write("SQL recycle bin operation failed", ex);
                WayPointMessageDialog.Show(this, "WayPoint could not open or refresh the SQL recycle bin. The current connection tree remains available.", "Recycle bin unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }
        var dialog = new Window { Owner = this, Title = "Recycle bin", Width = 560, Height = 500, MinWidth = 460, MinHeight = 380, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("PanelBrush") };
        var layout = new DockPanel { Margin = new Thickness(22) };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = "Recycle bin", FontSize = 19, FontWeight = FontWeights.SemiBold });
        var description = new TextBlock { Text = "Deleted items remain recoverable here with their original folder placement.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) }; description.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); heading.Children.Add(description);
        DockPanel.SetDock(heading, Dock.Top); layout.Children.Add(heading);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var restore = new Button { Content = "Restore item", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), IsEnabled = false };
        var close = new Button { Content = "Close", IsCancel = true, Margin = new Thickness(8, 2, 0, 2) }; close.Click += (_, _) => dialog.Close();
        var list = new ListBox { ItemsSource = viewModel.RecycledItems, Background = (Brush)FindResource("BackgroundBrush"), Foreground = (Brush)FindResource("TextBrush"), BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(5) };
        var row = new DataTemplate(typeof(ConnectionNode)); var rowStack = new FrameworkElementFactory(typeof(StackPanel)); rowStack.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 7, 8, 7));
        var name = new FrameworkElementFactory(typeof(TextBlock)); name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name")); name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold); rowStack.AppendChild(name);
        var metadata = new FrameworkElementFactory(typeof(TextBlock)); metadata.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Protocol")); metadata.SetValue(TextBlock.FontSizeProperty, 11d); metadata.SetValue(TextBlock.ForegroundProperty, FindResource("MutedBrush")); rowStack.AppendChild(metadata);
        row.VisualTree = rowStack; list.ItemTemplate = row;
        list.SelectionChanged += (_, _) => restore.IsEnabled = list.SelectedItem is ConnectionNode;
        restore.Click += (_, _) =>
        {
            if (list.SelectedItem is not ConnectionNode item) return;
            if (!viewModel.RestoreItem(item.Id)) { WayPointMessageDialog.Show(dialog, "The original folder is unavailable. Restore that folder first.", "Cannot restore item", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            list.ItemsSource = viewModel.RecycledItems;
            restore.IsEnabled = false;
        };
        footer.Children.Add(restore); footer.Children.Add(close); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer); layout.Children.Add(list);
        dialog.Content = layout; ApplyDialogFrame(dialog); dialog.ShowDialog();
    }

    private async Task ShowSqlArchiveAsync()
    {
        long dialogWorkspaceGeneration = sqlWorkspaceGeneration.Current;
        var dialog = new Window { Owner = this, Title = "SQL recycle bin", Width = 600, Height = 480, MinWidth = 500, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("PanelBrush") };
        var layout = new DockPanel { Margin = new Thickness(22) };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = "SQL recycle bin", FontSize = 19, FontWeight = FontWeights.SemiBold });
        var description = new TextBlock { Text = "Deleted SQL records are archived transactionally and can be restored with their original identifiers and folder placement.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
        description.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); heading.Children.Add(description);
        DockPanel.SetDock(heading, Dock.Top); layout.Children.Add(heading);

        var list = new ListBox { Background = (Brush)FindResource("BackgroundBrush"), Foreground = (Brush)FindResource("TextBrush"), BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(5), DisplayMemberPath = nameof(SqlArchiveBatch.Display) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var restore = new Button { Content = "Restore archive", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), IsEnabled = false };
        var close = new Button { Content = "Close", IsCancel = true, Margin = new Thickness(8, 2, 0, 2) };
        bool restoring = false;
        close.Click += (_, _) => dialog.Close();
        list.SelectionChanged += (_, _) => restore.IsEnabled = list.SelectedItem is SqlArchiveBatch && !restoring;
        restore.Click += async (_, _) =>
        {
            if (list.SelectedItem is not SqlArchiveBatch selected || restoring) return;
            if (!sqlWorkspaceGeneration.IsCurrent(dialogWorkspaceGeneration))
            {
                if (dialog.IsVisible) dialog.Close();
                return;
            }
            long generation = dialogWorkspaceGeneration;
            restoring = true;
            restore.IsEnabled = false;
            SqlWorkspaceMutationResult<int> mutation;
            try
            {
                mutation = await sqlWorkspaceMutations.ExecuteAsync<int>(generation,
                    (writer, cancellationToken) => writer.RestoreAsync(selected, Environment.UserName, cancellationToken),
                    refreshOverride: (count, expectedGeneration) => ReloadSqlWorkspaceAfterWriteAsync(
                        expectedGeneration: expectedGeneration,
                        owner: dialog,
                        failureMessage: $"The archive was restored ({count:N0} item{(count == 1 ? "" : "s")}), but WayPoint could not refresh the connection tree. Use Refresh after checking the database connection.",
                        failureTitle: "Restore completed; refresh required"));
            }
            catch (SqlWorkspaceMutationRefreshException ex)
            {
                SuspendSqlWorkspaceAfterCommittedMutation("SQL archive restore", generation, ex, dialog);
                restoring = false;
                if (dialog.IsVisible) dialog.Close();
                return;
            }
            catch (Exception ex) when (ex is TimeoutException or SqlException or DBConcurrencyException or IOException or InvalidOperationException or InvalidDataException)
            {
                if (ex is TimeoutException or SqlException or IOException)
                {
                    SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL archive restore", ex, generation, dialog);
                    restoring = false;
                    if (generation != sqlWorkspaceGeneration.Current) { if (dialog.IsVisible) dialog.Close(); }
                    else restore.IsEnabled = list.SelectedItem is SqlArchiveBatch;
                    return;
                }
                if (generation != sqlWorkspaceGeneration.Current) { restoring = false; if (dialog.IsVisible) dialog.Close(); return; }
                else
                {
                    DiagnosticLog.Write("SQL archive restore failed", ex);
                    WayPointMessageDialog.Show(dialog, "The restore was rejected. Refresh the tree and recycle bin before trying again.", "Restore failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                restoring = false;
                restore.IsEnabled = list.SelectedItem is SqlArchiveBatch;
                return;
            }
            catch (Exception ex)
            {
                SuspendSqlWorkspaceAfterUnconfirmedMutation("SQL archive restore", ex, generation, dialog);
                restoring = false;
                if (generation != sqlWorkspaceGeneration.Current) { if (dialog.IsVisible) dialog.Close(); }
                else restore.IsEnabled = list.SelectedItem is SqlArchiveBatch;
                return;
            }
            restoring = false;
            if (!mutation.WorkspaceCurrent || generation != sqlWorkspaceGeneration.Current)
            {
                SuspendSqlWorkspaceAfterCommittedMutation("SQL archive restore", generation, owner: dialog);
                if (dialog.IsVisible) dialog.Close();
                return;
            }
            if (!mutation.RefreshSucceeded) { restore.IsEnabled = list.SelectedItem is SqlArchiveBatch; return; }
            WayPointMessageDialog.Show(dialog, $"Restored {mutation.Value:N0} item{(mutation.Value == 1 ? "" : "s")}.", "Archive restored", MessageBoxButton.OK, MessageBoxImage.Information);
            await RefreshArchivesAsync();
            if (!sqlWorkspaceGeneration.IsCurrent(dialogWorkspaceGeneration) && dialog.IsVisible) dialog.Close();
            if (dialog.IsVisible) restore.IsEnabled = list.SelectedItem is SqlArchiveBatch;
        };
        footer.Children.Add(restore); footer.Children.Add(close); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer); layout.Children.Add(list);
        dialog.Content = layout; ApplyDialogFrame(dialog);
        await RefreshArchivesAsync();
        if (!sqlWorkspaceGeneration.IsCurrent(dialogWorkspaceGeneration))
        {
            return;
        }
        dialog.ShowDialog();

        async Task RefreshArchivesAsync()
        {
            if (!sqlWorkspaceGeneration.IsCurrent(dialogWorkspaceGeneration)) return;
            try
            {
                var batches = await CreateSqlWriter().GetRestorableArchivesAsync();
                if (!sqlWorkspaceGeneration.IsCurrent(dialogWorkspaceGeneration)) return;
                list.ItemsSource = batches;
                restore.IsEnabled = list.Items.Count > 0 && list.SelectedItem is SqlArchiveBatch;
            }
            catch (Exception ex)
            {
                if (!sqlWorkspaceGeneration.IsCurrent(dialogWorkspaceGeneration)) return;
                DiagnosticLog.Write("SQL archive list could not be loaded", ex);
                list.ItemsSource = Array.Empty<SqlArchiveBatch>();
                WayPointMessageDialog.Show(dialog, "WayPoint could not load the SQL recycle bin. Confirm the database connection and safe write schema, then try again.", "Recycle bin unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
    private (string? Password, bool Remember) PromptForConnectionListPassword(Window owner)
    {
        var prompt = new Window { Title = "Unlock mRemoteNG credentials", Owner = owner, Width = 430, Height = 280, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        prompt.SetResourceReference(BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = "Connection-list password", FontSize = 17, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "This is the mRemoteNG master password, not the SQL Server password. WayPoint uses it to unlock the connection credentials.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 12) });
        var password = new PasswordBox(); panel.Children.Add(password);
        var remember = new CheckBox { Content = "Remember securely for this SQL workspace on this Windows account", Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(remember);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 15, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var unlock = new Button { Content = "Unlock", IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        unlock.Click += (_, _) => { prompt.Tag = (password.Password, remember.IsChecked == true); prompt.DialogResult = true; };
        actions.Children.Add(cancel); actions.Children.Add(unlock); panel.Children.Add(actions); prompt.Content = panel; ApplyDialogFrame(prompt);
        var value = prompt.ShowDialog() == true && prompt.Tag is ValueTuple<string, bool> selection
            ? ((string?)selection.Item1, selection.Item2)
            : ((string?)null, false);
        password.Clear();
        return value;
    }
    private void BackupRecovery_Click(object sender, RoutedEventArgs e)
    {
        var action = WayPointMessageDialog.Show(this, "Choose Yes to create an encrypted backup, or No to restore one.", "Backup and recovery", MessageBoxButton.YesNoCancel, MessageBoxImage.Information);
        if (action == MessageBoxResult.Cancel) return;
        if (action == MessageBoxResult.Yes)
        {
            var backup = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Create an encrypted WayPoint backup",
                Filter = "WayPoint encrypted backup (*.waypointbackup)|*.waypointbackup",
                DefaultExt = ".waypointbackup",
                AddExtension = true,
                FileName = $"waypoint-backup-{DateTime.Now:yyyyMMdd}.waypointbackup"
            };
            if (backup.ShowDialog(this) != true) return;
            try
            {
                using (LocalConnectionRepository.AcquireWorkspaceLock(WorkspacePaths.File("connections.json")))
                    WorkspaceBackupService.Create(WorkspacePaths.Root, backup.FileName);
                WayPointMessageDialog.Show(this, "The protected workspace backup is ready. It can be restored by the same Windows user on this PC.", "Backup created", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
            {
                DiagnosticLog.Write("Workspace backup creation failed", ex);
                WayPointMessageDialog.Show(this, "The workspace backup could not be created. Check the local files and destination, then try again.", "Backup failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (viewModel.SessionCount != "0 sessions")
        {
            WayPointMessageDialog.Show(this, "Disconnect all active sessions before restoring a workspace backup.", "Restore unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var restorePicker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Restore an encrypted WayPoint backup",
            Filter = "WayPoint encrypted backup (*.waypointbackup)|*.waypointbackup",
            CheckFileExists = true
        };
        if (restorePicker.ShowDialog(this) != true) return;
        if (WayPointMessageDialog.Show(this, "Restoring replaces the local connections, templates, settings and related workspace records. A rollback copy will be kept in the WayPoint data folder. Continue?", "Confirm workspace restore", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (!viewModel.StorageWritable)
        {
            WayPointMessageDialog.Show(this, "The current connection store is read-only, so restore is disabled to protect its contents.", "Restore unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            string rollback;
            using (LocalConnectionRepository.AcquireWorkspaceLock(WorkspacePaths.File("connections.json")))
                rollback = WorkspaceBackupService.Restore(WorkspacePaths.Root, restorePicker.FileName);
            suppressShutdownPersistence = true;
            var processPath = Environment.ProcessPath;
            try
            {
                if (string.IsNullOrWhiteSpace(processPath)) throw new InvalidOperationException("The running application path is unavailable.");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(processPath) { UseShellExecute = true });
            }
            catch (Exception launchError)
            {
                DiagnosticLog.Write("WayPoint restarted manually after workspace restore", launchError);
                WayPointMessageDialog.Show(this, $"Backup restored. A rollback copy is at {rollback}. Close WayPoint and open it again to load the restored workspace.", "Restore complete", MessageBoxButton.OK, MessageBoxImage.Information);
                Application.Current.Shutdown();
                return;
            }
            WayPointMessageDialog.Show(this, $"Backup restored. A rollback copy is at {rollback}. WayPoint will now restart.", "Restore complete", MessageBoxButton.OK, MessageBoxImage.Information);
            Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or InvalidOperationException)
        {
            DiagnosticLog.Write("Workspace restore failed", ex);
            WayPointMessageDialog.Show(this, "The backup was rejected or could not be applied. WayPoint left the current workspace unchanged or restored it from the rollback copy.", "Restore failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private void SwitchWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (viewModel.SessionCount != "0 sessions")
        {
            WayPointMessageDialog.Show(this, "Disconnect all active sessions before switching workspaces.", "Switch workspace", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (viewModel.IsSqlWorkspace)
        {
            ReturnToLocalWorkspace_Click(sender, e);
            return;
        }
        if (WorkspacePaths.HasEnvironmentOverride)
        {
            WayPointMessageDialog.Show(this, "The WAYPOINT_HOME environment override is active. Clear it before choosing a workspace from WayPoint.", "Workspace override active", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose a local WayPoint workspace",
            InitialDirectory = WorkspacePaths.Root,
            Multiselect = false
        };
        if (picker.ShowDialog(this) != true) return;
        var targetRoot = Path.GetFullPath(picker.FolderName);
        if (string.Equals(targetRoot, WorkspacePaths.Root, StringComparison.OrdinalIgnoreCase)) return;
        var targetConnections = Path.Combine(targetRoot, "connections.json");
        if (File.Exists(targetConnections))
        {
            try { WorkspaceViewModel.ValidateStoreForRestore(ProtectedStoreFile.Read(targetConnections)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or FormatException)
            {
                WayPointMessageDialog.Show(this, "The selected folder contains a connection store that cannot be validated by this Windows user. WayPoint left it unchanged.", "Workspace unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        if (WayPointMessageDialog.Show(this, $"Switch to the local workspace at {targetRoot}? WayPoint will restart. Your current workspace will remain in place.", "Confirm workspace switch", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            viewModel.SaveViewState();
            SaveSettings();
            WorkspacePaths.SelectRoot(targetRoot);
            suppressShutdownPersistence = true;
            var processPath = Environment.ProcessPath;
            try
            {
                if (string.IsNullOrWhiteSpace(processPath)) throw new InvalidOperationException("The running application path is unavailable.");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(processPath) { UseShellExecute = true });
            }
            catch (Exception launchError)
            {
                DiagnosticLog.Write("WayPoint workspace switched; restart manually", launchError);
                WayPointMessageDialog.Show(this, "The workspace has been selected. Close WayPoint and open it again to load the selected workspace.", "Restart WayPoint", MessageBoxButton.OK, MessageBoxImage.Information);
                Application.Current.Shutdown();
                return;
            }
            WayPointMessageDialog.Show(this, "Workspace switched. WayPoint will now restart.", "Workspace switched", MessageBoxButton.OK, MessageBoxImage.Information);
            Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            DiagnosticLog.Write("Workspace switch could not be saved", ex);
            WayPointMessageDialog.Show(this, "WayPoint could not switch workspaces. The current workspace is still available.", "Workspace switch failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private static TextBox AddSettingField(Panel panel, string label, string value)
    {
        var labelElement = new TextBlock { Text = label, Margin = new Thickness(0, 2, 0, 2) };
        AutomationProperties.SetName(labelElement, label);
        panel.Children.Add(labelElement);
        var input = new TextBox { Text = value, Margin = new Thickness(0, 2, 0, 6) };
        AutomationProperties.SetName(input, label);
        AutomationProperties.SetLabeledBy(input, labelElement);
        panel.Children.Add(input);
        return input;
    }
    private static T NameControl<T>(T control, string accessibleName, FrameworkElement? label = null) where T : UIElement
    {
        AutomationProperties.SetName(control, accessibleName);
        if (label is not null) AutomationProperties.SetLabeledBy(control, label);
        return control;
    }
    private void ApplyDialogFrame(Window dialog)
    {
        if (dialog.Content is not UIElement content) return;
        // The content must be detached before it is placed inside the shared chrome.
        // A WPF element cannot have both the Window and the frame as logical parents.
        dialog.Content = null;
        if (!double.IsNaN(dialog.Height) && dialog.Height > 0) dialog.Height += 42;
        if (!double.IsNaN(dialog.MinHeight) && dialog.MinHeight > 0) dialog.MinHeight += 42;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var titleBar = new Border { Padding = new Thickness(16, 0, 8, 0), BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent };
        titleBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        titleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) is not null) return;
            if (e.ClickCount == 2 && dialog.ResizeMode != ResizeMode.NoResize)
                dialog.WindowState = dialog.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else if (e.LeftButton == MouseButtonState.Pressed) dialog.DragMove();
        };
        var titleDock = new DockPanel { LastChildFill = true };
        var close = new Button { Content = "×", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(12, 3, 12, 3), ToolTip = "Close" };
        AutomationProperties.SetName(close, "Close dialog");
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        close.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; dialog.Close(); };
        close.Click += (_, _) => dialog.Close();
        DockPanel.SetDock(close, Dock.Right); titleDock.Children.Add(close);
        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var mark = new System.Windows.Shapes.Path { Width = 20, Height = 20, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 9, 0), Data = Geometry.Parse("M2,4 L7,17 L11,8 L15,17 L20,4"), StrokeThickness = 2.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        mark.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush");
        brand.Children.Add(mark);
        var title = new TextBlock { Text = dialog.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush"); brand.Children.Add(title); titleDock.Children.Add(brand);
        titleBar.Child = titleDock; Grid.SetRow(titleBar, 0); root.Children.Add(titleBar);
        var body = new Border { CornerRadius = new CornerRadius(0, 0, 8, 8), ClipToBounds = true, Child = content };
        body.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        Grid.SetRow(body, 1); root.Children.Add(body);
        var frame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            SnapsToDevicePixels = true,
            Effect = (System.Windows.Media.Effects.Effect)FindResource("DialogShadow"),
            Child = root
        };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "DialogFrameBrush");
        dialog.WindowStyle = WindowStyle.None;
        dialog.AllowsTransparency = false;
        dialog.Background = Brushes.Transparent;
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 42,
            ResizeBorderThickness = new Thickness(dialog.ResizeMode == ResizeMode.NoResize ? 0 : 6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(10),
            UseAeroCaptionButtons = false
        });
        dialog.Content = frame;
        dialog.SourceInitialized += (_, _) => WindowBackdrop.Apply(dialog, dark: !IsLightTheme(), WindowBackdrop.TransientWindowMaterial);
    }

    private static DockPanel CreateScrollableDialogLayout(UIElement content, UIElement footer)
    {
        var layout = new DockPanel();
        KeyboardNavigation.SetTabNavigation(layout, KeyboardNavigationMode.Continue);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var formScroll = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        KeyboardNavigation.SetTabNavigation(formScroll, KeyboardNavigationMode.Continue);
        layout.Children.Add(formScroll);
        return layout;
    }
    private void SystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) { if (theme == "System") Dispatcher.BeginInvoke(ApplyTheme); }
    private void ApplyTheme()
    {
        bool light = IsLightTheme();
        ApplyWindowChrome();
        string[] colors = light
            ? new[] { "#FFF0F4FA", "#EAFBFDFF", "#FFFFFFFF", ThemePalette.GetTextHex(true), ThemePalette.GetMutedTextHex(true), "#FFC8D3E1", "#FF137FB9", "#2A137FB9", "#4A137FB9" }
            : new[] { "#FF0D1522", "#E6192435", "#FF202E43", ThemePalette.GetTextHex(false), ThemePalette.GetMutedTextHex(false), "#FF3C4D64", "#FF32C4EE", "#3332C4EE", "#553776F6" };
        string accent = ThemePalette.GetAccentHex(settings.Accent, light);
        string rgb = accent[3..];
        colors[6] = accent; colors[7] = "#33" + rgb; colors[8] = "#55" + rgb;
        string[] keys = ["BackgroundBrush", "PanelBrush", "RaisedBrush", "TextBrush", "MutedBrush", "BorderBrush", "AccentBrush", "AccentSoftBrush", "SelectionBrush"];
        for (int i = 0; i < keys.Length; i++) Application.Current.Resources[keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
        var workspaceSurface = new LinearGradientBrush
        {
            StartPoint = new Point(0.12, 0),
            EndPoint = new Point(0.88, 1)
        };
        workspaceSurface.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(light ? "#FFF9FBFE" : "#FF182438"), 0));
        workspaceSurface.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(light ? "#FFF1F5FA" : "#FF111B2A"), 0.62));
        workspaceSurface.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(light ? "#FFF3F7FB" : "#FF14243A"), 1));
        Application.Current.Resources["WorkspaceBrush"] = workspaceSurface;
        Application.Current.Resources["TerminalBackgroundColor"] = (Color)ColorConverter.ConvertFromString(light ? "#FFF9FBFE" : "#FF111B2B");
        Application.Current.Resources["TerminalForegroundColor"] = (Color)ColorConverter.ConvertFromString(light ? ThemePalette.GetTextHex(true) : ThemePalette.GetTextHex(false));
        Application.Current.Resources["WarningBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#FF8E5600" : "#FFFFC66D"));
        Application.Current.Resources["DialogSurfaceBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#F2F6F9FD" : "#E6192435"));
        Application.Current.Resources["PopupBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#FFFCFDFF" : "#FF172335"));
        Application.Current.Resources["DialogFrameBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#FFB9C8D9" : "#FF49627F"));
        Application.Current.Resources["AccentButtonBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#FFD9F1F8" : accent));
        Application.Current.Resources["AccentButtonHoverBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#FFC5E8F3" : "#FF52D5FA"));
        Application.Current.Resources["AccentButtonTextBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#FF16445C" : "#FF0D1522"));
        Application.Current.Resources["AccentButtonBorderBrush"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? "#FF9CCFE0" : accent));
        Application.Current.Resources["DialogShadow"] = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = (Color)ColorConverter.ConvertFromString("#FF070D19"), BlurRadius = light ? 14 : 24,
            ShadowDepth = light ? 0 : 5, Opacity = light ? 0 : 0.3
        };
        Application.Current.Resources["PanelShadow"] = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = (Color)ColorConverter.ConvertFromString(light ? "#FF8291A5" : "#FF070D19"),
            BlurRadius = light ? 16 : 24,
            ShadowDepth = light ? 1 : 5,
            Opacity = light ? 0.035 : 0.3
        };
        Application.Current.Resources["TreeRowPadding"] = settings.TreeDensity == "Compact" ? new Thickness(4, 1, 4, 1) : new Thickness(4, 4, 4, 4);
        foreach (Window window in Application.Current.Windows)
            WindowBackdrop.Apply(window, dark: !light, ReferenceEquals(window, this) ? WindowBackdrop.MainWindowMaterial : WindowBackdrop.TransientWindowMaterial);
    }
}
