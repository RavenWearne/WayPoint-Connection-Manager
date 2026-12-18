using System.Data;
using System.IO;
using System.Windows;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

public partial class MainWindow
{
    private async void CheckDuplicateConnections_Click(object sender, RoutedEventArgs e)
    {
        CheckDuplicateConnectionsMenuItem.IsEnabled = false;
        try
        {
            var scan = new ConnectionDuplicateScanDialog(this, () => ConnectionDuplicateScanner.Capture(viewModel.AllRoots));
            ApplyDialogFrame(scan);
            bool? scanCompleted = scan.ShowDialog();
            if (scan.ScanError is not null)
            {
                DiagnosticLog.Write("Connection duplicate scan failed", scan.ScanError);
                WayPointMessageDialog.Show(this, "WayPoint could not complete the duplicate connection check.", "Duplicate check failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (scanCompleted != true) return;

            IReadOnlyList<ConnectionDuplicateGroup> groups = scan.Groups ?? Array.Empty<ConnectionDuplicateGroup>();
            int duplicateCount = groups.Sum(group => group.DuplicateCount);
            if (duplicateCount == 0)
            {
                WayPointMessageDialog.Show(this, "No duplicate hostnames were found in the connection tree.", "Duplicate check complete", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool canDelete = viewModel.IsSqlWorkspace ? viewModel.IsSqlWorkspaceWritable : viewModel.StorageWritable;
            var results = new ConnectionDuplicateResultsDialog(this, groups, canDelete);
            ApplyDialogFrame(results);
            if (results.ShowDialog() != true) return;
            if (!canDelete || !RequireWritableLocalWorkspace()) return;

            ConnectionDuplicateCandidate[] duplicates = groups
                .SelectMany(group => group.Records.Skip(1))
                .ToArray();
            Guid selectId = groups[0].Records[0].Node.Id;
            if (viewModel.IsSqlWorkspace)
                await DeleteSqlDuplicateConnectionsAsync(duplicates, selectId);
            else
            {
                int removed = viewModel.DeleteConnectionsToRecycleBin(duplicates.Select(record => record.Node.Id).ToArray());
                WayPointMessageDialog.Show(this,
                    $"Moved {removed:N0} duplicate connection{(removed == 1 ? "" : "s")} to the local Recycle Bin. You can restore them from View > Recycle bin.",
                    "Duplicate connections removed", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            DiagnosticLog.Write("Duplicate connection cleanup failed", ex);
            WayPointMessageDialog.Show(this, ex.Message, "Duplicate cleanup failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            CheckDuplicateConnectionsMenuItem.IsEnabled = true;
        }
    }

    private async Task DeleteSqlDuplicateConnectionsAsync(
        IReadOnlyList<ConnectionDuplicateCandidate> duplicates,
        Guid selectId)
    {
        long generation = sqlWorkspaceGeneration.Current;
        ConnectionNode[] targets = duplicates.Select(record => record.Node).ToArray();
        try
        {
            var mutation = await sqlWorkspaceMutations.ExecuteAsync(generation,
                (writer, cancellationToken) => writer.DeleteConnectionsAsync(targets, Environment.UserName, cancellationToken),
                selectId: selectId);
            if (!mutation.RefreshSucceeded)
            {
                SuspendSqlWorkspaceAfterCommittedMutation("Duplicate connection cleanup", generation);
                return;
            }

            WayPointMessageDialog.Show(this,
                $"Moved {targets.Length:N0} duplicate connection{(targets.Length == 1 ? "" : "s")} to the SQL archive. Use View > Recycle bin to restore them.",
                "Duplicate connections removed", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (SqlWorkspaceMutationRefreshException ex)
        {
            SuspendSqlWorkspaceAfterCommittedMutation("Duplicate connection cleanup", generation, ex);
        }
        catch (Exception ex) when (ex is TimeoutException or SqlException or IOException)
        {
            SuspendSqlWorkspaceAfterUnconfirmedMutation("Duplicate connection cleanup", ex, generation);
        }
        catch (Exception ex) when (ex is DBConcurrencyException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            if (generation != sqlWorkspaceGeneration.Current) return;
            DiagnosticLog.Write("SQL duplicate cleanup was rejected without committing", ex);
            WayPointMessageDialog.Show(this,
                "The connection tree changed while duplicate cleanup was open. No duplicates were removed. Refresh the SQL workspace and run the check again.",
                "Connections changed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
