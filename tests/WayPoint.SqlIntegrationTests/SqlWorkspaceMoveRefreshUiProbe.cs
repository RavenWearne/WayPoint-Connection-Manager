using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using WayPoint.App;

internal static class SqlWorkspaceMoveRefreshUiProbe
{
    private static readonly SqlServerProfile Profile = new(@"(localdb)\WayPointMRemoteTest", "WayPointMRemoteTestDb", true);

    internal static async Task CleanupAbandonedAsync()
    {
        var reader = new SqlConnectionReader();
        var writer = new SqlConnectionWriter(Profile);
        var snapshot = await reader.LoadAsync(Profile, mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
        foreach (var root in snapshot.Roots.Where(node => node.IsFolder &&
            (node.Name.StartsWith("WayPoint refresh source ", StringComparison.Ordinal) ||
             node.Name.StartsWith("WayPoint refresh destination ", StringComparison.Ordinal))).ToArray())
        {
            await writer.DeleteSubtreeAsync(root, "WayPoint UI refresh probe recovery cleanup");
            snapshot = await reader.LoadAsync(Profile, mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
        }
        Console.WriteLine("Abandoned WayPoint UI refresh probe roots were archived and removed from the isolated SQL fixture.");
    }

    internal static async Task RunAsync()
    {
        var firstChance = new ConcurrentBag<string>();
        void CaptureFirstChance(object? _, FirstChanceExceptionEventArgs eventArgs)
        {
            if (eventArgs.Exception is NullReferenceException &&
                eventArgs.Exception.StackTrace?.Contains("WayPoint.App", StringComparison.Ordinal) == true)
                firstChance.Add(eventArgs.Exception.StackTrace);
        }

        AppDomain.CurrentDomain.FirstChanceException += CaptureFirstChance;
        try
        {
            var writer = new SqlConnectionWriter(Profile);
            string suffix = Guid.NewGuid().ToString("N");
            var sourceFolder = new ConnectionNode { Name = $"WayPoint refresh source {suffix}", Protocol = "Folder" };
            var destinationFolder = new ConnectionNode { Name = $"WayPoint refresh destination {suffix}", Protocol = "Folder" };
            var nestedFolder = new ConnectionNode { Name = $"WayPoint refresh nested {suffix}", Protocol = "Folder" };
            var connection = new ConnectionNode { Name = $"WayPoint refresh connection {suffix}", Protocol = "RDP", Host = "refresh-probe.invalid" };
            var nestedConnection = new ConnectionNode { Name = $"WayPoint refresh nested connection {suffix}", Protocol = "SSH", Host = "refresh-probe.invalid" };
            var fixtureIds = new[] { sourceFolder.Id, destinationFolder.Id, nestedFolder.Id, connection.Id, nestedConnection.Id };
            try
            {
                await writer.CreateAsync(sourceFolder, null, "WayPoint UI refresh probe");
                await writer.CreateAsync(destinationFolder, null, "WayPoint UI refresh probe");
                await writer.CreateAsync(nestedFolder, sourceFolder, "WayPoint UI refresh probe");
                await writer.CreateAsync(connection, sourceFolder, "WayPoint UI refresh probe");
                await writer.CreateAsync(nestedConnection, nestedFolder, "WayPoint UI refresh probe");
                await RunWpfProbeAsync(sourceFolder.Id, destinationFolder.Id, nestedFolder.Id, connection.Id, nestedConnection.Id);
                Console.WriteLine("The actual WayPoint SQL connection and folder move handlers committed and refreshed their tree successfully.");
            }
            finally
            {
                var reader = new SqlConnectionReader();
                var snapshot = await reader.LoadAsync(Profile, mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
                foreach (var id in new[] { sourceFolder.Id, destinationFolder.Id })
                {
                    var root = Find(snapshot.Roots, id);
                    if (root is null) continue;
                    await writer.DeleteSubtreeAsync(root, "WayPoint UI refresh probe cleanup");
                    snapshot = await reader.LoadAsync(Profile, mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
                }
                foreach (var remainingId in fixtureIds)
                    if (Find(snapshot.Roots, remainingId) is { } stray)
                        await writer.DeleteSubtreeAsync(stray, "WayPoint UI refresh probe cleanup");
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= CaptureFirstChance;
            if (firstChance.Count > 0)
            {
                Console.WriteLine("Captured WayPoint NullReferenceException call sites:");
                foreach (string stack in firstChance.Distinct().Take(8)) Console.WriteLine(stack);
            }
        }
    }

    private static async Task RunWpfProbeAsync(Guid sourceFolderId, Guid destinationFolderId, Guid nestedFolderId,
        Guid connectionId, Guid nestedConnectionId)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() => RunApplication(completion, sourceFolderId, destinationFolderId,
            nestedFolderId, connectionId, nestedConnectionId)) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromMinutes(2));
        if (!uiThread.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException("The SQL refresh UI probe dispatcher did not stop.");
    }

    private static void RunApplication(TaskCompletionSource completion, Guid sourceFolderId, Guid destinationFolderId,
        Guid nestedFolderId, Guid connectionId, Guid nestedConnectionId)
    {
        string previousHome = Environment.GetEnvironmentVariable("WAYPOINT_HOME") ?? "";
        string workspaceRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "ui-move-refresh-" + Guid.NewGuid().ToString("N")));
        try
        {
            Environment.SetEnvironmentVariable("WAYPOINT_HOME", workspaceRoot);
            var app = new App();
            app.InitializeComponent();
            app.Startup += (_, _) => app.Dispatcher.BeginInvoke(new Action(() =>
            {
                var mainWindow = app.MainWindow as MainWindow
                    ?? throw new InvalidOperationException("The WPF startup URI did not create the WayPoint main window.");
                mainWindow.Opacity = 0;
                mainWindow.ShowInTaskbar = false;
                mainWindow.WindowState = WindowState.Minimized;
                var modalCloser = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                modalCloser.Tick += (_, _) =>
                {
                    foreach (Window dialog in app.Windows.OfType<Window>().Where(window => !ReferenceEquals(window, mainWindow) && window.IsVisible).ToArray())
                        dialog.Close();
                };
                modalCloser.Start();

                async void RunProbe()
                {
                    try
                    {
                        var generation = GetField<WorkspaceGenerationGate>(mainWindow, "sqlWorkspaceGeneration");
                        long workspaceGeneration = generation.Advance();
                        var contexts = GetField<SqlWorkspaceContextStore>(mainWindow, "sqlWorkspaceContexts");
                        contexts.Publish(new SqlWorkspaceContext(Profile, null, MRemoteNgSqlCredentialCrypto.DefaultRootKey));

                        var reader = new SqlConnectionReader();
                        var loaded = await reader.LoadAsync(Profile, mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
                        var viewModel = GetField<WorkspaceViewModel>(mainWindow, "viewModel");
                        viewModel.SetSqlWorkspacePreferences([], []);
                        viewModel.ShowSqlWorkspace(loaded.Roots, Profile.Database, writable: true, SqlWorkspaceKey.For(Profile));
                        SetField(mainWindow, "sqlWorkspaceRevision", loaded.Revision);
                        SetField(mainWindow, "sqlSchemaReady", true);
                        var applySqlUi = typeof(MainWindow).GetMethod("ApplySqlWorkspaceUi", BindingFlags.Instance | BindingFlags.NonPublic)
                            ?? throw new MissingMethodException(typeof(MainWindow).FullName, "ApplySqlWorkspaceUi");
                        applySqlUi.Invoke(mainWindow, null);

                        var move = typeof(MainWindow).GetMethod("MoveSqlConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                            ?? throw new MissingMethodException(typeof(MainWindow).FullName, "MoveSqlConnectionAsync");
                        await InvokeMoveAsync(mainWindow, move, viewModel.FindById(connectionId)!, viewModel.FindById(destinationFolderId)!);
                        Require(!GetField<bool>(mainWindow, "sqlRefreshFailed") && viewModel.GetParentFolderId(connectionId) == destinationFolderId,
                            "The connection move refresh did not publish the moved connection into the destination folder.");

                        await InvokeMoveAsync(mainWindow, move, viewModel.FindById(nestedFolderId)!, viewModel.FindById(destinationFolderId)!, position: 0);
                        Require(!GetField<bool>(mainWindow, "sqlRefreshFailed") && viewModel.GetParentFolderId(nestedFolderId) == destinationFolderId &&
                            viewModel.GetParentFolderId(nestedConnectionId) == nestedFolderId,
                            "The folder move refresh did not publish the moved folder with its child connection.");

                        contexts.Clear();
                        if (!generation.IsCurrent(workspaceGeneration)) throw new InvalidOperationException("The isolated test workspace unexpectedly changed during the probe.");
                        completion.TrySetResult();
                    }
                    catch (Exception ex) { completion.TrySetException(ex); }
                    finally
                    {
                        modalCloser.Stop();
                        mainWindow.Close();
                    }
                }

                if (mainWindow.IsLoaded) RunProbe();
                else mainWindow.Loaded += (_, _) => RunProbe();
            }), DispatcherPriority.ContextIdle);
            app.Run();
        }
        catch (Exception ex) { completion.TrySetException(ex); }
        finally
        {
            Environment.SetEnvironmentVariable("WAYPOINT_HOME", previousHome.Length == 0 ? null : previousHome);
            string allowedRoot = Path.GetFullPath(AppContext.BaseDirectory);
            if (workspaceRoot.StartsWith(allowedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(workspaceRoot))
                Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    private static async Task InvokeMoveAsync(MainWindow mainWindow, MethodInfo moveMethod, ConnectionNode source,
        ConnectionNode destination, int position = 0)
    {
        object? result = moveMethod.Invoke(mainWindow, [source, destination, position]);
        if (result is not Task task) throw new InvalidOperationException("The SQL move handler did not return its asynchronous task.");
        await task;
    }

    private static T GetField<T>(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(instance.GetType().FullName, fieldName);
        return (T)(field.GetValue(instance) ?? throw new InvalidOperationException($"Field {fieldName} is null."));
    }

    private static void SetField(object instance, string fieldName, object? value)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(instance.GetType().FullName, fieldName);
        field.SetValue(instance, value);
    }

    private static ConnectionNode? Find(IEnumerable<ConnectionNode> nodes, Guid id)
    {
        foreach (var node in nodes)
        {
            if (node.Id == id) return node;
            if (Find(node.Children, id) is { } descendant) return descendant;
        }
        return null;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
