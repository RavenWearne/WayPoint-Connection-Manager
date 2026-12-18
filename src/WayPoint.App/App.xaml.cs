using System.Configuration;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Velopack;
using Velopack.Locators;

namespace WayPoint.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private static int unhandledDialogShown;
    internal static bool FatalShutdownRequested { get; private set; }
    protected override void OnStartup(StartupEventArgs e)
    {
        // Velopack launches the main executable with a short-lived lifecycle
        // argument before completing install/update/uninstall operations. Handle
        // those hooks before WPF creates the main window so Setup.exe gets a
        // successful fast exit instead of a second normal application launch.
        VelopackApp.Build().OnRestarted(_ => CleanupAppliedUpdateFiles()).Run();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception) DiagnosticLog.Write("Fatal application error", exception);
        };
        base.OnStartup(e);
    }

    private static void CleanupAppliedUpdateFiles()
    {
        try
        {
            string? packagesDirectory = VelopackLocator.Current.PackagesDir;
            if (string.IsNullOrWhiteSpace(packagesDirectory) || !Directory.Exists(packagesDirectory)) return;
            foreach (string file in Directory.EnumerateFiles(packagesDirectory))
            {
                string name = Path.GetFileName(file);
                if (name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                    File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DiagnosticLog.Write("Applied update package cleanup was incomplete", ex);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        FatalShutdownRequested = true;
        e.Handled = true;
        if (Interlocked.Exchange(ref unhandledDialogShown, 1) == 0)
        {
            string reference = DiagnosticLog.Write("Unhandled interface error", e.Exception);
            try
            {
                MessageBox.Show(reference.Length == 0
                    ? "WayPoint encountered an unexpected error. The application will close to protect the workspace from further inconsistent changes. A diagnostic reference could not be saved."
                    : $"WayPoint encountered an unexpected error. A redacted diagnostic entry was saved locally (reference {reference}). The application will close to protect the workspace from further inconsistent changes.",
                    "WayPoint error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { /* Keep a failing error prompt from masking the original UI exception. */ }
        }
        Shutdown(-1);
    }
}



