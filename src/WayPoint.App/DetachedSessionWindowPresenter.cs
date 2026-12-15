using System.Windows;

namespace WayPoint.App;

/// <summary>Shows a tracked detached window and rolls back its registry and window lifetime if showing fails.</summary>
internal static class DetachedSessionWindowPresenter
{
    internal static void Show(
        Window window,
        Action show,
        Action<Window> untrack,
        Action<Exception> reportCleanupFailure)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(untrack);
        ArgumentNullException.ThrowIfNull(reportCleanupFailure);

        try
        {
            show();
        }
        catch
        {
            try { untrack(window); }
            catch (Exception exception) { ReportSafely(reportCleanupFailure, exception); }

            try { window.Close(); }
            catch (Exception exception) { ReportSafely(reportCleanupFailure, exception); }

            throw;
        }
    }

    private static void ReportSafely(Action<Exception> reportCleanupFailure, Exception exception)
    {
        try { reportCleanupFailure(exception); }
        catch { }
    }
}
