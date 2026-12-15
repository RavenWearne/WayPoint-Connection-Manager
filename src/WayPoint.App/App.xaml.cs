using System.Configuration;
using System.Data;
using System.Windows;
using System.Windows.Threading;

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
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception) DiagnosticLog.Write("Fatal application error", exception);
        };
        base.OnStartup(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        FatalShutdownRequested = true;
        string reference = DiagnosticLog.Write("Unhandled interface error", e.Exception);
        if (Interlocked.Exchange(ref unhandledDialogShown, 1) == 0)
            MessageBox.Show(reference.Length == 0
                ? "WayPoint encountered an unexpected error. The application will close to protect the workspace from further inconsistent changes. A diagnostic reference could not be saved."
                : $"WayPoint encountered an unexpected error. A redacted diagnostic entry was saved locally (reference {reference}). The application will close to protect the workspace from further inconsistent changes.",
                "WayPoint error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Current.Shutdown(-1);
    }
}



