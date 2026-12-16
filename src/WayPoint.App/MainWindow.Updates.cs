using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Velopack;
using Velopack.Sources;

namespace WayPoint.App;

public partial class MainWindow
{
    private const string GitHubRepositoryUrl = "https://github.com/RavenWearne/WayPoint-Connection-Manager";
    private const string GitHubLatestReleaseApi = "https://api.github.com/repos/RavenWearne/WayPoint-Connection-Manager/releases/latest";
    private readonly HttpClient updateHttpClient = CreateUpdateHttpClient();
    private UpdateManager? updateManagerForRestart;
    private VelopackAsset? updateAssetForRestart;
    private bool updateRestartRequested;
    private bool updateCheckInProgress;

    private static HttpClient CreateUpdateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WayPoint-Connection-Manager");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(automatic: false);

    private async Task CheckForUpdatesAsync(bool automatic)
    {
        if (updateCheckInProgress || !IsLoaded) return;
        updateCheckInProgress = true;
        try
        {
            var manager = new UpdateManager(new GithubSource(GitHubRepositoryUrl, accessToken: null, prerelease: false));
            if (manager.IsInstalled)
            {
                var update = await manager.CheckForUpdatesAsync();
                if (update is null)
                {
                    if (!automatic) WayPointMessageDialog.Show(this, "WayPoint is up to date.", "Check for updates", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                string version = update.TargetFullRelease.Version.ToString();
                var download = WayPointMessageDialog.Show(this,
                    $"WayPoint version {version} is available. Download the update now? You can choose whether to restart after the download finishes.",
                    "Update available", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (download != MessageBoxResult.Yes) return;

                var progressWindow = CreateUpdateProgressWindow();
                progressWindow.Show();
                try { await manager.DownloadUpdatesAsync(update); }
                finally { progressWindow.Close(); }

                var applyNow = WayPointMessageDialog.Show(this,
                    $"WayPoint {version} has been downloaded. Choose Yes to close WayPoint, apply the update and reopen it now. Choose No to apply it the next time WayPoint starts.",
                    "Update downloaded", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (applyNow == MessageBoxResult.Yes)
                {
                    updateManagerForRestart = manager;
                    updateAssetForRestart = update.TargetFullRelease;
                    updateRestartRequested = true;
                    Close();
                }
                return;
            }

            // Portable archives do not include Velopack's installed-app updater. They can still
            // check GitHub and open the release page where the user can download the new archive.
            using var response = await updateHttpClient.GetAsync(GitHubLatestReleaseApi, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var release = await JsonDocument.ParseAsync(stream);
            string tag = release.RootElement.GetProperty("tag_name").GetString() ?? "";
            string page = release.RootElement.GetProperty("html_url").GetString() ?? GitHubRepositoryUrl + "/releases/latest";
            var assemblyVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0);
            var currentVersion = new Version(assemblyVersion.Major, assemblyVersion.Minor, Math.Max(0, assemblyVersion.Build));
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= currentVersion)
            {
                if (!automatic) WayPointMessageDialog.Show(this, "WayPoint is up to date.", "Check for updates", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (WayPointMessageDialog.Show(this,
                    $"WayPoint version {latest} is available. Portable copies are updated by downloading the latest ZIP from GitHub and replacing the existing application files. Open the release page now?",
                    "Portable update available", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException or JsonException or FormatException or ArgumentException)
        {
            DiagnosticLog.Write("Update check failed", ex);
            if (!automatic) WayPointMessageDialog.Show(this, "WayPoint could not check GitHub for updates. Check your internet connection and try again.", "Update check failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Update operation failed", ex);
            if (!automatic) WayPointMessageDialog.Show(this, "WayPoint could not complete the update. The current application remains available. See the local diagnostic log for details.", "Update failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { updateCheckInProgress = false; }
    }

    private Window CreateUpdateProgressWindow()
    {
        var window = new Window
        {
            Title = "Downloading WayPoint update",
            Owner = this,
            Width = 420,
            Height = 150,
            MinWidth = 420,
            MinHeight = 150,
            MaxWidth = 420,
            MaxHeight = 150,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.Transparent,
            ShowInTaskbar = false
        };
        window.SourceInitialized += (_, _) => WindowBackdrop.Apply(window, dark: !IsLightTheme(), WindowBackdrop.TransientWindowMaterial);
        System.Windows.Shell.WindowChrome.SetWindowChrome(window, new System.Windows.Shell.WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(10), UseAeroCaptionButtons = false });
        var frame = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(22), Effect = (System.Windows.Media.Effects.Effect)FindResource("DialogShadow"), SnapsToDevicePixels = true };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "DialogFrameBrush");
        var layout = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        layout.Children.Add(new TextBlock { Text = "Downloading the update. WayPoint will stay open until you choose when to apply it.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        layout.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 6 });
        frame.Child = layout;
        window.Content = frame;
        return window;
    }

    private void CancelPendingUpdateRestart()
    {
        updateRestartRequested = false;
        updateManagerForRestart = null;
        updateAssetForRestart = null;
    }

    private void ApplyPendingUpdateIfRequested()
    {
        if (!updateRestartRequested || updateManagerForRestart is null || updateAssetForRestart is null) return;
        try { updateManagerForRestart.ApplyUpdatesAndRestart(updateAssetForRestart); }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Downloaded update could not be applied after shutdown", ex);
        }
    }
}
